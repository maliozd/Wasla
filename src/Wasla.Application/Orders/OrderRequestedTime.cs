using System.Text.Json.Serialization;
using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>What happens at an order's requested time.</summary>
public enum OrderRequestedTimeKind
{
    /// <summary>The customer expects the delivery.</summary>
    Delivery = 1,

    /// <summary>The platform's courier collects the order at the restaurant.</summary>
    CourierPickup = 2,

    /// <summary>The customer collects the order at the restaurant.</summary>
    CustomerPickup = 3
}

/// <summary>
/// The one time the restaurant works towards for an order, from the times the platform stated: when the customer or the
/// platform's courier collects it, or when the customer expects the delivery. A pre-order and a normal order have it alike.
/// </summary>
/// <param name="AtUtc">The time, in UTC.</param>
public sealed record OrderRequestedTime(
    DateTime AtUtc,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] OrderRequestedTimeKind Kind)
{
    /// <summary>
    /// The time for how the order leaves the restaurant: a customer pickup's own time, otherwise the courier's pickup
    /// before the expected delivery, because the order has to be ready by then. Null when the platform stated none.
    /// </summary>
    public static OrderRequestedTime? For(
        OrderFulfillmentMode? fulfillmentMode, DateTime? expectedDeliveryAt, DateTime? courierPickupAt, DateTime? pickupAt)
    {
        if (fulfillmentMode == OrderFulfillmentMode.CustomerPickup)
            return At(pickupAt, OrderRequestedTimeKind.CustomerPickup);

        return (fulfillmentMode == OrderFulfillmentMode.RestaurantCourier ? null : At(courierPickupAt, OrderRequestedTimeKind.CourierPickup))
            ?? At(expectedDeliveryAt, OrderRequestedTimeKind.Delivery);
    }

    private static OrderRequestedTime? At(DateTime? time, OrderRequestedTimeKind kind) =>
        time is { } at ? new OrderRequestedTime(DateTime.SpecifyKind(at, DateTimeKind.Utc), kind) : null;
}
