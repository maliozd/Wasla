using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>
/// Who reports an order's steps after it is ready, decided per order from its platform and its fulfillment mode
/// (WAS-318).
/// <list type="bullet">
/// <item>Platform courier, restaurant courier and unknown mode, on every current platform: the platform reports the
/// courier's pickup (OnTheWay, e.g. Yemeksepeti DISPATCHED) and the delivery through provider synchronization and
/// webhooks. The restaurant's last action is ReadyForPickup, and its OnTheWay and Delivered commands are refused. The
/// restaurant courier's own steps are WAS-319.</item>
/// <item>Customer pickup ("Gel Al"): no courier is involved, and the order is complete when the customer collects it.
/// The restaurant completes it, ReadyForPickup → Delivered without OnTheWay, on a platform whose completion call Wasla
/// sends (<see cref="RestaurantCompletesPickup"/>). Elsewhere it is reported by the platform, as before.</item>
/// </list>
/// The ReadyForPickup → OnTheWay → Delivered transitions stay valid for provider updates; only the restaurant's user
/// commands are decided here.
/// </summary>
public static class OrderDeliveryPolicy
{
    public const string UserPickupNotAllowedKey = "Orders.PickupReportedByPlatform";
    public const string UserDeliveryNotAllowedKey = "Orders.DeliveryReportedByPlatform";

    /// <summary>
    /// Platforms for which Wasla sends the restaurant's completion of a customer-pickup order. A platform joins with its
    /// completion call: Yemeksepeti <c>order_picked_up</c> (WAS-320), Trendyol GO <c>manual-delivered</c> straight from
    /// <c>Invoiced</c> (WAS-315; accepted on the provider's stage API on 2026-12-19, not yet through Wasla).
    /// </summary>
    private static readonly FoodPlatform[] PickupCompletionPlatforms = [FoodPlatform.Yemeksepeti, FoodPlatform.TrendyolYemek];

    /// <summary>Whether the platform's courier reports the courier steps for an order whose mode is not a pickup.</summary>
    public static bool IsReportedByPlatform(FoodPlatform platform) => platform is
        FoodPlatform.Yemeksepeti
        or FoodPlatform.TrendyolYemek;

    /// <summary>Whether Wasla sends the restaurant's completion of a customer-pickup order on <paramref name="platform"/>.</summary>
    public static bool RestaurantCompletesPickup(FoodPlatform platform) => PickupCompletionPlatforms.Contains(platform);

    /// <summary>
    /// The restaurant's "handed to the courier" command (ReadyForPickup → OnTheWay) for this order: null when it is
    /// allowed, otherwise the message key it is refused with. Refused on every current platform: the platform's courier
    /// reports it, a pickup has no courier, and the restaurant courier's steps are WAS-319.
    /// </summary>
    public static string? RefuseCourierPickup(FoodPlatform platform, OrderFulfillmentMode? mode) =>
        IsReportedByPlatform(platform) ? UserPickupNotAllowedKey : null;

    /// <summary>
    /// The status from which the restaurant may complete this order (→ Delivered), or null when the restaurant does not
    /// complete it: <see cref="OrderStatus.ReadyForPickup"/> for a customer pickup on a platform whose completion Wasla
    /// sends, <see cref="OrderStatus.OnTheWay"/> on a platform whose courier does not report delivery (none today).
    /// </summary>
    public static OrderStatus? RestaurantCompletesFrom(FoodPlatform platform, OrderFulfillmentMode? mode)
    {
        if (mode == OrderFulfillmentMode.CustomerPickup && RestaurantCompletesPickup(platform))
            return OrderStatus.ReadyForPickup;

        return IsReportedByPlatform(platform) ? null : OrderStatus.OnTheWay;
    }
}
