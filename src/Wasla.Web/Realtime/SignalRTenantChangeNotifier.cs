using System.Diagnostics;
using Microsoft.AspNetCore.SignalR;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Realtime;

namespace Wasla.Web.Realtime;

/// <summary>
/// Wasla.Web's tenant change notifier: sends the notification to the tenant's group on <see cref="TenantEventsHub"/>,
/// and for a receipt that is now Pending also tells the tenant's Print Bridge devices, without any data
/// (<see cref="PrintBridgeHub"/>, WAS-364). It waits at most <see cref="SendTimeout"/> and never throws, so a
/// notification can never fail the work it reports.
/// Connections live in this process's memory: with more than one Wasla.Web instance a notification reaches only the
/// instance it was sent on; there is no backplane (one Web instance runs today).
/// </summary>
public sealed class SignalRTenantChangeNotifier : ITenantChangeNotifier
{
    public static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(2);

    private readonly IHubContext<TenantEventsHub> _hub;
    private readonly IHubContext<PrintBridgeHub> _devices;
    private readonly ILogger<SignalRTenantChangeNotifier> _logger;
    private readonly RealtimeMetrics _metrics;

    public SignalRTenantChangeNotifier(
        IHubContext<TenantEventsHub> hub,
        IHubContext<PrintBridgeHub> devices,
        ILogger<SignalRTenantChangeNotifier> logger,
        RealtimeMetrics metrics)
    {
        _hub = hub;
        _devices = devices;
        _logger = logger;
        _metrics = metrics;
    }

    public async Task NotifyAsync(Guid tenantId, TenantChange change, CancellationToken ct)
    {
        // Each change goes only to the group of the stream it belongs to, in its own message shape.
        (string Group, object Message)? target = change switch
        {
            PrintJobChanged printJob => (TenantEventGroups.PrintStatus(tenantId), TenantChangeClientMessage.From(printJob)),
            OrderChanged order => (TenantEventGroups.LiveScreen(tenantId), OrderChangeClientMessage.From(order)),
            AutomationSettingsChanged => (TenantEventGroups.LiveScreen(tenantId), new AutomationSettingsChangeClientMessage(AutomationSettingsChanged.TypeName)),
            _ => null
        };
        if (target is not { } send)
        {
            _metrics.NotificationHandled(RealtimeMetrics.Channels.Hub, change, RealtimeMetrics.NotificationResults.Unsupported);
            return;
        }

        var screens = SendAsync(
            tenantId,
            RealtimeMetrics.Streams.Of(change),
            token => _hub.Clients.Group(send.Group).SendAsync(TenantEventsHub.ClientMethod, send.Message, token),
            ct);

        // A job is announced as Pending only when it was created. Both sends run at once, so the caller waits no longer
        // than for one of them, and neither can hold the other back.
        var devices = change is PrintJobChanged { Status: PrintJobStatus.Pending }
            ? SendAsync(
                tenantId,
                RealtimeMetrics.Streams.PrintBridge,
                token => _devices.Clients.Group(PrintBridgeHub.Group(tenantId)).SendAsync(PrintBridgeHub.ReceiptsWaitingMethod, token),
                ct)
            : Task.CompletedTask;

        await Task.WhenAll(screens, devices).ConfigureAwait(false);
    }

    /// <summary>One group send, bounded by <see cref="SendTimeout"/> and measured; it never throws.</summary>
    private async Task SendAsync(Guid tenantId, string stream, Func<CancellationToken, Task> send, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            timeout.CancelAfter(SendTimeout);
            await send(timeout.Token).ConfigureAwait(false);
            Record(stream, RealtimeMetrics.NotificationResults.Sent, started);
        }
        catch (Exception ex)
        {
            var result = ex switch
            {
                OperationCanceledException when ct.IsCancellationRequested => RealtimeMetrics.NotificationResults.Cancelled,
                OperationCanceledException when timeout.IsCancellationRequested => RealtimeMetrics.NotificationResults.Timeout,
                _ => RealtimeMetrics.NotificationResults.Failed
            };
            Record(stream, result, started);
            _logger.LogWarning(
                "Live tenant notification could not be sent ({ExceptionType}). Stream={Stream}, TenantId={TenantId}",
                ex.GetType().Name,
                stream,
                tenantId);
        }
    }

    private void Record(string stream, string result, long started) =>
        _metrics.NotificationHandled(RealtimeMetrics.Channels.Hub, stream, result, RealtimeMetrics.Since(started));
}

/// <summary>
/// What a browser receives: the change type, identifiers, the status name and the order-scoped version. No order
/// content, customer data, receipt payload, device or token.
/// </summary>
public sealed record TenantChangeClientMessage(string Type, Guid OrderId, Guid PrintJobId, string Status, long Version)
{
    public static TenantChangeClientMessage From(PrintJobChanged change) =>
        new(PrintJobChanged.TypeName, change.OrderId, change.PrintJobId, change.Status.ToString(), change.Version);
}

/// <summary>
/// What a Live Screen receives when an order changed: the type, the order id and the change's version. No status,
/// customer, items, amounts or any other order content; the screen reads its snapshot.
/// </summary>
public sealed record OrderChangeClientMessage(string Type, Guid OrderId, long Version)
{
    public static OrderChangeClientMessage From(OrderChanged change) =>
        new(OrderChanged.TypeName, change.OrderId, change.Version);
}

/// <summary>
/// What a Live Screen receives when automatic approval or automatic receipts were switched on or off: the type only. No
/// setting and no value; the screen reads its snapshot.
/// </summary>
public sealed record AutomationSettingsChangeClientMessage(string Type);
