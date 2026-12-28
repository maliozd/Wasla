using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Tenant;

namespace Wasla.Infrastructure.Couriers;

/// <summary>
/// Open for an active Orders tenant with a courier package (WAS-381). Reads CentralDb on every call and caches nothing, so
/// a change of the package reaches every process with its next operation.
/// </summary>
public sealed class CourierModuleGate(CentralDbContext central) : ICourierModuleGate
{
    public Task<bool> IsOpenAsync(Guid tenantId, CancellationToken ct) =>
        central.Tenants
            .AsNoTracking()
            .ActiveOrdersTenants()
            .AnyAsync(t => t.Id == tenantId && t.CourierPackage != CourierPackage.Closed, ct);
}
