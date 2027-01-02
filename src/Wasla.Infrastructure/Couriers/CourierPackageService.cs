using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.Infrastructure.Couriers;

/// <summary><see cref="ICourierPackageService"/> (WAS-381).</summary>
internal sealed class CourierPackageService(CentralDbContext central, TimeProvider time, ILogger<CourierPackageService> logger) : ICourierPackageService
{
    public async Task<CourierPackageResult> SetAsync(Guid tenantId, CourierPackage package, CourierPackageActor actor, CancellationToken ct)
    {
        if (!Enum.IsDefined(package))
            return new CourierPackageResult(CourierPackageOutcome.InvalidPackage);

        while (true)
        {
            var tenant = await central.Tenants.AsNoTracking()
                .Where(t => t.Id == tenantId)
                .Select(t => new { t.Name, t.CourierPackage, t.Product })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (tenant is null)
                return new CourierPackageResult(CourierPackageOutcome.TenantNotFound);
            if (tenant.CourierPackage.IsOpen() == package.IsOpen())
                return new CourierPackageResult(CourierPackageOutcome.Unchanged, tenant.Name);

            // An open package must not wait for a tenant that comes to Orders later.
            if (package.IsOpen() && tenant.Product != TenantProduct.Orders)
                return new CourierPackageResult(CourierPackageOutcome.NotOrdersTenant, tenant.Name);

            var nowUtc = time.GetUtcNow().UtcDateTime;
            await using var tx = await central.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            // Only from the package and the product just read, so every record says what the change really replaced. When
            // either changed in between, they are read again.
            var changed = await central.Tenants
                .Where(t => t.Id == tenantId && t.CourierPackage == tenant.CourierPackage && t.Product == tenant.Product)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.CourierPackage, package)
                    .SetProperty(t => t.UpdatedAt, nowUtc), ct)
                .ConfigureAwait(false);
            if (changed == 0)
                continue;

            var record = central.CourierPackageChanges.Add(new CourierPackageChange
            {
                TenantId = tenantId,
                Before = tenant.CourierPackage,
                After = package,
                ActorKind = actor.Kind,
                ActorId = actor.Id,
                ChangedAtUtc = nowUtc
            });
            try
            {
                await central.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                record.State = EntityState.Detached;
            }

            await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            logger.LogInformation(
                "Courier package changed. TenantId={TenantId} Before={Before} After={After} ActorKind={ActorKind} ActorId={ActorId}",
                tenantId, tenant.CourierPackage, package, actor.Kind, actor.Id);
            return new CourierPackageResult(CourierPackageOutcome.Changed, tenant.Name);
        }
    }
}
