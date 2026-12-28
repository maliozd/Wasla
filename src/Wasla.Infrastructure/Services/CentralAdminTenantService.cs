using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Admin;
using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// The existing central activate/deactivate write. Read-only Admin views use
/// <see cref="CentralAdminTenantOperationsService"/>.
/// </summary>
public sealed class CentralAdminTenantService : ICentralAdminTenantService
{
    private readonly CentralDbContext _db;
    private readonly ILogger<CentralAdminTenantService> _logger;

    public CentralAdminTenantService(CentralDbContext db, ILogger<CentralAdminTenantService> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task<TenantActiveStateResult> SetTenantActiveStateAsync(
        Guid tenantId,
        bool isActive,
        Guid adminUserId,
        CancellationToken ct)
    {
        var entity = await _db.Tenants.FirstOrDefaultAsync(x => x.Id == tenantId, ct).ConfigureAwait(false);
        if (entity is null)
        {
            _logger.LogInformation("SetTenantActiveState: tenant {Id} not found", tenantId);
            return new TenantActiveStateResult(TenantActiveStateOutcome.NotFound, null);
        }

        if (entity.IsActive == isActive)
            return new TenantActiveStateResult(TenantActiveStateOutcome.Unchanged, entity.Name);

        entity.IsActive = isActive;
        entity.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);

        // The only record of who changed the state: CentralDb keeps the state itself, not its history.
        _logger.LogInformation(
            "Central Admin {AdminUserId} set tenant {TenantId} ({Slug}) active state to {IsActive}",
            adminUserId,
            entity.Id,
            entity.Slug,
            isActive);
        return new TenantActiveStateResult(TenantActiveStateOutcome.Changed, entity.Name);
    }
}
