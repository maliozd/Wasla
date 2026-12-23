using Wasla.Application.Abstractions.Orders;

namespace Wasla.Application.Orders;

/// <summary>
/// When the Live Screen tells the restaurant that receipts are not printing (WAS-340). The thresholds are the owner's
/// decision of 2026-12-23. Print Bridge asks for new receipts every 5 seconds while idle and every 15 seconds after an
/// error (<c>PrintBridgeOptions</c>), and every request it makes records the device as seen, so each threshold is many
/// times what a working setup needs.
/// </summary>
public static class LiveScreenPrintRules
{
    /// <summary>
    /// A receipt still Pending this long after it was created has not been taken by Print Bridge: the computer is off,
    /// Print Bridge is stopped or offline, or Windows reports the printer offline, paused or in error (Print Bridge then
    /// leaves the receipt Pending, see <c>docs/integrations/print-bridge.md</c>).
    /// </summary>
    public static readonly TimeSpan WaitingAfter = TimeSpan.FromMinutes(1);

    /// <summary>
    /// A receipt still Printing this long after Print Bridge took it has not been reported: it waits in the Windows print
    /// queue, Print Bridge asks the person at the printer whether it printed ("Needs checking"), or the answer to its
    /// claim was lost.
    /// </summary>
    public static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(3);

    /// <summary>An active device whose last request is older than this is not seen.</summary>
    public static readonly TimeSpan PrintBridgeUnseenAfter = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long a failed receipt is shown when nobody prints the order again. A new receipt for the order replaces it at
    /// once, and the order's cancellation removes it.
    /// </summary>
    public static readonly TimeSpan FailedShownFor = TimeSpan.FromHours(2);

    /// <summary>
    /// Whether the tenant's Print Bridge is seen: <see cref="LiveScreenPrintBridgePresence.NoDevice"/> without an active
    /// device, <see cref="LiveScreenPrintBridgePresence.Seen"/> when an active device made a request within
    /// <see cref="PrintBridgeUnseenAfter"/>, otherwise <see cref="LiveScreenPrintBridgePresence.NotSeen"/>. A device that
    /// is turned off in Wasla is not expected to print and is left out.
    /// </summary>
    public static LiveScreenPrintBridgePresence Presence(
        IEnumerable<(bool IsActive, DateTime? LastSeenAtUtc)> devices,
        DateTime nowUtc)
    {
        var active = devices.Where(device => device.IsActive).ToList();
        if (active.Count == 0)
            return LiveScreenPrintBridgePresence.NoDevice;

        return active.Any(device => device.LastSeenAtUtc is { } seen && nowUtc - seen <= PrintBridgeUnseenAfter)
            ? LiveScreenPrintBridgePresence.Seen
            : LiveScreenPrintBridgePresence.NotSeen;
    }

    /// <summary>
    /// The snapshot with the header's counts and each order's receipt problem. A practice order never gets one: it has no
    /// receipt of its own.
    /// </summary>
    public static LiveScreenSnapshotResult Apply(LiveScreenSnapshotResult snapshot, LiveScreenPrintReading reading)
    {
        if (reading.OrderProblems.Count == 0)
            return snapshot with { Printing = reading.Status };

        var orders = snapshot.Orders
            .Select(order => !order.IsDemo && reading.OrderProblems.TryGetValue(order.Id, out var problem)
                ? order with { ReceiptProblem = problem }
                : order)
            .ToList();
        return snapshot with { Orders = orders, Printing = reading.Status };
    }
}
