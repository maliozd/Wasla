using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Onboarding.PendingRegistrations;
using Wasla.Application.Abstractions.Onboarding.PilotInvitations;
using Wasla.Application.Abstractions.Onboarding.RegistrationDrafts;
using Wasla.Application.Abstractions.Plans;
using Wasla.Application.Abstractions.Signup;
using Wasla.Application.Onboarding;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// Completes a pilot draft (the submit of a draft opened from a <see cref="PilotInvitation"/>): it validates the stored
/// sections like any signup, but needs no plan choice, no phone proof and no payment. It stores what the owner submitted
/// on the invitation's registration, tenant and membership, and activates the tenant's first owner account. It creates
/// no tenant, database, billing subscription or payment: the operator prepared the tenant before the link was shared.
/// </summary>
/// <remarks>
/// <para>One CentralDb transaction claims the invitation (unused and unexpired) and the draft with conditional updates,
/// writes the owner account in the tenant database, then the submitted values, and commits. Two completions of one
/// invitation, from two browsers or a double click, are serialized on the invitation row: the second finds it used.
/// Opening the link or a refused submit changes nothing about the invitation.</para>
/// <para>The tenant database write is not part of the CentralDb transaction. If it succeeds and the commit then fails,
/// the invitation stays unused and a retry finds the owner account it wrote by the id the invitation fixed before the
/// tenant write, and updates it with the retried form, whatever its email; with any other account present the completion
/// refuses (<see cref="SignupErrorCodes.InvitationNotReady"/>), so a tenant never gets a second owner from an
/// invitation.</para>
/// <para>After the commit the owner gets the panel ready email, once per invitation: a repeated submit answers from the
/// stored registration and sends nothing. The email is best effort: a mail server that fails changes nothing about
/// the finished form, and one that hangs holds its answer up for ten seconds at most.</para>
/// </remarks>
public sealed class PilotInvitationCompletion
{
    private const int MaxAttempts = 3;

    /// <summary>How long the finished form waits for the mail server.</summary>
    private static readonly TimeSpan PanelReadyEmailTimeout = TimeSpan.FromSeconds(10);

    private readonly CentralDbContext _central;
    private readonly PilotInvitationService _invitations;
    private readonly IWaslaPlanCatalog _planCatalog;
    private readonly ISignupReferenceDataService _referenceData;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _time;
    private readonly ILogger<PilotInvitationCompletion> _logger;

    public PilotInvitationCompletion(
        CentralDbContext central,
        PilotInvitationService invitations,
        IWaslaPlanCatalog planCatalog,
        ISignupReferenceDataService referenceData,
        IServiceProvider services,
        TimeProvider time,
        ILogger<PilotInvitationCompletion> logger)
    {
        _central = central;
        _invitations = invitations;
        _planCatalog = planCatalog;
        _referenceData = referenceData;
        _services = services;
        _time = time;
        _logger = logger;
    }

