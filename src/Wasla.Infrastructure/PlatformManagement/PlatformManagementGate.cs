using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Plans;
using Wasla.Application.Abstractions.Tenant;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// <see cref="IPlatformManagementGate"/> over the tenant registry (<see cref="ITenantProductReader"/>: active and assigned
/// to Orders) and the business's package (<see cref="IPackageGate"/>), read from CentralDb on every call, nothing cached.
/// </summary>
public sealed class PlatformManagementGate(ITenantProductReader products, IPackageGate packages) : IPlatformManagementGate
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

    public async Task<PlatformManagementTenantAccess> CheckUseAsync(Guid tenantId, CancellationToken ct)
    {
        var access = await CheckTenantAsync(tenantId, ct).ConfigureAwait(false);
        return access == PlatformManagementTenantAccess.Allowed
            && !await packages.IncludesAsync(tenantId, PackageFeature.PlatformManagement, ct).ConfigureAwait(false)
                ? PlatformManagementTenantAccess.NotInPackage
                : access;
    }
}
