using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wasla.Infrastructure.Sync;

namespace Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

/// <summary>
/// Runs a dispatched Yemeksepeti order's automatic approval once the middleware has Wasla's answer (WAS-339). Accepting
/// inside the Dispatch Order request asked the middleware to accept an order it had not had acknowledged yet, and an
/// error or timeout there left the approval unconfirmed for good. The approval runs on its own scope, because the
/// request's scope ends with the request. A failure is logged and leaves the approval Due, which the Worker's recovery
/// runs (WAS-178). Two runs never both call the provider: the approval holds the order action claim.
/// </summary>
public sealed class YemeksepetiDispatchAutomation(
    IServiceScopeFactory scopes,
    ILogger<YemeksepetiDispatchAutomation> logger)
{
    /// <summary>Runs the automation the dispatched order owes, if any. <paramref name="ct"/> is the host's stop.</summary>
    public async Task RunAsync(YemeksepetiDispatchResult result, CancellationToken ct)
    {
        if (result.Order is not { } order)
            return;

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var sync = scope.ServiceProvider.GetRequiredService<OrderSyncService>();
            await sync.RunPushedOrderAutomationAsync(order.TenantId, order.OrderId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Yemeksepeti order automation after the answer failed; the Worker's recovery runs what the order still owes. TenantId={TenantId} OrderId={OrderId}",
                order.TenantId,
                order.OrderId);
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation(
                "Yemeksepeti order automation after the answer stopped with the host; the Worker's recovery runs what the order still owes. TenantId={TenantId} OrderId={OrderId}",
                order.TenantId,
                order.OrderId);
        }
    }
}
