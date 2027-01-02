using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Plans;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Tenant;

namespace Wasla.Infrastructure.Plans;

/// <summary><see cref="IPackageGate"/> over the tenant registry. Nothing is cached.</summary>
public sealed class PackageGate(CentralDbContext central) : IPackageGate
{
    public Task<TenantPackage?> GetPackageAsync(Guid tenantId, CancellationToken ct) =>
        central.Tenants
            .AsNoTracking()
            .ActiveOrdersTenants()
            .Where(t => t.Id == tenantId)
            .Select(t => (TenantPackage?)t.Package)
            .FirstOrDefaultAsync(ct);
}
