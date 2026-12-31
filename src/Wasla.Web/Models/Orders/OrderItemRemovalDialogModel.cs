using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.Web.Models.Orders;

/// <summary>The dialog that takes a sold-out product out of an order (<c>_OrderItemRemovalDialog.cshtml</c>, WAS-375).</summary>
public sealed record OrderItemRemovalDialogModel(OrderDetailResult Order)
{
    public OrderCodeDisplay Codes => OrderCodeDisplay.For(Order.WaslaOrderNumber, Order.ExternalOrderCode, Order.ShortOrderCode);

    /// <summary>
    /// A new order can be rejected in Wasla; one that was accepted has to be cancelled on the platform's panel. The dialog
    /// offers it when every product is chosen, so not while nothing can be chosen.
    /// </summary>
    public bool CanReject => Order.Status == OrderStatus.New && CanChoose;

    /// <summary>Yemeksepeti: nothing can be taken out before the order is accepted.</summary>
    public bool NeedsAcceptance => Order.RemovalNeedsAcceptance;

    /// <summary>At least one product can be taken out now.</summary>
    public bool CanChoose => !NeedsAcceptance && Order.Items.Any(i => i.Removable.Any);

    /// <summary>
    /// Why a product cannot be taken out, as a resource key that says what the customer wants instead; null when it can.
    /// </summary>
    public static string? BlockKey(OrderDetailResult.ItemResult item) =>
        item.Removable.Any ? null : "Orders.ItemRemoval.Blocked." + (item.UnavailabilityHandling?.ToString() ?? "Unknown");

    /// <summary>The one reason of every product, said once above them; null when some can be taken out or the reasons differ.</summary>
    public string? SharedBlock =>
        Order.Items.Count > 1 && Order.Items.Select(BlockKey).Distinct().ToList() is [{ } only] ? only : null;

    /// <summary>
    /// Whether the new total can be told before the platform names it: only while the lines and the fees add up to the
    /// total. With a discount, or extras the platform charges apart, they do not.
    /// </summary>
    public bool TotalAddsUp =>
        Order.Items.Sum(i => i.TotalPrice) + (Order.DeliveryFeeOutsideTotal ? 0m : Order.DeliveryFee) + Order.ServiceFee == Order.TotalAmount;

    /// <summary>
    /// Whether what a product costs is said beside it when it goes. A Yemeksepeti line does not contain its paid extras and
    /// its VAT, so there it would be too low.
    /// </summary>
    public bool ShowsAmounts => Order.Platform != FoodPlatform.Yemeksepeti || TotalAddsUp;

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
