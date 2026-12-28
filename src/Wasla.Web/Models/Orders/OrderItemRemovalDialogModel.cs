using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.Web.Models.Orders;

/// <summary>The dialog that takes a sold-out product out of an order (<c>_OrderItemRemovalDialog.cshtml</c>, WAS-375).</summary>
public sealed record OrderItemRemovalDialogModel(OrderDetailResult Order)
{
    public OrderCodeDisplay Codes => OrderCodeDisplay.For(Order.WaslaOrderNumber, Order.ExternalOrderCode, Order.ShortOrderCode);

    /// <summary>A new order can be rejected in Wasla; one that was accepted has to be cancelled on the platform's panel.</summary>
    public bool CanReject => Order.Status == OrderStatus.New;

    /// <summary>
    /// Whether the new total can be told before the platform names it: only while the lines and the fees add up to the
    /// total. With a discount, or extras the platform charges apart, they do not.
    /// </summary>
    public bool TotalAddsUp =>
        Order.Items.Sum(i => i.TotalPrice) + (Order.DeliveryFeeOutsideTotal ? 0m : Order.DeliveryFee) + Order.ServiceFee == Order.TotalAmount;

    /// <summary>What the customer wants when a product is missing, when it is the same for every line (Yemeksepeti sends it).</summary>
    public OrderItemUnavailabilityHandling? SharedWish =>
        Order.Items.Count > 0 && Order.Items.All(i => i.UnavailabilityHandling == Order.Items[0].UnavailabilityHandling)
            ? Order.Items[0].UnavailabilityHandling
            : null;

    /// <summary>The resource key of the platform's short name, as it stands in a sentence.</summary>
    public string PlatformNameKey => ShortNameKey(Order.Platform);

    public static string ShortNameKey(FoodPlatform platform) =>
        platform == FoodPlatform.TrendyolYemek ? "Orders.PlatformTrendyolGoShort" : "Orders.Platform" + platform;
}
