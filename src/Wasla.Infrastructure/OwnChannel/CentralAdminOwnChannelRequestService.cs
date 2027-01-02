using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary><see cref="ICentralAdminOwnChannelRequestService"/> (WAS-410, WAS-424).</summary>
internal sealed class CentralAdminOwnChannelRequestService(
    CentralDbContext central,
    ITenantDbContextFactory tenants,
    IOptionsMonitor<OwnChannelOptions> options,
    OwnChannelMail mail,
    TimeProvider time,
    ILogger<CentralAdminOwnChannelRequestService> logger) : ICentralAdminOwnChannelRequestService
{
    public async Task<IReadOnlyList<AdminOwnChannelRequest>> ListWaitingAsync(int max, CancellationToken ct) =>
        (await Rows(Waiting(central).OrderBy(r => r.RequestedAtUtc).ThenBy(r => r.Id).Take(max)).ToListAsync(ct).ConfigureAwait(false))
            .Select(ToRequest)
            .OrderBy(r => r.RequestedAtUtc)
            .ToList();

    public async Task<AdminOwnChannelRequest?> GetAsync(Guid id, CancellationToken ct) =>
        await Rows(central.OwnChannelRequests.AsNoTracking().Where(r => r.Id == id)).FirstOrDefaultAsync(ct).ConfigureAwait(false) is { } row
            ? ToRequest(row)
            : null;

    public async Task<AdminOwnChannelDecision> ApproveAsync(Guid id, Guid adminUserId, CancellationToken ct)
    {
        var request = await central.OwnChannelRequests.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false);
        if (request is null)
            return new AdminOwnChannelDecision(AdminOwnChannelOutcome.NotFound);
        if (!await Waiting(central).AnyAsync(r => r.Id == id, ct).ConfigureAwait(false))
            return new AdminOwnChannelDecision(AdminOwnChannelOutcome.NotOpen);

        if (request.Kind == OwnChannelRequestKind.Domain)
        {
            if (!await DecideAsync(id, OwnChannelRequestStatus.Approved, adminUserId, note: null, ct).ConfigureAwait(false))
                return new AdminOwnChannelDecision(AdminOwnChannelOutcome.NotOpen);

            logger.LogInformation("Own channel domain request spoken about. TenantId={TenantId} RequestId={RequestId} AdminUserId={AdminUserId}", request.TenantId, id, adminUserId);
            return new AdminOwnChannelDecision(AdminOwnChannelOutcome.Done);
        }

        await using var db = await tenants.CreateAsync(request.TenantId, ct).ConfigureAwait(false);
        var settings = await OwnChannelSettingsService.ReadAsync(db, ct).ConfigureAwait(false) ?? new OwnChannelSettings();
        if (await OwnChannelSettingsService.MissingAsync(db, settings, options.CurrentValue, ct).ConfigureAwait(false) is { Count: > 0 } missing)
            return new AdminOwnChannelDecision(AdminOwnChannelOutcome.Incomplete, missing);

        // The page is published before the approval is stored for good: should that last step fail, the request stays open and
        // approving it again is harmless. A decline, another approval or an ended right at the same moment wins or waits.
        await using (var tx = await central.Database.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            if (!await DecideAsync(id, OwnChannelRequestStatus.Approved, adminUserId, note: null, ct).ConfigureAwait(false))
                return new AdminOwnChannelDecision(AdminOwnChannelOutcome.NotOpen);

            await OwnChannelSettingsService.SetPublishedAsync(db, true, ct).ConfigureAwait(false);
            await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        logger.LogInformation(
            "Own channel page published for the first time. TenantId={TenantId} RequestId={RequestId} AdminUserId={AdminUserId}", request.TenantId, id, adminUserId);
        await TellRestaurantAsync(db, request).ConfigureAwait(false);
        return new AdminOwnChannelDecision(AdminOwnChannelOutcome.Done);
    }

    public async Task<AdminOwnChannelDecision> DeclineAsync(Guid id, Guid adminUserId, string? note, CancellationToken ct)
    {
        var text = note?.Trim() ?? string.Empty;
        if (text.Length == 0)
            return new AdminOwnChannelDecision(AdminOwnChannelOutcome.NoteRequired);
        if (text.Length > OwnChannelRequest.DecisionNoteMaxLength)
            return new AdminOwnChannelDecision(AdminOwnChannelOutcome.NoteTooLong);

        if (await DecideAsync(id, OwnChannelRequestStatus.Declined, adminUserId, text, ct).ConfigureAwait(false))
        {
            logger.LogInformation("Own channel request turned down. RequestId={RequestId} AdminUserId={AdminUserId}", id, adminUserId);
            return new AdminOwnChannelDecision(AdminOwnChannelOutcome.Done);
        }

        return new AdminOwnChannelDecision(await central.OwnChannelRequests.AnyAsync(r => r.Id == id, ct).ConfigureAwait(false)
            ? AdminOwnChannelOutcome.NotOpen
            : AdminOwnChannelOutcome.NotFound);
    }

    /// <summary>
    /// The open requests the team can answer: those of active Wasla Orders tenants with the right. One stored at the very moment
    /// the right ended stays open, and is not work.
    /// </summary>
    internal static IQueryable<OwnChannelRequest> Waiting(CentralDbContext central)
    {
        var tenants = OwnChannelGate.WithTheRight(central);
        return central.OwnChannelRequests.AsNoTracking()
            .Where(r => r.Status == OwnChannelRequestStatus.Open && tenants.Any(t => t.Id == r.TenantId));
    }

    private async Task<bool> DecideAsync(Guid id, OwnChannelRequestStatus status, Guid adminUserId, string? note, CancellationToken ct)
    {
        var nowUtc = time.GetUtcNow().UtcDateTime;
        return await Waiting(central)
            .Where(r => r.Id == id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, status)
                .SetProperty(r => r.DecidedAtUtc, nowUtc)
                .SetProperty(r => r.DecidedByAdminUserId, adminUserId)
                .SetProperty(r => r.DecisionNote, note), ct)
            .ConfigureAwait(false) == 1;
    }

    private sealed record Row(OwnChannelRequest Request, string TenantName, string TenantSlug, bool PaysYearly);

    private IQueryable<Row> Rows(IQueryable<OwnChannelRequest> requests) =>
        from r in requests
        join t in central.Tenants on r.TenantId equals t.Id
        select new Row(r, t.Name, t.Slug, central.TenantMemberships.Any(m => m.TenantId == t.Id && m.BillingPeriod == BillingSubscription.YearlyPeriod));

    private static AdminOwnChannelRequest ToRequest(Row row)
    {
        var r = row.Request;
        return new AdminOwnChannelRequest(
            r.Id, r.TenantId, row.TenantName, row.TenantSlug, r.Kind, r.Status, r.Payment,
            DateTime.SpecifyKind(r.RequestedAtUtc, DateTimeKind.Utc),
            r.DecidedAtUtc is { } decided ? DateTime.SpecifyKind(decided, DateTimeKind.Utc) : null,
            r.DecisionNote,
            row.PaysYearly,
            r.DomainName is { } name ? new AdminOwnChannelDomain(OwnDomainName.TextOf(name), name, r.OwnsDomain) : null);
    }

    /// <summary>The Owner who asked, while they still are one; otherwise every active Owner.</summary>
    private async Task TellRestaurantAsync(TenantDbContext db, OwnChannelRequest request)
    {
        try
        {
            var active = db.AppUsers.AsNoTracking().Where(u => u.IsActive && u.Role == UserRole.Owner);
            var asked = active.Where(u => u.Id == request.RequestedByUserId);
            var owners = await (await asked.AnyAsync().ConfigureAwait(false) ? asked : active)
                .OrderBy(u => u.Email)
                .Select(u => new OwnChannelMailRecipient(u.Email, u.FullName, u.EmailLanguage))
                .ToListAsync()
                .ConfigureAwait(false);
            var tenant = await central.Tenants.AsNoTracking()
                .Where(t => t.Id == request.TenantId)
                .Select(t => new { t.Name, t.PrimaryDomain })
                .FirstAsync()
                .ConfigureAwait(false);
            var paysYearly = await OwnChannelPublishingService.PaysYearly(central, request.TenantId).AnyAsync().ConfigureAwait(false);
            await mail.TellRestaurantAsync(request.TenantId, tenant.Name, tenant.PrimaryDomain, paysYearly, owners).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "The owners could not be told that the order page is published. TenantId={TenantId} ExceptionType={ExceptionType}", request.TenantId, ex.GetType().Name);
        }
    }
}
