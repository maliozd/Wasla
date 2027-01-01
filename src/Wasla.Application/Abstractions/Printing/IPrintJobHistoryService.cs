using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Printing;

public sealed record PrintJobHistoryItemDto(
    Guid Id,
    Guid OrderId,
    string? ExternalOrderId,
    string? ExternalOrderCode,
    FoodPlatform Platform,
    PrintJobStatus Status,
    DateTime CreatedAtUtc,
    DateTime? LastAttemptAtUtc,
    DateTime? PrintedAtUtc,
    int AttemptCount,
    string? ErrorMessage,
    string? LockedBy,
    string? OrderCustomerName,
    decimal? TotalAmount)
{
    /// <summary>
    /// The order's short platform code (WAS-353); null when there is none apart from <see cref="ExternalOrderCode"/>.
    /// </summary>
    public string? ShortOrderCode { get; init; }

    /// <summary>The order's own number (WAS-358); null for an order stored without one.</summary>
    public int? WaslaOrderNumber { get; init; }

    /// <inheritdoc cref="OrderReceiptJobDto.OrderEndedAs"/>
    public OrderStatus? OrderEndedAs { get; init; }

    public string StatusLabelKey => PrintJobStatusLabelKeys.Get(Status, OrderEndedAs);

    public bool CanReprint =>
        Status is PrintJobStatus.Printed or PrintJobStatus.Failed;
}

/// <summary>
/// One receipt job of an order, for the order's history on its details page (WAS-348). <see cref="UpdatedAtUtc"/> is
/// when the job last changed: for a finished job that was not printed, when it failed or was cancelled.
/// </summary>
public sealed record OrderReceiptJobDto(
    Guid Id,
    PrintJobStatus Status,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    DateTime? PrintedAtUtc)
{
    /// <summary>
    /// How the order had ended when this receipt was cancelled because of it (WAS-341). Null for every other receipt, also
    /// for a cancelled one whose order went on: a newer receipt took its place (WAS-375).
    /// </summary>
    public OrderStatus? OrderEndedAs { get; init; }
}

public sealed record ReprintReceiptResult(
    bool Success,
    string MessageKey,
    Guid? NewPrintJobId);

public static class PrintJobHistoryLimits
{
    public const int Default = 50;
    public const int Max = 50;

    /// <summary>The newest receipt jobs of one order that its details page shows.</summary>
    public const int PerOrder = 20;
}

public interface IPrintJobHistoryService
{
    Task<IReadOnlyList<PrintJobHistoryItemDto>> GetRecentReceiptJobsAsync(
        Guid tenantId,
        int limit,
        CancellationToken ct);

    /// <summary>
    /// The newest receipt jobs of one order of the tenant, newest first, at most <paramref name="limit"/>
    /// (clamped to 1–<see cref="PrintJobHistoryLimits.Max"/>). Empty when the order has none or is not the tenant's.
    /// Read-only.
    /// </summary>
    Task<IReadOnlyList<OrderReceiptJobDto>> GetOrderReceiptJobsAsync(
        Guid tenantId,
        Guid orderId,
        int limit,
        CancellationToken ct);

    /// <summary>
    /// Queues a receipt using current order data and tenant template settings.
    /// Preserves the source job's copy count, clamped to the supported range of 1–3.
    /// </summary>
    Task<ReprintReceiptResult> CreateReprintAsync(
        Guid tenantId,
        Guid printJobId,
        string? tenantDisplayName,
        CancellationToken ct);
}

public static class PrintJobStatusLabelKeys
{
    /// <param name="orderEndedAs">Why a cancelled receipt was not printed (<see cref="OrderReceiptJobDto.OrderEndedAs"/>).</param>
    public static string Get(PrintJobStatus status, OrderStatus? orderEndedAs) =>
        status switch
        {
            PrintJobStatus.Pending => "PrintBridge.PrintJobStatusPending",
            PrintJobStatus.Printing => "PrintBridge.PrintJobStatusPrinting",
            PrintJobStatus.Printed => "PrintBridge.PrintJobStatusPrinted",
            PrintJobStatus.Failed => "PrintBridge.PrintJobStatusFailed",
            PrintJobStatus.Cancelled => orderEndedAs switch
            {
                OrderStatus.Cancelled => "PrintBridge.PrintJobStatusCancelled",
                OrderStatus.Delivered => "PrintBridge.PrintJobStatusNotPrintedDelivered",
                _ => "PrintBridge.PrintJobStatusNotPrinted"
            },
            _ => "PrintBridge.PrintJobStatusPending"
        };
}
