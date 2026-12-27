namespace Wasla.Integrations.Platform;

/// <summary>
/// Who takes an external order to the order customer, as a provider client reads it from the platform's payload
/// (WAS-318). Its members, names and numeric values mirror the Orders <c>OrderFulfillmentMode</c> exactly; Orders converts
/// at its boundary, and a parity test keeps them equal. A client leaves the mode null when the payload does not say.
/// </summary>
public enum ProviderFulfillmentMode
{
    /// <summary>The platform's courier collects the order at the restaurant and delivers it.</summary>
    PlatformCourier = 1,

    /// <summary>The restaurant delivers the order with its own courier.</summary>
    RestaurantCourier = 2,

    /// <summary>The order customer collects the order at the restaurant ("Gel Al").</summary>
    CustomerPickup = 3
}
