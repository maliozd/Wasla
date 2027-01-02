using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Tenant;
using TenantEntity = Wasla.Domain.Entities.Central.Tenant;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary><see cref="IOwnChannelGate"/> over the tenant registry. Nothing is cached, so an ended right stops the next order.</summary>
internal sealed class OwnChannelGate(CentralDbContext central, IOptionsMonitor<OwnChannelOptions> options) : IOwnChannelGate
{
    public Task<bool> IsOpenAsync(Guid tenantId, CancellationToken ct) => WithTheRight(central).AnyAsync(t => t.Id == tenantId, ct);

    public async Task<OwnChannelAccess> GetAccessAsync(Guid tenantId, CancellationToken ct)
    {
        var tenant = await central.Tenants
            .AsNoTracking()
            .ActiveOrdersTenants()
            .Where(t => t.Id == tenantId)
            .Select(t => new { t.HasOwnChannel, Ended = central.OwnChannelRightChanges.Any(c => c.TenantId == t.Id && !c.Granted) })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return tenant switch
        {
            null => OwnChannelAccess.None,
            { HasOwnChannel: true } => OwnChannelAccess.Open,
            _ when !options.CurrentValue.IsReleased => OwnChannelAccess.None,
            { Ended: true } => OwnChannelAccess.Ended,
            _ => OwnChannelAccess.Offered
        };
    }

    /// <summary>The tenants whose own channel is open.</summary>
    internal static IQueryable<TenantEntity> WithTheRight(CentralDbContext central) =>
        central.Tenants.AsNoTracking().ActiveOrdersTenants().Where(t => t.HasOwnChannel);
}
