using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Infrastructure.Options;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// <see cref="IPlatformManagementGate"/> over <see cref="PlatformManagementOptions"/> and the tenant's Orders assignment
/// (<see cref="ITenantProductReader"/>, which reads CentralDb on every call and caches nothing).
/// </summary>
public sealed class PlatformManagementGate(IOptions<PlatformManagementOptions> options, ITenantProductReader products)
    : IPlatformManagementGate
{
    private IReadOnlySet<Guid>? _openTenantIds;

    public IReadOnlySet<Guid> OpenTenantIds => _openTenantIds ??= options.Value.OpenTenantIds();

    public async Task<PlatformManagementTenantAccess> CheckTenantAsync(Guid tenantId, CancellationToken ct)
    {
        if (tenantId == Guid.Empty || !OpenTenantIds.Contains(tenantId))
            return PlatformManagementTenantAccess.OutsideGate;

        return await products.IsOrdersTenantAsync(tenantId, ct).ConfigureAwait(false)
            ? PlatformManagementTenantAccess.Allowed
            : PlatformManagementTenantAccess.NotOrdersTenant;
    }
}