    public async Task<RegistrationDraftSubmitResult> CompleteAsync(
        Guid draftId, EmailLanguage? emailLanguage, AcceptedLegalTexts? accepted, CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            _central.ChangeTracker.Clear();
            var now = _time.GetUtcNow().UtcDateTime;
            var draft = await RegistrationDraftRecords.LoadLiveAsync(_central, draftId, now, tracking: false, ct);
            if (draft?.PilotInvitationId is not { } invitationId)
                return RegistrationDraftSubmitResult.Failed(SignupErrorCodes.DraftMissing);
            if (draft.PendingRegistrationId is { } existing)
                return RegistrationDraftSubmitResult.Submitted(existing, alreadySubmitted: true);

            var invitation = await _central.PilotInvitations.AsNoTracking().FirstOrDefaultAsync(i => i.Id == invitationId, ct);
            if (invitation is null)
                return RegistrationDraftSubmitResult.Failed(SignupErrorCodes.InvitationInvalid);
            if (await _invitations.RefusalAsync(invitation, now, ct) is { } refusal)
                return RegistrationDraftSubmitResult.Failed(ErrorCodeFor(refusal));

            var missing = new List<RegistrationDraftSection>();
            if (draft.RestaurantSavedAtUtc is null)
                missing.Add(RegistrationDraftSection.Restaurant);
            if (!RegistrationDraftRecords.OwnerSaved(draft))
                missing.Add(RegistrationDraftSection.Owner);
            if (missing.Count > 0)
                return new RegistrationDraftSubmitResult(null, false, SignupErrorCodes.DraftIncomplete, Array.Empty<RegistrationDraftFieldError>(), missing);

            var registration = await _central.PendingRegistrations.AsNoTracking()
                .FirstAsync(r => r.Id == invitation.PendingRegistrationId, ct);
            var tenant = await _central.Tenants.AsNoTracking().FirstAsync(t => t.Id == registration.TenantId, ct);

            // The stored values only, with the invitation's own address whatever the draft holds.
            var request = RegistrationDraftRecords.Request(draft) with { Slug = registration.Slug };
            var validation = await PendingRegistrationRules.ForStoredDraft(_planCatalog, _referenceData).ValidateAsync(request, ct);
            var fieldErrors = RegistrationDraftRecords.FieldErrors(
                validation, RegistrationDraftSection.Plan, RegistrationDraftSection.Restaurant, RegistrationDraftSection.Owner);
            if (fieldErrors.Count > 0)
                return new RegistrationDraftSubmitResult(null, false, SignupErrorCodes.DraftValidationFailed, fieldErrors, Array.Empty<RegistrationDraftSection>());

            // The owner account's id is fixed on the invitation in its own write, before anything is written to the tenant
            // database: a completion whose CentralDb commit fails after the tenant write is retried with the same account.
            _central.ChangeTracker.Clear();
            var proposedOwnerId = Guid.NewGuid();
            await _central.PilotInvitations
                .Where(i => i.Id == invitation.Id && i.CompletedAtUtc == null && i.OwnerUserId == null)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.OwnerUserId, proposedOwnerId), ct);
            var ownerUserId = await _central.PilotInvitations.AsNoTracking()
                .Where(i => i.Id == invitation.Id)
                .Select(i => i.OwnerUserId)
                .FirstAsync(ct) ?? proposedOwnerId;

            await using var transaction = await _central.Database.BeginTransactionAsync(ct);

            // The invitation first: a concurrent completion waits for this row and then finds it used.
            var claimedInvitation = await _central.PilotInvitations
                .Where(i => i.Id == invitation.Id && i.CompletedAtUtc == null && i.ExpiresAtUtc > now)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.CompletedAtUtc, now), ct);
            var revision = draft.Revision;
            var claimedDraft = claimedInvitation == 1
                ? await _central.RegistrationDrafts
                    .Where(d => d.Id == draftId && d.SubmittedAtUtc == null && d.Revision == revision && d.ExpiresAtUtc > now)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(d => d.SubmittedAtUtc, now)
                        .SetProperty(d => d.Revision, d => d.Revision + 1), ct)
                : 0;
            if (claimedDraft != 1)
            {
                // Used, expired or changed meanwhile: evaluated again from the stored rows.
                await transaction.RollbackAsync(ct);
                continue;
            }

            if (!await ActivateOwnerAsync(tenant.Id, ownerUserId, request, draft.PasswordHash!, emailLanguage, now, ct))
            {
                await transaction.RollbackAsync(ct);
                _logger.LogWarning(
                    "Pilot invitation not completed: the tenant already has another user. InvitationId={InvitationId} TenantId={TenantId}",
                    invitation.Id, tenant.Id);
                return RegistrationDraftSubmitResult.Failed(SignupErrorCodes.InvitationNotReady);
            }

            var submitted = await StoreSubmittedValuesAsync(registration.Id, tenant.Id, request, draft.OwnerMobilePhone!, emailLanguage, now, ct);
            await RegistrationDraftRecords.StoreAcceptanceAsync(
                _central, accepted, registration.Id, tenant.PrimaryDomain, request, now, ct);
            await RegistrationDraftRecords.CompleteSubmitAsync(_central, draftId, registration.Id, ct);

            await transaction.CommitAsync(ct);
            _central.ChangeTracker.Clear();

            _logger.LogInformation(
                "Pilot invitation completed; owner account activated. InvitationId={InvitationId} RegistrationId={RegistrationId} TenantId={TenantId} UserId={UserId}",
                invitation.Id, registration.Id, tenant.Id, ownerUserId);

            // Not the request's token: the owner may close the page as soon as the form is saved.
            using (var timeout = new CancellationTokenSource(PanelReadyEmailTimeout))
                await PanelReadyEmailDelivery.TrySendAsync(_services, submitted, panelLoginUrl: null, _logger, timeout.Token);

            return RegistrationDraftSubmitResult.Submitted(registration.Id, alreadySubmitted: false) with
            {
                PilotSignIn = new PilotOwnerSignIn(
                    tenant.Id, ownerUserId, request.OwnerEmail.Trim(), request.OwnerFullName.Trim(), tenant.PrimaryDomain)
            };
        }

        return RegistrationDraftSubmitResult.Failed(SignupErrorCodes.RegistrationFailed);
    }

    internal static string ErrorCodeFor(PilotInvitationOpenOutcome refusal) => refusal switch
    {
        PilotInvitationOpenOutcome.Used => SignupErrorCodes.InvitationUsed,
        PilotInvitationOpenOutcome.Expired => SignupErrorCodes.InvitationExpired,
        PilotInvitationOpenOutcome.NotReady => SignupErrorCodes.InvitationNotReady,
        _ => SignupErrorCodes.InvitationInvalid
    };

    /// <summary>
    /// The tenant's first owner account, with the id the invitation holds: created when the tenant has no user; when the
    /// only user is that account (a retry after a failed CentralDb commit, the invitation still unused), updated with the
    /// form's values, email included. False, writing nothing, when any other user exists. A completed invitation never
    /// reaches this, so an activated account's email is never changed through the invitation.
    /// </summary>
    private async Task<bool> ActivateOwnerAsync(
        Guid tenantId,
        Guid ownerUserId,
        PendingRegistrationRequest request,
        string passwordHash,
        EmailLanguage? emailLanguage,
        DateTime now,
        CancellationToken ct)
    {
        var factory = _services.GetRequiredService<ITenantDbContextFactory>();
        await using var tenantDb = await factory.CreateAsync(tenantId, ct);
        var language = emailLanguage is { } value && Enum.IsDefined(value) ? value : (EmailLanguage?)null;
        var users = await tenantDb.AppUsers.Take(2).ToListAsync(ct);

        AppUser owner;
        if (users.Count == 0)
        {
            owner = new AppUser { Id = ownerUserId, Role = UserRole.Owner, CreatedAt = now };
            tenantDb.AppUsers.Add(owner);
        }
        else if (users.Count == 1 && users[0].Id == ownerUserId)
        {
            owner = users[0];
            owner.SecurityStamp = Guid.NewGuid();
        }
        else
        {
            return false;
        }

        owner.Email = request.OwnerEmail.Trim();
        owner.PasswordHash = passwordHash;
        owner.FullName = request.OwnerFullName.Trim();
        owner.Role = UserRole.Owner;
        owner.IsActive = true;
        owner.EmailLanguage = language;
        owner.UpdatedAt = now;
        await tenantDb.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>What the owner submitted, on the registration, the tenant's name and its membership's contact fields.</summary>
    private async Task<PendingRegistration> StoreSubmittedValuesAsync(
        Guid registrationId,
        Guid tenantId,
        PendingRegistrationRequest request,
        string ownerPhoneE164,
        EmailLanguage? emailLanguage,
        DateTime now,
        CancellationToken ct)
    {
        var businessTypes = await _referenceData.ResolveBusinessTypesByCodesAsync(request.BusinessTypeCodes, ct);
        var businessTypeCodes = businessTypes.Select(x => x.Code).ToList();
        var businessTypeIds = await _central.BusinessTypes.AsNoTracking()
            .Where(x => businessTypeCodes.Contains(x.Code))
            .Select(x => x.Id)
            .ToListAsync(ct);
        var businessTypeDisplay = string.Join(", ", businessTypes.Select(x => x.DisplayName));

        var registration = await _central.PendingRegistrations
            .Include(r => r.BusinessTypes)
            .FirstAsync(r => r.Id == registrationId, ct);
        registration.BusinessName = request.BusinessName.Trim();
        registration.BusinessType = businessTypeDisplay;
        registration.BusinessPhoneType = string.Equals(request.BusinessPhoneType, nameof(BusinessPhoneType.Landline), StringComparison.OrdinalIgnoreCase)
            ? BusinessPhoneType.Landline
            : BusinessPhoneType.Mobile;
        registration.BusinessPhone = request.BusinessPhone.Trim();
        registration.BusinessEmail = Trimmed(request.BusinessEmail);
        registration.CityId = request.CityId;
        registration.DistrictId = request.DistrictId;
        registration.NeighborhoodId = request.NeighborhoodId;
        registration.StreetId = request.StreetId;
        registration.City = request.City?.Trim() ?? registration.City;
        registration.District = request.District?.Trim() ?? registration.District;
        registration.Neighborhood = Trimmed(request.Neighborhood);
        registration.StreetAddress = Trimmed(request.StreetAddress);
        registration.BuildingNumber = Trimmed(request.BuildingNumber);
        registration.Floor = Trimmed(request.Floor);
        registration.DoorNumber = Trimmed(request.DoorNumber);
        registration.AddressNote = Trimmed(request.AddressNote);
        registration.PostalCode = Trimmed(request.PostalCode);
        registration.LocationUrl = Trimmed(request.LocationUrl);
        registration.OwnerFullName = request.OwnerFullName.Trim();
        registration.OwnerEmail = PendingRegistrationService.StoredOwnerEmail(request.OwnerEmail);
        // Format-checked, never verified by SMS: the invitation is the trust anchor (owner's decision).
        registration.OwnerPhone = ownerPhoneE164;
        registration.OwnerPhoneVerifiedAtUtc = null;
        registration.EmailLanguage = emailLanguage is { } language && Enum.IsDefined(language) ? language : null;
        foreach (var link in registration.BusinessTypes.Where(link => !businessTypeIds.Contains(link.BusinessTypeId)).ToList())
            registration.BusinessTypes.Remove(link);
        foreach (var businessTypeId in businessTypeIds.Where(id => registration.BusinessTypes.All(link => link.BusinessTypeId != id)))
        {
            registration.BusinessTypes.Add(new PendingRegistrationBusinessType
            {
                PendingRegistrationId = registration.Id,
                BusinessTypeId = businessTypeId
            });
        }

        var tenant = await _central.Tenants.FirstAsync(t => t.Id == tenantId, ct);
        tenant.Name = registration.BusinessName;
        tenant.UpdatedAt = now;

        var membership = await _central.TenantMemberships.FirstOrDefaultAsync(m => m.TenantId == tenantId, ct);
        if (membership is not null)
        {
            membership.OwnerEmail = registration.OwnerEmail;
            membership.BusinessPhone = registration.BusinessPhone;
            membership.City = registration.City;
            membership.Country = registration.Country;
            membership.BusinessType = businessTypeDisplay.Length <= 100 ? businessTypeDisplay : businessTypeDisplay[..100];
            membership.UpdatedAt = now;
        }

        await _central.SaveChangesAsync(ct);
        return registration;
    }

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
