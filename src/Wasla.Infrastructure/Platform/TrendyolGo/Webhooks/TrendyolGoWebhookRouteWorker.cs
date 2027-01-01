using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

/// <summary>
/// Keeps the Trendyol GO webhook routes current (Wasla.Worker only, WAS-175): a hosted service of its own, so a slow tenant
/// database never takes the order synchronization's time. Ends at once while the webhook is off.
/// </summary>
public sealed class TrendyolGoWebhookRouteWorker(
    IServiceScopeFactory scopes,
    IOptions<TrendyolGoMealWebhookOptions> options,
    TimeProvider time,
    ILogger<TrendyolGoWebhookRouteWorker> logger) : BackgroundService
{
    /// <summary>A new or changed store gets its events after this time at the latest; polling brings its orders meanwhile.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish starting first.
        await Task.Yield();
        if (!options.Value.Enabled)
            return;

        logger.LogInformation("Trendyol GO webhook routes are kept current. IntervalSeconds={IntervalSeconds}", Interval.TotalSeconds);
        try
        {
            while (true)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<TrendyolGoWebhookRoutePublisher>().PublishAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Trendyol GO webhook routes could not be updated; the next round tries again.");
                }

                await Task.Delay(Interval, time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown, also when it surfaces as a database error.
        }
    }
}
