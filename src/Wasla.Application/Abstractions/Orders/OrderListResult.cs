using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Orders;

public sealed class OrderListResult
{
    public required IReadOnlyList<Row> Items { get; init; }
    public required int TotalCount { get; init; }
    public required int Page { get; init; }
    public required int PageSize { get; init; }

    public sealed record LineItem(
        string ProductName,
        int Quantity,
        string? Notes);

    /// <param name="ShortOrderCode">
    /// The platform's short order code (WAS-353); null when there is none apart from <paramref name="ExternalOrderCode"/>
    /// (<see cref="Wasla.Application.Orders.ShortOrderCodes"/>).
    /// </param>
    /// <param name="WaslaOrderNumber">The restaurant's own number (WAS-358); null for an order stored without one.</param>
    /// <param name="IsPreOrder">The customer ordered for a later time, <paramref name="RequestedTime"/>.</param>
    /// <param name="RequestedTime">The time the platform stated for the order; null when none.</param>
    /// <param name="TotalIsUnknown">The order changed and the platform did not say what it costs now (WAS-375); <paramref name="TotalAmount"/> is the earlier total.</param>
    public sealed record Row(
        Guid Id,
        FoodPlatform Platform,
        string ExternalOrderId,
        string ExternalOrderCode,
        string CustomerName,
        decimal TotalAmount,
        OrderStatus Status,
        string PlatformStatus,
        DateTime? CreatedAtPlatformUtc,
        DateTime OrderedAtUtc,
        DateTime ReceivedAtUtc,
        int ItemCount,
        string? FirstProductName,
        IReadOnlyList<LineItem> LineItems,
        bool AutoApproveUnconfirmed = false,
        OrderFulfillmentMode? FulfillmentMode = null,
        string? ShortOrderCode = null,
        int? WaslaOrderNumber = null,
        bool IsPreOrder = false,
        OrderRequestedTime? RequestedTime = null,
        bool TotalIsUnknown = false);
}
