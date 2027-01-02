using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Tenant;
using TenantEntity = Wasla.Domain.Entities.Central.Tenant;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary><see cref="IOwnChannelRightService"/> (WAS-412, WAS-410).</summary>
internal sealed class OwnChannelRightService(
    CentralDbContext central,
    IOwnChannelGate gate,
    TimeProvider time,
    ILogger<OwnChannelRightService> logger) : IOwnChannelRightService
{
    public async Task<bool> OpenAsync(Guid tenantId, Guid userId, CancellationToken ct)
    {
        var access = await gate.GetAccessAsync(tenantId, ct).ConfigureAwait(false);
        if (access != OwnChannelAccess.Offered)
            return access == OwnChannelAccess.Open;

        // The same conditions again in the update itself: the team may end or give the right at the same moment.
        var offered = central.Tenants.ActiveOrdersTenants()
            .Where(t => t.Id == tenantId && !t.HasOwnChannel && !central.OwnChannelRightChanges.Any(c => c.TenantId == t.Id && !c.Granted));
        return await ChangeAsync(offered, new OwnChannelRightChange { TenantId = tenantId, Granted = true, UserId = userId }, ct).ConfigureAwait(false)
            || await gate.IsOpenAsync(tenantId, ct).ConfigureAwait(false);
    }

    public async Task<OwnChannelRightResult> SetAsync(Guid tenantId, bool granted, Guid adminUserId, CancellationToken ct)
    {
        var tenant = await central.Tenants.AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => new { t.Name, t.Product })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (tenant is null)
            return new OwnChannelRightResult(OwnChannelRightOutcome.TenantNotFound);
        if (granted && tenant.Product != TenantProduct.Orders)
            return new OwnChannelRightResult(OwnChannelRightOutcome.NotOrdersTenant, tenant.Name);

        var other = central.Tenants.Where(t => t.Id == tenantId && t.HasOwnChannel != granted && (!granted || t.Product == TenantProduct.Orders));
        var changed = await ChangeAsync(
            other, new OwnChannelRightChange { TenantId = tenantId, Granted = granted, AdminUserId = adminUserId }, ct).ConfigureAwait(false);
        return new OwnChannelRightResult(changed ? OwnChannelRightOutcome.Changed : OwnChannelRightOutcome.Unchanged, tenant.Name);
    }

    /// <summary>
    /// Writes the right and its record together, and closes the request an ended right leaves without an answer. Of two
    /// simultaneous changes to the same value, one changes the row and writes the record.
    /// </summary>
    private async Task<bool> ChangeAsync(IQueryable<TenantEntity> tenant, OwnChannelRightChange change, CancellationToken ct)
    {
        var nowUtc = time.GetUtcNow().UtcDateTime;
        await using var tx = await central.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var changed = await tenant
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.HasOwnChannel, change.Granted)
                .SetProperty(t => t.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false);
        if (changed == 0)
            return false;

        change.ChangedAtUtc = nowUtc;
        central.OwnChannelRightChanges.Add(change);
        await central.SaveChangesAsync(ct).ConfigureAwait(false);
        if (!change.Granted)
        {
            await central.OwnChannelRequests
                .Where(r => r.TenantId == change.TenantId && r.Status == OwnChannelRequestStatus.Open)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, OwnChannelRequestStatus.Closed)
                    .SetProperty(r => r.DecidedAtUtc, nowUtc)
                    .SetProperty(r => r.DecidedByAdminUserId, change.AdminUserId), ct)
                .ConfigureAwait(false);
        }

        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        logger.LogInformation(
            "Own channel right changed. TenantId={TenantId} Granted={Granted} AdminUserId={AdminUserId} UserId={UserId}",
            change.TenantId, change.Granted, change.AdminUserId, change.UserId);
        return true;
    }
}
