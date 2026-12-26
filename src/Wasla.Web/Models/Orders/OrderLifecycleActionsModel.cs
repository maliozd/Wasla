using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.Web.Models.Orders;

public sealed class OrderLifecycleActionsModel
{
    public Guid OrderId { get; init; }
    public OrderStatus Status { get; init; }
    /// <summary>The stored order's platform: Reject opens the reason dialog when the platform has reasons.</summary>
    public FoodPlatform Platform { get; init; }
    public bool CanManageOrders { get; init; }
    /// <summary>
    /// The automatic accept's result is unknown (WAS-178): a New order shows the notice to check the provider's panel
    /// instead of Approve and Reject, which the server refuses for it.
    /// </summary>
    public bool AutoApproveUnconfirmed { get; init; }
    /// <summary>Who takes the order to the customer (WAS-318): decides, with the platform, whether the restaurant completes it.</summary>
    public OrderFulfillmentMode? FulfillmentMode { get; init; }

    /// <summary>
    /// A customer pickup the restaurant completes from ReadyForPickup on this platform (WAS-320,
    /// <see cref="OrderDeliveryPolicy.RestaurantCompletesFrom"/>): a ready order shows "Picked up by customer".
    /// </summary>
    public bool CanCompletePickup => OrderDeliveryPolicy.RestaurantCompletesFrom(Platform, FulfillmentMode) == OrderStatus.ReadyForPickup;
    /// <summary>Order code and formatted total, shown in the confirmation dialog.</summary>
    public string OrderCode { get; init; } = string.Empty;
    /// <summary>The platform's codes below the restaurant's own number (WAS-358); null when the code is the platform's own.</summary>
    public string? OrderPlatformCodes { get; init; }
    public string OrderTotal { get; init; } = string.Empty;
    public string ButtonSizeClass { get; init; } = "btn-sm";
}
