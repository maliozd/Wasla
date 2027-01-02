using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Onboarding.PilotInvitations;
using Wasla.Application.Abstractions.Plans;
using Wasla.Application.Abstractions.Signup;
using Wasla.Application.Onboarding;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// Free pilot invitations (<see cref="IPilotInvitationService"/>): creation and renewal for the CLI, and opening the link
/// for Web. Completing an invitation is <see cref="PilotInvitationCompletion"/>, called by the draft submit.
/// </summary>
public sealed class PilotInvitationService : IPilotInvitationService
{
    /// <summary>The country every pilot restaurant is in; the signup form's Türkiye address rules apply.</summary>
    public const string Country = "Türkiye";

    /// <summary>A free pilot has no billing period; the required column keeps the signup default.</summary>
    public const string BillingPeriodPlaceholder = "Monthly";

    /// <summary>The application lock that serializes invitation creations of one address (transaction-owned).</summary>
    public const string SlugLockPrefix = "Wasla.PilotInvitation.Slug.";

    private static readonly TimeSpan SlugLockTimeout = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan MinimumValidity = TimeSpan.FromHours(1);
    public static readonly TimeSpan MaximumValidity = TimeSpan.FromDays(30);

    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    private readonly CentralDbContext _central;
    private readonly PendingRegistrationService _registrations;
    private readonly ISignupReferenceDataService _referenceData;
    private readonly IWaslaPlanCatalog _planCatalog;
    private readonly TenantOnboardingOptions _onboarding;
    private readonly SignupOptions _signup;
    private readonly TimeProvider _time;
    private readonly ILogger<PilotInvitationService> _logger;

