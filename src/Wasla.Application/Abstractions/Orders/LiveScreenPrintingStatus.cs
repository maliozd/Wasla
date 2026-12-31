using System.Text.Json.Serialization;

namespace Wasla.Application.Abstractions.Orders;

// The Live Screen's receipt printing warning (WAS-340): what the snapshot and its orders carry, kept in its own file.

public sealed partial record LiveScreenSnapshotResult
{
    /// <summary>
    /// Whether the restaurant's receipts are printing (WAS-340), from the tenant's receipt print jobs and its Print Bridge
    /// devices (see <c>LiveScreenPrintRules</c>), for every Live Screen user. Counts and a device state only: no error
    /// text, printer, device or installation detail. Null, and serialized as null, only when the receipt jobs could not
    /// be read; the page then keeps what it showed.
    /// </summary>
    public LiveScreenPrintingStatus? Printing { get; init; }
}

public sealed partial record LiveScreenOrderDto
{
    /// <summary>
    /// The order's receipt problem (WAS-340): Waiting, Stuck or Failed, or null when its receipt has none, when it has no
    /// receipt, and when the receipt jobs could not be read. The card shows a marker only then.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public LiveScreenReceiptProblem? ReceiptProblem { get; init; }
}

/// <summary>
/// The Live Screen's receipt printing warning (WAS-340). <paramref name="WaitingReceipts"/>: receipts Print Bridge has
/// not taken for longer than <c>LiveScreenPrintRules.WaitingAfter</c>, without those that will not be printed any more
/// because their order ended while they waited (WAS-341). <paramref name="StuckReceipts"/>: receipts taken
/// for printing longer than <c>LiveScreenPrintRules.StuckAfter</c> ago and still not reported. <paramref name="FailedReceipts"/>:
/// receipts that failed within <c>LiveScreenPrintRules.FailedShownFor</c> and are still their order's latest receipt,
/// for orders that were not cancelled. <paramref name="PrintBridge"/>: whether an active Print Bridge device was seen
/// recently.
/// </summary>
public sealed record LiveScreenPrintingStatus(
    int WaitingReceipts,
    int StuckReceipts,
    int FailedReceipts,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] LiveScreenPrintBridgePresence PrintBridge)
{
    /// <summary>
    /// The restaurant's own number of the order whose receipt waits, when exactly one waits, so the warning names it.
    /// Null for none or several, and for an order stored without an own number.
    /// </summary>
    public int? WaitingOrderNumber { get; init; }

    /// <summary>Whether the Live Screen shows the warning.</summary>
    [JsonIgnore]
    public bool HasProblem =>
        WaitingReceipts > 0 || StuckReceipts > 0 || FailedReceipts > 0 || PrintBridge == LiveScreenPrintBridgePresence.NotSeen;
}

/// <summary>Whether the restaurant's Print Bridge is reachable, from its devices' last requests to Wasla.</summary>
public enum LiveScreenPrintBridgePresence
{
    /// <summary>The restaurant has no active Print Bridge device. Not a warning by itself: waiting receipts still are.</summary>
    NoDevice = 0,

    /// <summary>An active device made a request within <c>LiveScreenPrintRules.PrintBridgeUnseenAfter</c>.</summary>
    Seen = 1,

    /// <summary>The restaurant has an active device, and none made a request within the threshold (or ever).</summary>
    NotSeen = 2,

    /// <summary>The devices could not be read. Not a warning: the page cannot tell.</summary>
    Unknown = 3
}

/// <summary>
/// A receipt problem of one order on the Live Screen (WAS-340), set only on an order whose receipt has one. The same
/// conditions as the counts of <see cref="LiveScreenPrintingStatus"/>.
/// </summary>
public enum LiveScreenReceiptProblem
{
    /// <summary>Its receipt has waited for Print Bridge longer than the threshold.</summary>
    Waiting = 1,

    /// <summary>Its receipt was taken for printing and has not been reported printed or failed within the threshold.</summary>
    Stuck = 2,

    /// <summary>Its latest receipt failed to print.</summary>
    Failed = 3
}
