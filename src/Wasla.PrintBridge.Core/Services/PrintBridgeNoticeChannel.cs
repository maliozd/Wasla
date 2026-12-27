using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;

namespace Wasla.PrintBridge.Services;

/// <summary>The device a notice connection is opened for. A change of any value needs a new connection.</summary>
internal sealed record PrintBridgeNoticeTarget(string ServerUrl, string AgentToken, Guid InstallationId)
{
    /// <summary>Without the values: the token must not reach a log through this record's text.</summary>
    public override string ToString() => nameof(PrintBridgeNoticeTarget);
}

/// <summary>One connection on which the server says that receipts are waiting (WAS-364).</summary>
internal interface IPrintBridgeNoticeChannel
{
    /// <summary>
    /// Opens one connection and returns when it has ended; it does not connect again. A connection that could not be opened
    /// throws. <paramref name="onReady"/> runs once the server will announce every later receipt, <paramref name="onReceiptsWaiting"/>
    /// on every notice. Cancelling closes the connection.
    /// </summary>
    Task RunAsync(PrintBridgeNoticeTarget target, Action onReady, Action onReceiptsWaiting, CancellationToken ct);
}

/// <summary>
/// The device hub of Wasla.Web (docs/architecture/realtime.md#print-bridge-device-hub-was-364) over a WebSocket. The two
/// messages carry no data; receipts are read, claimed and reported over HTTP as before. The connection gets no logger, so the
/// SignalR client can write neither the device token nor an answer of the server.
/// </summary>
internal sealed class SignalRPrintBridgeNoticeChannel(string appVersion) : IPrintBridgeNoticeChannel
{
    internal const string HubPath = "hubs/print-bridge";
    internal const string ReadyMessage = "printBridgeReady";
    internal const string ReceiptsWaitingMessage = "receiptsWaiting";

    public async Task RunAsync(PrintBridgeNoticeTarget target, Action onReady, Action onReceiptsWaiting, CancellationToken ct)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // No WithAutomaticReconnect: PrintBridgeNoticeListener connects again, also where the client would not (after a close
        // by the server and after a failed first start).
        var connection = new HubConnectionBuilder()
            .WithUrl($"{target.ServerUrl.TrimEnd('/')}/{HubPath}", options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.Headers["X-PrintBridge-Token"] = target.AgentToken;
                options.Headers["X-PrintBridge-Version"] = appVersion;
                if (target.InstallationId != Guid.Empty)
                    options.Headers["X-PrintBridge-Installation-Id"] = target.InstallationId.ToString("D");
                // A redirect would carry the device token to another address (WAS-191). It ends the attempt instead.
                options.HttpMessageHandlerFactory = handler =>
                {
                    ((HttpClientHandler)handler).AllowAutoRedirect = false;
                    return handler;
                };
            })
            .Build();
        await using (connection.ConfigureAwait(false))
        {
            connection.On(ReadyMessage, onReady);
            connection.On(ReceiptsWaitingMessage, onReceiptsWaiting);
            connection.Closed += _ =>
            {
                closed.TrySetResult();
                return Task.CompletedTask;
            };
            await connection.StartAsync(ct).ConfigureAwait(false);
            await closed.Task.WaitAsync(ct).ConfigureAwait(false);
        }
    }
}
