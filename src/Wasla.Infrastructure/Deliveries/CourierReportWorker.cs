using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Tenant;

namespace Wasla.Infrastructure.Deliveries;

/// <summary>
/// Has the couriers' reports finished once they can no longer be undone (Wasla.Worker only, WAS-428), restaurants side by
/// side. A hosted service of its own, apart from the order synchronization. It opens no tenant's database except those of
/// restaurants with a courier package, so while every package is closed it only asks CentralDb whether that is still so.
/// </summary>
public sealed class CourierReportWorker(IServiceScopeFactory scopes, TimeProvider time, ILogger<CourierReportWorker> logger) : BackgroundService
{
    internal const int ParallelTenants = 5;

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    /// <summary>A package closed this recently may have reports that were accepted while it was open.</summary>
    private static readonly TimeSpan ClosedPackagesFor = TimeSpan.FromDays(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish starting first.
        await Task.Yield();
        try
        {
            while (true)
            {
                await RunRoundAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(Interval, time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown. What was not finished is stored and is taken up after the start.
        }
    }

    internal async Task RunRoundAsync(CancellationToken ct)
    {
        List<Guid> tenants;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var central = scope.ServiceProvider.GetRequiredService<CentralDbContext>();
            var changedSince = time.GetUtcNow().UtcDateTime - ClosedPackagesFor;
            tenants = await central.Tenants.AsNoTracking()
                .ActiveOrdersTenants()
                .Where(tenant => tenant.CourierPackage != CourierPackage.Closed
                                 || central.CourierPackageChanges.Any(change => change.TenantId == tenant.Id && change.ChangedAtUtc > changedSince))
                .Select(tenant => tenant.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Courier reports: the tenants could not be read; the next round tries again. ExceptionType={ExceptionType}", ex.GetType().Name);
            return;
        }

        await Parallel.ForEachAsync(
            tenants,
            new ParallelOptions { MaxDegreeOfParallelism = ParallelTenants, CancellationToken = ct },
            async (tenantId, token) =>
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<CourierReportFinisher>().FinishDueAsync(tenantId, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    logger.LogWarning(
                        "Courier reports of one tenant could not be handled; the others go on and the next round tries again. TenantId={TenantId} ExceptionType={ExceptionType}",
                        tenantId, ex.GetType().Name);
                }
            }).ConfigureAwait(false);
    }
}
