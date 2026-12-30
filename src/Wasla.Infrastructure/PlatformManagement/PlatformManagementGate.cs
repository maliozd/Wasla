using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Tenant;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// <see cref="IPlatformManagementGate"/> over the tenant registry (<see cref="ITenantProductReader"/>: active and assigned
/// to Orders, read from CentralDb on every call, nothing cached).
/// </summary>
public sealed class PlatformManagementGate(ITenantProductReader products) : IPlatformManagementGate
{
    public Task<IReadOnlyList<Guid>> ListTenantsAsync(CancellationToken ct) => products.ListActiveOrdersTenantIdsAsync(ct);

    public async Task<PlatformManagementTenantAccess> CheckTenantAsync(Guid tenantId, CancellationToken ct)
    {
        if (tenantId == Guid.Empty)
            return PlatformManagementTenantAccess.NotOrdersTenant;

        return await products.IsActiveOrdersTenantAsync(tenantId, ct).ConfigureAwait(false)
            ? PlatformManagementTenantAccess.Allowed
            : PlatformManagementTenantAccess.NotOrdersTenant;
    }
}
