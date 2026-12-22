using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// Retires a tenant's open Yemeksepeti setup when its Yemeksepeti connection is removed (WAS-328): its Remote ID then
/// routes no order and is never given again. Connecting again starts a new setup with a new Remote ID.
/// </summary>
public interface IYemeksepetiSetupRetirement
{
    /// <summary>
    /// Retires the setup. A failure is logged, not thrown: the connection is already gone, a setup without a connection
    /// routes no order, and the tenant's next Yemeksepeti request retires it.
    /// </summary>
    Task RetireAsync(Guid tenantId, CancellationToken ct);
}

/// <inheritdoc cref="IYemeksepetiSetupRetirement"/>
public sealed class YemeksepetiSetupRetirement(
    CentralDbContext central,
    TimeProvider time,
    ILogger<YemeksepetiSetupRetirement> logger) : IYemeksepetiSetupRetirement
{
    public async Task RetireAsync(Guid tenantId, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        try
        {
            var retired = await central.YemeksepetiRestaurantLinks
                .Where(l => l.TenantId == tenantId && l.RetiredAtUtc == null)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.RetiredAtUtc, now).SetProperty(l => l.UpdatedAtUtc, now), ct);
            if (retired > 0)
                logger.LogInformation("Yemeksepeti setup retired with its removed connection. TenantId={TenantId}", tenantId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Yemeksepeti setup could not be retired after its connection was removed. TenantId={TenantId}", tenantId);
        }
    }
}
