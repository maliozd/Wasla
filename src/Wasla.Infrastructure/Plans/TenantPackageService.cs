using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Plans;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.Infrastructure.Plans;

/// <summary><see cref="ITenantPackageService"/>.</summary>
internal sealed class TenantPackageService(CentralDbContext central, TimeProvider time, ILogger<TenantPackageService> logger) : ITenantPackageService
{
    public async Task<TenantPackageResult> SetAsync(Guid tenantId, TenantPackage package, TenantPackageActor actor, CancellationToken ct)
    {
        if (!Enum.IsDefined(package))
            return new TenantPackageResult(TenantPackageOutcome.InvalidPackage);

        while (true)
        {
            var tenant = await central.Tenants.AsNoTracking()
                .Where(t => t.Id == tenantId)
                .Select(t => new { t.Name, t.Package, t.Product })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (tenant is null)
                return new TenantPackageResult(TenantPackageOutcome.TenantNotFound);
            if (tenant.Product != TenantProduct.Orders)
                return new TenantPackageResult(TenantPackageOutcome.NotOrdersTenant, tenant.Name);
            if (tenant.Package == package)
                return new TenantPackageResult(TenantPackageOutcome.Unchanged, tenant.Name);

            var nowUtc = time.GetUtcNow().UtcDateTime;
            await using var tx = await central.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            // Only from the package and the product just read, so every record says what the change really replaced. When
            // either changed in between, they are read again.
            var changed = await central.Tenants
                .Where(t => t.Id == tenantId && t.Package == tenant.Package && t.Product == tenant.Product)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.Package, package)
                    .SetProperty(t => t.UpdatedAt, nowUtc), ct)
                .ConfigureAwait(false);
            if (changed == 0)
                continue;

            central.TenantPackageChanges.Add(new TenantPackageChange
            {
                TenantId = tenantId,
                Before = tenant.Package,
                After = package,
                ActorKind = actor.Kind,
                ActorId = actor.Id,
                ChangedAtUtc = nowUtc
            });
            await central.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);

            logger.LogInformation(
                "Package changed. TenantId={TenantId} Before={Before} After={After} ActorKind={ActorKind} ActorId={ActorId}",
                tenantId, tenant.Package, package, actor.Kind, actor.Id);
            return new TenantPackageResult(TenantPackageOutcome.Changed, tenant.Name);
        }
    }
}
