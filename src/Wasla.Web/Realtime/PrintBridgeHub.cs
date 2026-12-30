using Microsoft.AspNetCore.SignalR;
using Wasla.Infrastructure.Realtime;
using Wasla.Web.Middleware;
using Wasla.Web.PrintBridge;

namespace Wasla.Web.Realtime;

/// <summary>
/// Tells a restaurant's Print Bridge devices that receipts are waiting (WAS-364), so they read them over HTTP at once
/// instead of at their next poll. The wire contract is in docs/architecture/realtime.md#print-bridge-device-hub-was-364.
/// <para>
/// It has no method a client can call and no message carries data. The device was admitted by
/// <see cref="PrintBridgeAuthMiddleware"/>, the token check of the device API, on the negotiate and the connect request;
/// its tenant, and with it the group, come from that result alone. <see cref="RealtimeSessionRevalidator"/> checks an open
/// connection again and closes it once the device would be refused.
/// </para>
/// </summary>
public sealed class PrintBridgeHub : Hub
{
    public const string Path = "/hubs/print-bridge";

    /// <summary>
    /// Sent to the caller, without arguments, once its group is joined. The device reads its pending receipts on it: one
    /// created before the join was not announced to this connection.
    /// </summary>
    public const string ReadyMethod = "printBridgeReady";

    /// <summary>Sent to every device of a tenant, without arguments, when a receipt was created as Pending.</summary>
    public const string ReceiptsWaitingMethod = "receiptsWaiting";

    // Context.Items key: set for an admitted connection, so OnDisconnectedAsync balances the active count.
    private static readonly object AdmittedKey = new();

    private readonly RealtimeSessionRevalidator _revalidator;
    private readonly RealtimeMetrics _metrics;

    public PrintBridgeHub(RealtimeSessionRevalidator revalidator, RealtimeMetrics metrics)
    {
        _revalidator = revalidator;
        _metrics = metrics;
    }

    /// <summary>One tenant's devices; built only from a server-side tenant id.</summary>
    public static string Group(Guid tenantId) => $"tenant:{tenantId:N}:print-bridge";

    public override async Task OnConnectedAsync()
    {
        var http = Context.GetHttpContext();
        var device = http is null ? null : PrintBridgeContext.Get(http);
        if (device is null)
        {
            // Not reachable behind the middleware; without its result there is no tenant to join.
            _metrics.ConnectionNotAdmitted(RealtimeMetrics.ConnectionResults.Refused, RealtimeMetrics.Attempts.Unknown);
            Context.Abort();
            return;
        }

        try
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, Group(device.TenantId), Context.ConnectionAborted);
        }
        catch
        {
            _metrics.ConnectionNotAdmitted(RealtimeMetrics.ConnectionResults.Failed, RealtimeMetrics.Attempts.Unknown);
            throw;
        }

        Context.Items[AdmittedKey] = true;
        _metrics.ConnectionAdmitted(RealtimeMetrics.Streams.PrintBridge, RealtimeMetrics.Attempts.Unknown);
        _revalidator.WatchDevice(
            Context,
            device,
            PrintBridgeAuthMiddleware.ReadToken(http!.Request) ?? string.Empty,
            PrintBridgeAuthMiddleware.ReadInstallationId(http.Request));
        await base.OnConnectedAsync();
        await Clients.Caller.SendAsync(ReadyMethod, Context.ConnectionAborted);
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        var closedBy = _revalidator.TakeCloseReason(Context);
        if (Context.Items.ContainsKey(AdmittedKey))
        {
            _metrics.ConnectionClosed(
                RealtimeMetrics.Streams.PrintBridge,
                closedBy ?? (exception is null ? RealtimeMetrics.CloseReasons.Closed : RealtimeMetrics.CloseReasons.Error));
        }

        return base.OnDisconnectedAsync(exception);
    }
}
