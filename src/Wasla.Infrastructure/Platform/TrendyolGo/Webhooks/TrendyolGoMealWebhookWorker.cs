using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

/// <summary>
/// Has the stored Trendyol GO Meal webhook events processed (Wasla.Worker only, WAS-175), restaurants side by side. A hosted
/// service of its own beside the order synchronization, which keeps polling on its own schedule. It never waits for a
/// restaurant: one that hangs keeps its own place, for <see cref="TrendyolGoMealWebhookProcessor.RunLimit"/> at most, and
/// the others go on in the next look. Ends at once while the webhook is off.
/// </summary>
public sealed class TrendyolGoMealWebhookWorker(
    IServiceScopeFactory scopes,
    IOptions<TrendyolGoMealWebhookOptions> options,
    TimeProvider time,
    ILogger<TrendyolGoMealWebhookWorker> logger) : BackgroundService
{
    internal const int ParallelRestaurants = 5;

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ErrorInterval = TimeSpan.FromSeconds(15);

    /// <summary>The restaurants worked on now, by connection.</summary>
    private readonly ConcurrentDictionary<Guid, Task> _running = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish starting first.
        await Task.Yield();
        if (!options.Value.Enabled)
            return;

        logger.LogInformation("Trendyol GO Meal webhook events are processed. IntervalSeconds={IntervalSeconds}", Interval.TotalSeconds);
        try
        {
            while (true)
            {
                var wait = Interval;
                try
                {
                    await StartDueAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Trendyol GO Meal webhook events could not be looked up; trying again shortly.");
                    wait = ErrorInterval;
                }

                await Task.Delay(wait, time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown. What was not finished is taken up again when its claim ends.
            await WhenIdleAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Starts a run for each restaurant with due events, as far as places are free, and does not wait for them.</summary>
    internal async Task StartDueAsync(CancellationToken ct)
    {
        var free = ParallelRestaurants - _running.Count;
        if (free <= 0)
            return;

        IReadOnlyList<TrendyolGoWebhookDueConnection> due;
        await using (var scope = scopes.CreateAsyncScope())
        {
            due = await scope.ServiceProvider.GetRequiredService<TrendyolGoMealWebhookProcessor>()
                .FindDueAsync(_running.Keys.ToList(), free, ct)
                .ConfigureAwait(false);
        }

        foreach (var connection in due)
        {
            var place = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_running.TryAdd(connection.ConnectionId, place.Task))
                _ = Task.Run(() => RunAsync(connection, place, ct), CancellationToken.None);
        }
    }

    /// <summary>Completes when no restaurant is being worked on.</summary>
    internal Task WhenIdleAsync() => Task.WhenAll(_running.Values);

    private async Task RunAsync(TrendyolGoWebhookDueConnection connection, TaskCompletionSource place, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TrendyolGoMealWebhookProcessor>().ProcessAsync(connection, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Trendyol GO Meal webhook events of one restaurant could not be processed; they are taken up again. TenantId={TenantId}", connection.TenantId);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Host shutdown.
        }
        finally
        {
            _running.TryRemove(connection.ConnectionId, out _);
            place.SetResult();
        }
    }
}
