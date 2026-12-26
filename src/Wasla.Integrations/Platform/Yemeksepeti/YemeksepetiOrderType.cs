using System.Text.Json;

namespace Wasla.Integrations.Platform.Yemeksepeti;

/// <summary>
/// The order type of a Delivery Hero POS middleware order (plugin API, "Order Types" and <c>pluginOrder.yaml</c>), read
/// from the dispatch body Wasla stores. The plugin API names three types:
/// <list type="bullet">
/// <item><c>expeditionType</c> <c>pickup</c>: a Pickup Order, collected by the customer at the vendor.</item>
/// <item><c>expeditionType</c> <c>delivery</c> with a <c>delivery.riderPickupTime</c>: an Own Delivery Order, collected
/// by a Delivery Hero rider.</item>
/// <item><c>expeditionType</c> <c>delivery</c> with <c>delivery.riderPickupTime</c> null: a Vendor Delivery Order,
/// delivered by the vendor.</item>
/// </list>
/// Anything else, a delivery order without a <c>riderPickupTime</c> property included, is not a documented shape and
/// reads as unknown (null) rather than as a guess.
/// </summary>
public static class YemeksepetiOrderType
{
    /// <summary>Who takes <paramref name="order"/> to the customer, or null when the body does not say.</summary>
    public static ProviderFulfillmentMode? FulfillmentMode(JsonElement order)
    {
        if (order.ValueKind != JsonValueKind.Object
            || !order.TryGetProperty("expeditionType", out var expedition)
            || expedition.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var type = expedition.GetString();
        if (string.Equals(type, "pickup", StringComparison.OrdinalIgnoreCase))
            return ProviderFulfillmentMode.CustomerPickup;
        if (!string.Equals(type, "delivery", StringComparison.OrdinalIgnoreCase))
            return null;

        if (!order.TryGetProperty("delivery", out var delivery)
            || delivery.ValueKind != JsonValueKind.Object
            || !delivery.TryGetProperty("riderPickupTime", out var riderPickupTime))
        {
            return null;
        }

        try
        {
            return riderPickupTime.ValueKind switch
            {
                JsonValueKind.Null => ProviderFulfillmentMode.RestaurantCourier,
                JsonValueKind.String when string.IsNullOrWhiteSpace(riderPickupTime.GetString()) => ProviderFulfillmentMode.RestaurantCourier,
                JsonValueKind.String => ProviderFulfillmentMode.PlatformCourier,
                _ => null
            };
        }
        catch (InvalidOperationException)
        {
            // A text that is not valid Unicode (an unpaired surrogate escape) says nothing and never refuses the order.
            return null;
        }
    }
}
