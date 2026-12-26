using Wasla.Contracts.Enums;

namespace Wasla.Contracts.Orders;

/// <param name="WaslaOrderNumber">The restaurant's own number (WAS-358); null for an order stored without one.</param>
public record OrderListItemDto(
    Guid Id,
    FoodPlatformDto Platform,
    string ExternalOrderId,
    string CustomerName,
    decimal TotalAmount,
    OrderStatusDto InternalStatus,
    string PlatformStatus,
    DateTime? CreatedAtPlatform,
    DateTime ReceivedAt,
    DateTime OrderedAt,
    int? WaslaOrderNumber);

