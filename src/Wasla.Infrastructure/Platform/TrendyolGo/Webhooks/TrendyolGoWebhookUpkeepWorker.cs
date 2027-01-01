using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

/// <summary>
/// The upkeep of the Trendyol GO webhook (Wasla.Worker only, WAS-175): keeps the routes current every minute and deletes
/// old events every hour. A hosted service of its own, so a slow tenant database takes neither the order
/// synchronization's time nor the events'. Ends at once while the webhook is off.
/// </summary>
public sealed class TrendyolGoWebhookUpkeepWorker(
    IServiceScopeFactory scopes,
    IOptions<TrendyolGoMealWebhookOptions> options,
    TimeProvider time,
    ILogger<TrendyolGoWebhookUpkeepWorker> logger) : BackgroundService
{
    /// <summary>A new or changed store gets its events after this time at the latest; polling brings its orders meanwhile.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long an event is kept. An order is over within a day or so; the rest is for looking back. A repeat Trendyol GO
    /// sends is at most a day old.
    /// </summary>
    internal static readonly TimeSpan EventsKeptFor = TimeSpan.FromDays(14);

    private static readonly TimeSpan DeletionInterval = TimeSpan.FromHours(1);
    private const int DeletionBatch = 1000;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish starting first.
        await Task.Yield();
        if (!options.Value.Enabled)
            return;

        logger.LogInformation("Trendyol GO webhook routes are kept current. IntervalSeconds={IntervalSeconds}", Interval.TotalSeconds);
        var nextDeletion = DateTimeOffset.MinValue;
        try
        {
            while (true)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<TrendyolGoWebhookRoutePublisher>().PublishAsync(stoppingToken).ConfigureAwait(false);
                    if (time.GetUtcNow() >= nextDeletion)
                    {
                        await DeleteOldEventsAsync(scope.ServiceProvider.GetRequiredService<CentralDbContext>(), time.GetUtcNow().UtcDateTime, stoppingToken).ConfigureAwait(false);
                        nextDeletion = time.GetUtcNow() + DeletionInterval;
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "The upkeep of the Trendyol GO webhook failed; the next round tries again.");
                }

                await Task.Delay(Interval, time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown, also when it surfaces as a database error.
        }
    }

    /// <summary>
    /// Deletes the events received more than <see cref="EventsKeptFor"/> ago, whatever became of them, in small steps so
    /// that arriving events never wait long.
    /// </summary>
    internal static async Task<int> DeleteOldEventsAsync(CentralDbContext central, DateTime nowUtc, CancellationToken ct)
    {
        var before = nowUtc - EventsKeptFor;
        var deleted = 0;
        while (true)
        {
            var step = await central.TrendyolGoWebhookEvents
                .Where(e => e.ReceivedAtUtc < before)
                .OrderBy(e => e.ReceivedAtUtc)
                .Take(DeletionBatch)
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
            deleted += step;
            if (step < DeletionBatch)
                return deleted;
        }
    }
}
