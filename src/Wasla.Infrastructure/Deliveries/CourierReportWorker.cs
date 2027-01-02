using System.Collections.Concurrent;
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
/// <remarks>
/// A round writes what is due into the deliveries, which is local and short, and waits for nothing else. Telling the
/// platforms runs beside the rounds: a platform that answers slowly keeps its own restaurant busy, which the next rounds
/// leave alone until it is done, and holds up neither another restaurant nor the records of its own.
/// </remarks>
public sealed class CourierReportWorker(IServiceScopeFactory scopes, TimeProvider time, ILogger<CourierReportWorker> logger) : BackgroundService
{
    internal const int ParallelTenants = 5;

    /// <summary>For how many restaurants platforms are told at the same moment. One more waits for a later round.</summary>
    internal const int ParallelCalls = 20;

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    /// <summary>A package closed this recently may have reports that were accepted while it was open.</summary>
    private static readonly TimeSpan ClosedPackagesFor = TimeSpan.FromDays(1);

    private readonly ConcurrentDictionary<Guid, Task> _telling = new();
    private readonly SemaphoreSlim _calls = new(ParallelCalls);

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
        finally
        {
            // A platform that was told and the record of it belong together.
            await Task.WhenAll(_telling.Values).ConfigureAwait(false);
        }
    }

    /// <summary>Ends when every due report is in its delivery. What the platforms have to be told goes on afterwards.</summary>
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
                var recorded = default(CourierReportFinisher.Recorded);
                await ForTenantAsync(tenantId, async finisher => recorded = await finisher.RecordDueAsync(tenantId, token).ConfigureAwait(false), token).ConfigureAwait(false);
                if (recorded.AnyToTell)
                    StartTelling(tenantId, ct);
            }).ConfigureAwait(false);
    }

    /// <summary>The restaurant's running calls, or a finished task. For tests.</summary>
    internal Task Telling(Guid tenantId) => _telling.GetValueOrDefault(tenantId, Task.CompletedTask);

    private void StartTelling(Guid tenantId, CancellationToken ct)
    {
        if (!Telling(tenantId).IsCompleted || !_calls.Wait(0, CancellationToken.None))
            return;

        _telling[tenantId] = Task.Run(async () =>
        {
            try
            {
                await ForTenantAsync(tenantId, finisher => finisher.TellDueAsync(tenantId, ct), ct).ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                // Host shutdown, between two reports. The rest is stored and is taken up after the start.
            }
            finally
            {
                _calls.Release();
            }
        }, CancellationToken.None);
    }

    private async Task ForTenantAsync(Guid tenantId, Func<CourierReportFinisher, Task> handle, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await handle(scope.ServiceProvider.GetRequiredService<CourierReportFinisher>()).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(
                "Courier reports of one tenant could not be handled; the others go on and a later round tries again. TenantId={TenantId} ExceptionType={ExceptionType}",
                tenantId, ex.GetType().Name);
        }
    }
}
