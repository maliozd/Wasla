using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary><see cref="IOwnChannelRightService"/> (WAS-412).</summary>
internal sealed class OwnChannelRightService(
    CentralDbContext central,
    ITenantDbContextFactory tenants,
    OwnChannelMail mail,
    TimeProvider time,
    ILogger<OwnChannelRightService> logger) : IOwnChannelRightService
{
    public async Task<OwnChannelRightResult> SetAsync(Guid tenantId, bool granted, Guid adminUserId, CancellationToken ct)
    {
        var tenant = await central.Tenants.AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => new { t.Name, t.Product, t.PrimaryDomain })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (tenant is null)
            return new OwnChannelRightResult(OwnChannelRightOutcome.TenantNotFound);
        if (granted && tenant.Product != TenantProduct.Orders)
            return new OwnChannelRightResult(OwnChannelRightOutcome.NotOrdersTenant, tenant.Name);

        var nowUtc = time.GetUtcNow().UtcDateTime;
        await using var tx = await central.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Of two simultaneous changes to the same value, one changes the row and writes the record.
        var changed = await central.Tenants
            .Where(t => t.Id == tenantId && t.HasOwnChannel != granted && (!granted || t.Product == TenantProduct.Orders))
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.HasOwnChannel, granted)
                .SetProperty(t => t.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false);
        if (changed == 0)
            return new OwnChannelRightResult(OwnChannelRightOutcome.Unchanged, tenant.Name);

        central.OwnChannelRightChanges.Add(new OwnChannelRightChange
        {
            TenantId = tenantId,
            Granted = granted,
            AdminUserId = adminUserId,
            ChangedAtUtc = nowUtc
        });
        await central.SaveChangesAsync(ct).ConfigureAwait(false);

        // Both values: a request stored at the very moment the right was given closes here when the right ends.
        var request = await central.OwnChannelRequests
            .FirstOrDefaultAsync(r => r.TenantId == tenantId && r.ClosedAtUtc == null, ct)
            .ConfigureAwait(false);
        if (request is not null)
        {
            request.ClosedAtUtc = nowUtc;
            request.ClosedByAdminUserId = adminUserId;
            await central.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        logger.LogInformation(
            "Own channel right changed. TenantId={TenantId} Granted={Granted} AdminUserId={AdminUserId}", tenantId, granted, adminUserId);
        if (granted && request is not null)
            await TellRestaurantAsync(tenantId, tenant.Name, tenant.PrimaryDomain, request.RequestedByUserId).ConfigureAwait(false);
        return new OwnChannelRightResult(OwnChannelRightOutcome.Changed, tenant.Name);
    }

    /// <summary>The Owner who asked, while they still are one; otherwise every active Owner.</summary>
    private async Task TellRestaurantAsync(Guid tenantId, string name, string primaryDomain, Guid? requestedBy)
    {
        List<OwnChannelMailRecipient> owners;
        try
        {
            await using var db = await tenants.CreateAsync(tenantId, CancellationToken.None).ConfigureAwait(false);
            var active = db.AppUsers.AsNoTracking().Where(u => u.IsActive && u.Role == UserRole.Owner);
            var asked = active.Where(u => u.Id == requestedBy);
            owners = await (requestedBy is not null && await asked.AnyAsync().ConfigureAwait(false) ? asked : active)
                .OrderBy(u => u.Email)
                .Select(u => new OwnChannelMailRecipient(u.Email, u.FullName, u.EmailLanguage))
                .ToListAsync()
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "The owners to tell about the own channel could not be read. TenantId={TenantId} ExceptionType={ExceptionType}", tenantId, ex.GetType().Name);
            return;
        }

        await mail.TellRestaurantAsync(tenantId, name, primaryDomain, owners).ConfigureAwait(false);
    }
}
