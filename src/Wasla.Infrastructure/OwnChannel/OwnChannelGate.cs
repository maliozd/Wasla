using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Tenant;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary><see cref="IOwnChannelGate"/> over the tenant registry. Nothing is cached, so an ended right stops the next order.</summary>
internal sealed class OwnChannelGate(CentralDbContext central) : IOwnChannelGate
{
    public Task<bool> IsOpenAsync(Guid tenantId, CancellationToken ct) =>
        central.Tenants
            .AsNoTracking()
            .ActiveOrdersTenants()
            .AnyAsync(t => t.Id == tenantId && t.HasOwnChannel, ct);
}