    public PilotInvitationService(
        CentralDbContext central,
        PendingRegistrationService registrations,
        ISignupReferenceDataService referenceData,
        IWaslaPlanCatalog planCatalog,
        IOptions<TenantOnboardingOptions> onboarding,
        IOptions<SignupOptions> signup,
        TimeProvider time,
        ILogger<PilotInvitationService> logger)
    {
        _central = central;
        _registrations = registrations;
        _referenceData = referenceData;
        _planCatalog = planCatalog;
        _onboarding = onboarding.Value;
        _signup = signup.Value;
        _time = time;
        _logger = logger;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public async Task<PilotInvitationCreateResult> CreateAsync(PilotInvitationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (ValidityError(request.Validity) is { } validityError)
            return Invalid(validityError);

        var slug = RegistrationNameNormalizer.NormalizeSlug(request.Slug ?? string.Empty);
        if (!RegistrationNameNormalizer.IsValidSlugFormat(slug) || RegistrationNameNormalizer.IsReservedRootName(slug))
            return Invalid("The panel address (--slug) must be lowercase letters, digits and hyphens, and not a reserved name.");

        var businessName = Trimmed(request.BusinessName);
        if (businessName is null || businessName.Length > 200)
            return Invalid("The restaurant name (--business-name) is required, at most 200 characters.");

        var ownerName = Trimmed(request.OwnerFullName);
        if (ownerName is null || ownerName.Length > 200)
            return Invalid("The owner's full name (--owner-name) is required, at most 200 characters.");

        var plan = _planCatalog.FindByCode(_planCatalog.NormalizePlanCode(request.PlanCode));
        if (plan is null || plan.IsContactSales)
            return Invalid("The plan (--plan) must be a self-service plan code: Starter, Pro or ProPlus.");

        var neighborhoodName = Trimmed(request.Neighborhood);
        var streetAddress = Trimmed(request.StreetAddress);
        var postalCode = Trimmed(request.PostalCode);
        var addressNote = Trimmed(request.AddressNote);
        if (neighborhoodName is { Length: > 150 } || streetAddress is { Length: > 300 }
            || postalCode is { Length: > 20 } || addressNote is { Length: > 300 })
            return Invalid("An address value is too long (neighbourhood 150, street 300, postal code 20, note 300 characters).");

        // The form's city and district come from the reference catalog; the prefill must name catalog entries.
        var city = (await _referenceData.GetActiveCitiesAsync(Country, ct))
            .FirstOrDefault(c => SameName(c.Name, request.City));
        if (city is null)
            return Invalid($"No active city named '{Trimmed(request.City)}' in the reference data.");

        var district = (await _referenceData.GetDistrictsByCityIdAsync(city.Id, ct))
            .FirstOrDefault(d => SameName(d.Name, request.District));
        if (district is null)
            return Invalid($"No district named '{Trimmed(request.District)}' in {city.Name}.");

        // The neighbourhood is free text in the form; it keeps its catalog id only when the catalog has that name.
        int? neighborhoodId = null;
        if (neighborhoodName is not null)
        {
            var neighborhood = (await _referenceData.GetNeighborhoodsByDistrictIdAsync(district.Id, ct))
                .FirstOrDefault(n => SameName(n.Name, neighborhoodName));
            if (neighborhood is not null)
            {
                neighborhoodId = neighborhood.Id;
                neighborhoodName = neighborhood.Name;
            }
        }

        // The address check and the insert are one step for every process: creations of one address wait for each
        // other on a transaction-owned SQL Server application lock, so a second one finds the first one's registration.
        _central.ChangeTracker.Clear();
        await using var transaction = await _central.Database.BeginTransactionAsync(ct);
        var locked = await CentralTransactionLock.AcquireAsync(_central, SlugLockPrefix + slug, SlugLockTimeout, ct);
        if (locked != CentralLockOutcome.Granted)
            return Invalid("Another invitation for this address is being created. Nothing was created; run the command again.");

        // Stops before writing anything when the address is in use (owner's decision): a tenant, or a registration that
        // still holds it.
        if (!await _registrations.IsSlugAvailableAsync(slug, ct))
        {
            return PilotInvitationCreateResult.Refused(
                PilotInvitationCreateOutcome.SlugUnavailable,
                $"The panel address '{slug}' is already used by a tenant or held by a registration. Nothing was created.");
        }

        var databaseName = await _registrations.AssignDatabaseNameAsync(slug, ct);
        if (databaseName is null)
            return Invalid("No free database name could be assigned. Run the command again.");

        var now = Now;
        var expiresAt = now + request.Validity;
        var token = PilotInvitationTokens.Create();
        var registration = new PendingRegistration
        {
            Id = Guid.NewGuid(),
            PlanCode = plan.PlanCode,
            BillingPeriod = BillingPeriodPlaceholder,
            BusinessName = businessName,
            BusinessPhoneType = BusinessPhoneType.Mobile,
            Slug = slug,
            PrimaryDomain = RegistrationNameNormalizer.BuildPrimaryDomain(slug, _onboarding.ApplicationBaseDomain),
            DatabaseName = databaseName,
            // Not known until the owner completes the form; nothing is sent or verified before then.
            BusinessPhone = string.Empty,
            OwnerEmail = string.Empty,
            PasswordHash = string.Empty,
            OwnerFullName = ownerName,
            Country = Country,
            CityId = city.Id,
            DistrictId = district.Id,
            NeighborhoodId = neighborhoodId,
            City = city.Name,
            District = district.Name,
            Neighborhood = neighborhoodName,
            StreetAddress = streetAddress,
            PostalCode = postalCode,
            AddressNote = addressNote,
            Status = PendingRegistrationStatus.PilotInvited,
            CreatedAtUtc = now,
            ExpiresAtUtc = expiresAt
        };
        var invitation = new PilotInvitation
        {
            Id = Guid.NewGuid(),
            PendingRegistrationId = registration.Id,
            TokenHash = token.Hash,
            CreatedAtUtc = now,
            TokenIssuedAtUtc = now,
            ExpiresAtUtc = expiresAt
        };

        _central.PendingRegistrations.Add(registration);
        _central.PilotInvitations.Add(invitation);
        await _central.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        _central.ChangeTracker.Clear();

        _logger.LogInformation(
            "Pilot invitation created. InvitationId={InvitationId} RegistrationId={RegistrationId} Slug={Slug} ExpiresAtUtc={ExpiresAtUtc:O}",
            invitation.Id, registration.Id, slug, expiresAt);

        return new PilotInvitationCreateResult(
            PilotInvitationCreateOutcome.Created, null, registration.Id, token.Value, registration.PrimaryDomain, expiresAt);
    }

    public async Task<PilotInvitationCreateResult> RenewAsync(Guid registrationId, TimeSpan validity, CancellationToken ct)
    {
        if (ValidityError(validity) is { } validityError)
            return Invalid(validityError);

        var invitation = await _central.PilotInvitations.AsNoTracking()
            .FirstOrDefaultAsync(i => i.PendingRegistrationId == registrationId, ct);
        if (invitation is null)
            return PilotInvitationCreateResult.Refused(PilotInvitationCreateOutcome.NotFound, "No pilot invitation for this registration.");

        var primaryDomain = await _central.PendingRegistrations.AsNoTracking()
            .Where(r => r.Id == registrationId)
            .Select(r => r.PrimaryDomain)
            .FirstAsync(ct);

        var now = Now;
        var expiresAt = now + validity;
        var token = PilotInvitationTokens.Create();

        await using var transaction = await _central.Database.BeginTransactionAsync(ct);
        // Conditional on the invitation not being completed, so a renewal never revives a used invitation even when the
        // completion commits between the read above and this update.
        var renewed = await _central.PilotInvitations
            .Where(i => i.Id == invitation.Id && i.CompletedAtUtc == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(i => i.TokenHash, token.Hash)
                .SetProperty(i => i.TokenIssuedAtUtc, now)
                .SetProperty(i => i.ExpiresAtUtc, expiresAt), ct);
        if (renewed != 1)
        {
            await transaction.RollbackAsync(ct);
            return PilotInvitationCreateResult.Refused(
                PilotInvitationCreateOutcome.AlreadyCompleted, "The invitation was already completed; it cannot be renewed.");
        }

        // The previous link stops working, and so do the unfinished forms it opened.
        await _central.RegistrationDrafts
            .Where(d => d.PilotInvitationId == invitation.Id && d.SubmittedAtUtc == null)
            .ExecuteDeleteAsync(ct);
        await _central.PendingRegistrations
            .Where(r => r.Id == registrationId && r.Status == PendingRegistrationStatus.PilotInvited)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ExpiresAtUtc, (DateTime?)expiresAt), ct);
        await transaction.CommitAsync(ct);

