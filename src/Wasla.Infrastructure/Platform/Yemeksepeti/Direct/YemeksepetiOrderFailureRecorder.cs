using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wasla.Infrastructure.Sync;

namespace Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

/// <summary>
/// Remembers that Wasla could not take an order for a known restaurant (WAS-344), so that restaurant's Live Screen shows
/// a connection issue until the next order Wasla takes. Runs after the middleware has its answer, on its own scope, so it
/// neither changes nor delays the answer, and it never throws.
/// <para>
/// The record is on the restaurant's setup in CentralDb, which the receiver has already read to route the order, so a
/// failure of the tenant database itself is recorded too. When CentralDb is unreachable nothing can be recorded; the
/// failure is then only in the log. A Remote ID that no setup holds, and a tenant Wasla Orders does not serve, mark
/// nobody.
/// </para>
/// </summary>
public sealed class YemeksepetiOrderFailureRecorder(
    IServiceScopeFactory scopes,
    ILogger<YemeksepetiOrderFailureRecorder> logger)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>An authenticated order for <paramref name="remoteId"/> was refused or could not be stored.</summary>
    public Task OrderNotTakenAsync(string remoteId, DateTime atUtc, CancellationToken stopping) =>
        RunAsync(
            async (services, ct) =>
            {
                var links = services.GetRequiredService<YemeksepetiRestaurantLinkStore>();
                var route = await links.FindRouteAsync(remoteId, ct).ConfigureAwait(false);
                if (route is null
                    || !await services.GetRequiredService<OrderSyncService>().ServesTenantAsync(route.TenantId, ct).ConfigureAwait(false))
                    return;

                await links.RecordOrderFailureAsync(route.LinkId, atUtc, ct).ConfigureAwait(false);
                logger.LogWarning(
                    "A Yemeksepeti order was not taken; the restaurant's Live Screen shows a connection issue until the next order is. TenantId={TenantId}",
                    route.TenantId);
            },
            stopping);

    /// <summary>Wasla took an order for the setup <paramref name="linkId"/>, new or repeated.</summary>
    public Task OrderTakenAsync(Guid linkId, DateTime atUtc, CancellationToken stopping) =>
        RunAsync(
            (services, ct) => services.GetRequiredService<YemeksepetiRestaurantLinkStore>().ClearOrderFailureAsync(linkId, atUtc, ct),
            stopping);

    private async Task RunAsync(Func<IServiceProvider, CancellationToken, Task> record, CancellationToken stopping)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            limit.CancelAfter(Timeout);
            await using var scope = scopes.CreateAsyncScope();
            await record(scope.ServiceProvider, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Whether Yemeksepeti orders are being taken could not be recorded for the restaurant's Live Screen.");
        }
    }
}
