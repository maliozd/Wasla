namespace Wasla.Domain.Enums;

/// <summary>
/// Who takes an order to the order customer (WAS-318), stored on <c>Order.FulfillmentMode</c>. Null there means unknown:
/// every order stored before the column existed, and every order whose provider payload does not say. An unknown mode
/// keeps the behavior every order had before: the platform reports the courier steps. Numbers are stored and never
/// reused.
/// </summary>
public enum OrderFulfillmentMode
{
    /// <summary>The platform's courier collects the order at the restaurant and delivers it.</summary>
    PlatformCourier = 1,

    /// <summary>The restaurant delivers the order with its own courier.</summary>
    RestaurantCourier = 2,

    /// <summary>The order customer collects the order at the restaurant ("Gel Al"). No courier is involved.</summary>
    CustomerPickup = 3
}
