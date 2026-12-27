using Wasla.Contracts.Enums;

namespace Wasla.Contracts.Orders;

/// <param name="DeliveryFee">As the platform stated it, 0 when none. Whether <c>TotalAmount</c> contains it differs by platform.</param>
/// <param name="PaymentMethod"><c>Unknown</c>, <c>Cash</c>, <c>CreditCard</c>, <c>OnlinePayment</c> or <c>MealCard</c> (at the door, WAS-354).</param>
/// <param name="WaslaOrderNumber">The restaurant's own number (WAS-358); null for an order stored without one.</param>
/// <param name="MealCardBrand">
/// Whose meal card pays the order (WAS-354), for example <c>Multinet</c>: with <c>MealCard</c>, or with <c>OnlinePayment</c>
/// when the platform named it. Otherwise null.
/// </param>
/// <param name="MealCardForm"><c>Card</c>, <c>Code</c> or <c>Mobile</c>, with <c>MealCard</c> only, and null when the platform did not say.</param>
public record OrderDetailDto(
    Guid Id,
    FoodPlatformDto Platform,
    string ExternalOrderId,
    string CustomerName,
    decimal TotalAmount,
    decimal DeliveryFee,
    decimal ServiceFee,
    string PaymentMethod,
    string PaymentStatus,
    OrderStatusDto InternalStatus,
    string PlatformStatus,
    DateTime? CreatedAtPlatform,
    DateTime ReceivedAt,
    DateTime? AcceptedAt,
    DateTime? DeliveredAt,
    DateTime? CancelledAt,
    IReadOnlyList<OrderItemDto> Items,
    DateTime OrderedAt,
    DateTime? PlatformModifiedAt,
    int? WaslaOrderNumber,
    string? MealCardBrand,
    string? MealCardForm);

public record OrderItemDto(
    Guid Id,
    string ProductName,
    int Quantity,
    decimal UnitPrice,
    decimal TotalPrice,
    string? Notes,
    IReadOnlyList<OrderItemOptionDto> Options);

public record OrderItemOptionDto(
    Guid Id,
    string Name,
    decimal Price);

