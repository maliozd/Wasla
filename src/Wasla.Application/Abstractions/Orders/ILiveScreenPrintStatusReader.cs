namespace Wasla.Application.Abstractions.Orders;

/// <summary>
/// Reads what the Live Screen's receipt printing warning shows (WAS-340) for one tenant, under the thresholds of
/// <c>LiveScreenPrintRules</c>: the receipt problems in the tenant's own database, in two aggregate statements whatever
/// the number of orders, and whether one of its Print Bridge devices was seen recently. Read-only.
/// </summary>
public interface ILiveScreenPrintStatusReader
{
    /// <summary>
    /// The counts for the header, and the problem of each of <paramref name="orderIds"/> (the orders on the screen) that
    /// has one. Throws when the receipt jobs cannot be read; a device read that fails gives
    /// <see cref="LiveScreenPrintBridgePresence.Unknown"/> instead.
    /// </summary>
    Task<LiveScreenPrintReading> ReadAsync(
        Guid tenantId,
        IReadOnlyCollection<Guid> orderIds,
        DateTime nowUtc,
        CancellationToken ct);
}

/// <summary>The header's counts and the receipt problem of each order on the screen that has one.</summary>
public sealed record LiveScreenPrintReading(
    LiveScreenPrintingStatus Status,
    IReadOnlyDictionary<Guid, LiveScreenReceiptProblem> OrderProblems);
