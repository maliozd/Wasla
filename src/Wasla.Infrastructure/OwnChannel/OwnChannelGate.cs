using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Tenant;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary><see cref="IOwnChannelGate"/> over the tenant registry. Nothing is cached, so an ended right stops the next order.</summary>
internal sealed class OwnChannelGate(CentralDbContext central, IOptionsMonitor<OwnChannelOptions> options) : IOwnChannelGate
{
    public Task<bool> IsOpenAsync(Guid tenantId, CancellationToken ct) =>
        central.Tenants
            .AsNoTracking()
            .ActiveOrdersTenants()
            .AnyAsync(t => t.Id == tenantId && t.HasOwnChannel, ct);

    public async Task<OwnChannelAccess> GetAccessAsync(Guid tenantId, CancellationToken ct)
    {
        var hasRight = await central.Tenants
            .AsNoTracking()
            .ActiveOrdersTenants()
            .Where(t => t.Id == tenantId)
            .Select(t => (bool?)t.HasOwnChannel)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return hasRight switch
        {
            true => OwnChannelAccess.Open,
            false when options.CurrentValue.IsReleased => OwnChannelAccess.Offered,
            _ => OwnChannelAccess.None
        };
    }
}
