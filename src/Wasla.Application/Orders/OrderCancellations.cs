using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>
/// The rules of cancelling an order the restaurant has already accepted (WAS-302). The reasons are those of a rejection
/// (<see cref="OrderRejectReasons"/>), and so is the provider's call, where the order has a provider.
/// </summary>
public static class OrderCancellations
{
    public const string SuccessKey = "Orders.CancelSuccess";
    public const string FailedKey = "Orders.CancelFailed";
    public const string UnconfirmedKey = "Orders.CancelUnconfirmed";
    public const string ReasonRequiredKey = "Orders.CancelReasonRequired";

    /// <summary>
    /// The statuses an order can be cancelled from. A new order is rejected instead, and one that has left the restaurant
    /// can no longer be cancelled in Wasla.
    /// </summary>
    public static bool IsAllowedIn(OrderStatus status) => status is OrderStatus.Preparing or OrderStatus.ReadyForPickup;

    /// <summary>
    /// Trendyol GO and the restaurant's own channel, where nobody else has to agree (WAS-417). Trendyol GO's stage API took the cancellation of an accepted and of a ready package (2026-12-27); its
    /// documentation does not say so, and no real order was cancelled this way. Yemeksepeti takes only delivery reasons after
    /// the accept, none that a kitchen has.
    /// </summary>
    public static bool IsSupported(FoodPlatform platform) => platform is FoodPlatform.TrendyolYemek or FoodPlatform.OwnChannel;

    /// <summary>
    /// Null when the order can be cancelled now; otherwise the message key of the refusal. The screens show the action only
    /// while it is null.
    /// </summary>
    /// <param name="removal">While a removal has no known end, or its package is closed and the next one has not come, nobody
    /// knows which package the order has (WAS-375).</param>
    /// <param name="providerCallTarget">A recorded departure or handover without an answer: the order may be out already (WAS-320).</param>
    public static string? Refusal(
        FoodPlatform platform, OrderStatus status, OrderItemRemovalState? removal, DateTime? packageClosedAtUtc, OrderStatus? providerCallTarget)
    {
        if (!IsSupported(platform))
            return "Orders.ActionFailed";
        if (!IsAllowedIn(status))
            return "Orders.InvalidStatusForAction";
        if (OrderItemRemovals.IsOpen(removal) || packageClosedAtUtc is not null)
            return OrderItemRemovals.UnconfirmedKey;
        return providerCallTarget is OrderStatus.OnTheWay or OrderStatus.Delivered ? "Orders.ProviderStepUnconfirmed" : null;
    }
}