        _logger.LogInformation(
            "Pilot invitation renewed. InvitationId={InvitationId} RegistrationId={RegistrationId} ExpiresAtUtc={ExpiresAtUtc:O}",
            invitation.Id, registrationId, expiresAt);

        return new PilotInvitationCreateResult(
            PilotInvitationCreateOutcome.Created, null, registrationId, token.Value, primaryDomain, expiresAt);
    }

    public async Task<PilotInvitationOpenResult> OpenAsync(string? token, Guid? currentDraftId, CancellationToken ct)
    {
        if (PilotInvitationTokens.HashOf(token) is not { } hash)
            return PilotInvitationOpenResult.Refused(PilotInvitationOpenOutcome.Invalid);

        var invitation = await _central.PilotInvitations.AsNoTracking()
            .FirstOrDefaultAsync(i => i.TokenHash == hash, ct);
        if (invitation is null)
            return PilotInvitationOpenResult.Refused(PilotInvitationOpenOutcome.Invalid);

        var now = Now;
        var refusal = await RefusalAsync(invitation, now, ct);
        if (refusal is { } outcome)
            return PilotInvitationOpenResult.Refused(outcome);

        // The same browser opening the link again continues its own form.
        if (currentDraftId is { } draftId)
        {
            var current = await RegistrationDraftRecords.LoadLiveAsync(_central, draftId, now, tracking: false, ct);
            if (current is { SubmittedAtUtc: null } && current.PilotInvitationId == invitation.Id)
                return new PilotInvitationOpenResult(PilotInvitationOpenOutcome.Opened, current.Id, current.ExpiresAtUtc);
        }

        var registration = await _central.PendingRegistrations.AsNoTracking()
            .FirstAsync(r => r.Id == invitation.PendingRegistrationId, ct);

        // The prefill goes into the draft's fields without a saved time: the page shows it, and nothing counts as saved
        // until the owner saves the section, which validates it like any signup.
        var draft = new RegistrationDraft
        {
            Id = Guid.NewGuid(),
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            Revision = 1,
            PilotInvitationId = invitation.Id,
            PlanCode = registration.PlanCode,
            BillingPeriod = registration.BillingPeriod,
            PlanSavedAtUtc = now,
            BusinessName = registration.BusinessName,
            Slug = registration.Slug,
            Country = registration.Country,
            CityId = registration.CityId,
            DistrictId = registration.DistrictId,
            NeighborhoodId = registration.NeighborhoodId,
            City = registration.City,
            District = registration.District,
            Neighborhood = registration.Neighborhood,
            StreetAddress = registration.StreetAddress,
            PostalCode = registration.PostalCode,
            AddressNote = registration.AddressNote,
            OwnerFullName = registration.OwnerFullName
        };
        draft.ExpiresAtUtc = RegistrationDraftRecords.ExpiryAfterWrite(draft, now, _signup.Draft);
        _central.RegistrationDrafts.Add(draft);
        await _central.SaveChangesAsync(ct);
        _central.ChangeTracker.Clear();

        _logger.LogInformation(
            "Pilot invitation opened. InvitationId={InvitationId} DraftId={DraftId}", invitation.Id, draft.Id);
        return new PilotInvitationOpenResult(PilotInvitationOpenOutcome.Opened, draft.Id, draft.ExpiresAtUtc);
    }

    public async Task<bool> AdmitsDraftAsync(Guid draftId, CancellationToken ct)
    {
        var now = Now;
        var row = await (
                from draft in _central.RegistrationDrafts.AsNoTracking()
                join invitation in _central.PilotInvitations.AsNoTracking() on draft.PilotInvitationId equals invitation.Id
                where draft.Id == draftId && draft.ExpiresAtUtc > now
                select new { draft.PendingRegistrationId, invitation.CompletedAtUtc, invitation.ExpiresAtUtc })
            .FirstOrDefaultAsync(ct);
        if (row is null)
            return false;

        // An open invitation, or the draft that completed it (so its browser is told where to sign in).
        return row.CompletedAtUtc is null ? row.ExpiresAtUtc > now : row.PendingRegistrationId is not null;
    }

    /// <summary>Why the invitation can open or complete nothing now; null when it can.</summary>
    internal async Task<PilotInvitationOpenOutcome?> RefusalAsync(PilotInvitation invitation, DateTime now, CancellationToken ct)
    {
        if (invitation.CompletedAtUtc is not null)
            return PilotInvitationOpenOutcome.Used;
        if (invitation.ExpiresAtUtc <= now)
            return PilotInvitationOpenOutcome.Expired;

        var tenantId = await _central.PendingRegistrations.AsNoTracking()
            .Where(r => r.Id == invitation.PendingRegistrationId && r.Status == PendingRegistrationStatus.Provisioned)
            .Select(r => r.TenantId)
            .FirstOrDefaultAsync(ct);
        var ready = tenantId is { } id
                    && await _central.Tenants.AsNoTracking().AnyAsync(t => t.Id == id && t.IsActive && t.Product == TenantProduct.Orders, ct);
        return ready ? null : PilotInvitationOpenOutcome.NotReady;
    }

    private static string? ValidityError(TimeSpan validity) =>
        validity < MinimumValidity || validity > MaximumValidity
            ? "The validity (--valid-days) must be between 1 hour and 30 days."
            : null;

    private static PilotInvitationCreateResult Invalid(string message) =>
        PilotInvitationCreateResult.Refused(PilotInvitationCreateOutcome.Invalid, message);

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool SameName(string catalogName, string? typed) =>
        typed is not null && string.Compare(catalogName.Trim(), typed.Trim(), Turkish, CompareOptions.IgnoreCase) == 0;
}

/// <summary>
/// Invitation tokens: 32 random bytes in base64url (43 characters), stored only as their SHA-256 hash. A value of any
/// other shape is refused before a lookup.
/// </summary>
public static class PilotInvitationTokens
{
    private static readonly Regex Shape = new("^[A-Za-z0-9_-]{43}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public readonly record struct IssuedToken(string Value, byte[] Hash);

    public static IssuedToken Create()
    {
        var value = Base64Url(RandomNumberGenerator.GetBytes(32));
        return new IssuedToken(value, SHA256.HashData(Encoding.ASCII.GetBytes(value)));
    }

    /// <summary>The stored hash for a well-formed token; null for anything else.</summary>
    public static byte[]? HashOf(string? token)
    {
        if (string.IsNullOrEmpty(token) || !Shape.IsMatch(token))
            return null;
        return SHA256.HashData(Encoding.ASCII.GetBytes(token));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
