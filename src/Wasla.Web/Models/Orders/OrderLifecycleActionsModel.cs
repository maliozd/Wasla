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

    /// <summary>
    /// Whether this screen offers the steps after Ready of an order a courier carries (WAS-319). The Orders list, its
    /// side window, the order page and the Live Screen do; the Live Screen's legacy card partial does not.
    /// </summary>
    public bool OffersCourierSteps { get; init; }

    /// <summary>The restaurant's own courier takes this order: a ready order shows "on its way".</summary>
    public bool CanReportOnTheWay => OffersCourierSteps && OrderDeliveryPolicy.RestaurantReportsCourierSteps(Platform, FulfillmentMode);

    /// <summary>The restaurant completes this order once it is on the way: an order on the way shows "Delivered".</summary>
    public bool CanCompleteDelivery => OffersCourierSteps && OrderDeliveryPolicy.RestaurantCompletesFrom(Platform, FulfillmentMode) == OrderStatus.OnTheWay;

    /// <summary>
    /// The package came back and nobody closed the order (WAS-384). It can still be delivered, for example when the customer
    /// fetches it, but "Delivered" is then not the next step and does not look like it.
    /// </summary>
    public bool PackageCameBack { get; init; }

    /// <summary>
    /// Which text the confirmation of "Delivered" uses (orders-actions.js): the platform is told, or the order ends in Wasla
    /// alone because the platform takes no delivered report.
    /// </summary>
    public string DeliveryVariant => OrderDeliveryPolicy.DeliveryIsKnownOnlyToWasla(Platform, FulfillmentMode) ? "delivery-in-wasla" : "delivery";

    /// <summary>Order code and formatted total, shown in the confirmation dialog.</summary>
    public string OrderCode { get; init; } = string.Empty;
    /// <summary>The platform's codes below the restaurant's own number (WAS-358); null when the code is the platform's own.</summary>
    public string? OrderPlatformCodes { get; init; }
    public string OrderTotal { get; init; } = string.Empty;
    public string ButtonSizeClass { get; init; } = "btn-sm";
}
