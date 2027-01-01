using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>
/// Who reports an order's steps after it is ready, decided per order from its platform and its fulfillment mode
/// (WAS-318).
/// <list type="bullet">
/// <item>Restaurant courier (WAS-319): only the restaurant knows when its courier leaves and delivers, so it reports both
/// steps, ReadyForPickup → OnTheWay → Delivered, on a platform in <see cref="RestaurantReportsCourierSteps"/>.</item>
/// <item>Platform courier and unknown mode: the platform reports the courier's pickup (OnTheWay, e.g. Yemeksepeti
/// DISPATCHED) through provider synchronization and webhooks, and the restaurant's OnTheWay command is refused. The
/// platform reports the delivery too, except where it never does (<see cref="DeliveryIsKnownOnlyToWasla"/>).</item>
/// <item>A Yemeksepeti delivery, whoever carries it (WAS-319): Yemeksepeti has no delivered report in either direction,
/// so the order ends in Wasla alone, by the restaurant's Delivered command or <see cref="ClosesOnItsOwnAfter"/> after it
/// left. A cancellation Yemeksepeti sends later wins over that end.</item>
/// <item>Customer pickup ("Gel Al"): no courier is involved, and the order is complete when the customer collects it.
/// The restaurant completes it, ReadyForPickup → Delivered without OnTheWay, on a platform whose completion call Wasla
/// sends (<see cref="RestaurantCompletesPickup"/>). Elsewhere it is reported by the platform, as before.</item>
/// <item>The restaurant's own channel (WAS-411): no provider reports anything, so the restaurant completes a customer
/// pickup and, for its own courier (WAS-420), has both courier steps. It has no other way of delivery.</item>
/// </list>
/// The ReadyForPickup → OnTheWay → Delivered transitions stay valid for provider updates; the restaurant's user commands
/// and the end of an order whose delivery no platform reports are decided here.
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

    /// <summary>
    /// Platforms to which Wasla reports that the restaurant's own courier left (WAS-319): Yemeksepeti
    /// <c>order_picked_up</c>, Trendyol GO <c>manual-shipped</c> (and <c>manual-delivered</c> for the delivery). On the
    /// own channel nobody is told: both steps are Wasla's own.
    /// </summary>
    private static readonly FoodPlatform[] RestaurantCourierPlatforms = [FoodPlatform.Yemeksepeti, FoodPlatform.TrendyolYemek, FoodPlatform.OwnChannel];

    /// <summary>
    /// How long after it left an order whose delivery is known only to Wasla is closed as delivered when nobody reported
    /// it (owner's decision of 2026-12-26). Yemeksepeti ends the order on its side the same way, after a time it does not
    /// state. The help texts <c>Help.Delivered.Own</c> and <c>Help.Delivered.ReadOnly</c> name this hour.
    /// </summary>
    public static readonly TimeSpan ClosesOnItsOwnAfter = TimeSpan.FromHours(1);

    /// <summary>Whether the platform's courier reports the courier steps for an order whose mode is not a pickup.</summary>
    public static bool IsReportedByPlatform(FoodPlatform platform) => platform is
        FoodPlatform.Yemeksepeti
        or FoodPlatform.TrendyolYemek;

    /// <summary>
    /// Whether the restaurant completes a customer-pickup order of <paramref name="platform"/>: Wasla sends the completion
    /// to the platform, or there is no provider to send it to.
    /// </summary>
    public static bool RestaurantCompletesPickup(FoodPlatform platform) =>
        !FoodPlatforms.HasProvider(platform) || PickupCompletionPlatforms.Contains(platform);

    /// <summary>
    /// Whether the restaurant's own courier takes this order and Wasla reports that the courier left: the restaurant then
    /// has the OnTheWay step. An unknown mode never counts as a restaurant courier.
    /// </summary>
    public static bool RestaurantReportsCourierSteps(FoodPlatform platform, OrderFulfillmentMode? mode) =>
        mode == OrderFulfillmentMode.RestaurantCourier && RestaurantCourierPlatforms.Contains(platform);

    /// <summary>
    /// Whether no platform ever reports this order's delivery, so <see cref="OrderStatus.Delivered"/> is Wasla's own
    /// record of it: every Yemeksepeti order that is not a customer pickup (Yemeksepeti's answer of 2026-12-26). Such an
    /// order is completed without a provider call, closes on its own, and a later cancellation from the platform wins.
    /// </summary>
    public static bool DeliveryIsKnownOnlyToWasla(FoodPlatform platform, OrderFulfillmentMode? mode) =>
        platform == FoodPlatform.Yemeksepeti && mode != OrderFulfillmentMode.CustomerPickup;

    /// <summary>
    /// The restaurant's "on the way" command (ReadyForPickup → OnTheWay) for this order: null when it is allowed (the
    /// restaurant's own courier, <see cref="RestaurantReportsCourierSteps"/>), otherwise the message key it is refused
    /// with: the platform's courier reports it, and a pickup has no courier.
    /// </summary>
    public static string? RefuseCourierPickup(FoodPlatform platform, OrderFulfillmentMode? mode) =>
        RestaurantHasNoCourierStep(platform) && !RestaurantReportsCourierSteps(platform, mode) ? UserPickupNotAllowedKey : null;

    /// <summary>
    /// The status from which the restaurant may complete this order (→ Delivered), or null when the restaurant does not
    /// complete it: <see cref="OrderStatus.ReadyForPickup"/> for a customer pickup on a platform whose completion Wasla
    /// sends, <see cref="OrderStatus.OnTheWay"/> for the restaurant's own courier and for an order whose delivery the
    /// platform never reports.
    /// </summary>
    public static OrderStatus? RestaurantCompletesFrom(FoodPlatform platform, OrderFulfillmentMode? mode)
    {
        if (mode == OrderFulfillmentMode.CustomerPickup && RestaurantCompletesPickup(platform))
            return OrderStatus.ReadyForPickup;

        if (RestaurantReportsCourierSteps(platform, mode) || DeliveryIsKnownOnlyToWasla(platform, mode))
            return OrderStatus.OnTheWay;

        return RestaurantHasNoCourierStep(platform) ? null : OrderStatus.OnTheWay;
    }

    /// <summary>
    /// Whether the restaurant has no courier step beyond those the rules above give it: the platform reports them, or it is
    /// the own channel, where only the restaurant's own courier delivers.
    /// </summary>
    private static bool RestaurantHasNoCourierStep(FoodPlatform platform) =>
        IsReportedByPlatform(platform) || !FoodPlatforms.HasProvider(platform);
}
