using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Domain.Entities.Central;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Tenant;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary><see cref="IOwnChannelRequestService"/> (WAS-410).</summary>
internal sealed class OwnChannelRequestService(
    CentralDbContext central,
    IOwnChannelGate gate,
    OwnChannelMail mail,
    TimeProvider time,
    ILogger<OwnChannelRequestService> logger) : IOwnChannelRequestService
{
    public async Task<DateTime?> GetOpenSinceAsync(Guid tenantId, CancellationToken ct)
    {
        var since = await central.OwnChannelRequests.AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.ClosedAtUtc == null)
            .Select(r => (DateTime?)r.RequestedAtUtc)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return since is { } value ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : null;
    }

    public async Task<OwnChannelRequestOutcome> SendAsync(Guid tenantId, Guid userId, CancellationToken ct)
    {
        if (await gate.GetAccessAsync(tenantId, ct).ConfigureAwait(false) != OwnChannelAccess.Offered)
            return OwnChannelRequestOutcome.NotOffered;
        if (await GetOpenSinceAsync(tenantId, ct).ConfigureAwait(false) is not null)
            return OwnChannelRequestOutcome.AlreadyOpen;

        var request = New(tenantId, userId, time.GetUtcNow().UtcDateTime);
        central.OwnChannelRequests.Add(request);
        try
        {
            await central.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (BillingSubscriptionStore.IsUniqueViolation(ex))
        {
            // The same button pressed twice at once, or by two Owners: the other request is the open one.
            central.Entry(request).State = EntityState.Detached;
            return OwnChannelRequestOutcome.AlreadyOpen;
        }

        logger.LogInformation("Own channel requested. TenantId={TenantId} RequestId={RequestId}", tenantId, request.Id);
        var tenant = await central.Tenants.AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => new { t.Name, t.Slug })
            .FirstOrDefaultAsync(CancellationToken.None)
            .ConfigureAwait(false);
        await mail.TellTeamAsync(request, tenant?.Name ?? "", tenant?.Slug ?? "").ConfigureAwait(false);
        return OwnChannelRequestOutcome.Sent;
    }

    public async Task<IReadOnlyList<OwnChannelRequestRow>> ListWaitingAsync(int max, CancellationToken ct)
    {
        var rows = await (
                from r in Waiting(central)
                join t in central.Tenants on r.TenantId equals t.Id
                orderby r.RequestedAtUtc, r.Id
                select new { t.Id, t.Name, t.Slug, r.RequestedByUserId, r.RequestedAtUtc })
            .Take(max)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows
            .Select(r => new OwnChannelRequestRow(
                r.Id, r.Name, r.Slug, r.RequestedByUserId is null, DateTime.SpecifyKind(r.RequestedAtUtc, DateTimeKind.Utc)))
            .ToList();
    }

    internal static OwnChannelRequest New(Guid tenantId, Guid? userId, DateTime nowUtc) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenantId,
        RequestedByUserId = userId,
        RequestedAtUtc = nowUtc
    };

    /// <summary>
    /// The open requests the team can answer: those of active Wasla Orders tenants without the right. One stored at the very
    /// moment the right was given stays open, and is not work.
    /// </summary>
    internal static IQueryable<OwnChannelRequest> Waiting(CentralDbContext central)
    {
        var tenants = central.Tenants.ActiveOrdersTenants();
        return central.OwnChannelRequests.AsNoTracking()
            .Where(r => r.ClosedAtUtc == null && tenants.Any(t => t.Id == r.TenantId && !t.HasOwnChannel));
    }
}
