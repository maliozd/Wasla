using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary><see cref="IOwnChannelRightService"/> (WAS-412).</summary>
internal sealed class OwnChannelRightService(CentralDbContext central, TimeProvider time, ILogger<OwnChannelRightService> logger) : IOwnChannelRightService
{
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

        var nowUtc = time.GetUtcNow().UtcDateTime;
        await using var tx = await central.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Of two simultaneous changes to the same value, one changes the row and writes the record.
        var changed = await central.Tenants
            .Where(t => t.Id == tenantId && t.HasOwnChannel != granted && (!granted || t.Product == TenantProduct.Orders))
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.HasOwnChannel, granted)
                .SetProperty(t => t.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false);
        if (changed == 0)
            return new OwnChannelRightResult(OwnChannelRightOutcome.Unchanged, tenant.Name);

        central.OwnChannelRightChanges.Add(new OwnChannelRightChange
        {
            TenantId = tenantId,
            Granted = granted,
            AdminUserId = adminUserId,
            ChangedAtUtc = nowUtc
        });
        await central.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        logger.LogInformation(
            "Own channel right changed. TenantId={TenantId} Granted={Granted} AdminUserId={AdminUserId}", tenantId, granted, adminUserId);
        return new OwnChannelRightResult(OwnChannelRightOutcome.Changed, tenant.Name);
    }
}
