using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.Web.Models.Orders;

/// <summary>The dialog that takes a sold-out product out of an order (<c>_OrderItemRemovalDialog.cshtml</c>, WAS-375).</summary>
public sealed record OrderItemRemovalDialogModel(OrderDetailResult Order)
{
    public OrderCodeDisplay Codes => OrderCodeDisplay.For(Order.WaslaOrderNumber, Order.ExternalOrderCode, Order.ShortOrderCode);

    /// <summary>
    /// Only a new order can be rejected; one that was accepted is cancelled with its own action (WAS-302). The dialog offers
    /// the rejection when every product is chosen, and at once when nothing can ever be taken out.
    /// </summary>
    public bool CanReject => Order.Status == OrderStatus.New && (CanChoose || HasToBeRejectedInstead);

    /// <summary>
    /// Wasla cannot cancel an accepted Yemeksepeti order. The dialog names no panel for it: the restaurant arranges it with
    /// Yemeksepeti (owner, 2026-12-31).
    /// </summary>
    public bool WholeOrderIsForThePlatform => Order.Platform == FoodPlatform.Yemeksepeti;

    /// <summary>Yemeksepeti: a product can be taken out, but only after the order was accepted.</summary>
    public bool NeedsAcceptance => Order.RemovalNeedsAcceptance && SomethingCanGo;

    /// <summary>
    /// Yemeksepeti: nothing can be taken out of this new order after the accept either, and Wasla cannot cancel an accepted
    /// order. So the dialog must not send anybody to the accept: the way is the rejection.
    /// </summary>
    public bool HasToBeRejectedInstead => Order.RemovalNeedsAcceptance && !SomethingCanGo;

    /// <summary>Some product can go and something stays in the order.</summary>
    private bool SomethingCanGo => Order.Items.Any(i => i.Removable.Any && i.Removable.Least < Order.Items.Sum(all => all.Quantity));

    /// <summary>At least one product can be taken out now.</summary>
    public bool CanChoose => !Order.RemovalNeedsAcceptance && Order.Items.Any(i => i.Removable.Any);

    /// <summary>
    /// What the dialog says under a product, as keys of <c>Orders.ItemRemoval</c> that take the platform's name: first why it
    /// cannot be taken out here when that is so, then what the platform says the customer wants when it is missing. The
    /// platform is named, because it sends "call me" also for choices that differ. Empty on a platform that sends no wish.
    /// </summary>
    public IReadOnlyList<string> NoteOf(OrderDetailResult.ItemResult item)
    {
        if (Order.Platform != FoodPlatform.Yemeksepeti)
            return [];
        var wish = "Wish." + (item.UnavailabilityHandling?.ToString() ?? "None");
        return item.Removable.Any ? [wish] : [item.Removable.Block?.ToString() ?? "NotHere", wish];
    }

    /// <summary>The note that every product has, said once above them; null when they differ or there is none.</summary>
    public IReadOnlyList<string>? SharedNote =>
        Order.Items.Count > 1 && NoteOf(Order.Items[0]) is { Count: > 0 } first && Order.Items.All(i => NoteOf(i).SequenceEqual(first)) ? first : null;

    /// <summary>Some product goes only after a call to the customer.</summary>
    public bool MayNeedACall => CanChoose && Order.Items.Any(i => i.Removable.NeedsACall);

    /// <summary>
    /// The customer does not want the order without this product. Wasla cannot cancel an order after the accept, so the dialog
    /// says where that is done.
    /// </summary>
    public static bool WantsTheOrderCancelled(OrderDetailResult.ItemResult item) =>
        item.UnavailabilityHandling == OrderItemUnavailabilityHandling.CancelOrder;

    /// <summary>
    /// Whether the new total can be told before the platform names it: only while the lines with their paid extras and the
    /// fees add up to the total. With a discount, or a VAT on top of the prices, they do not.
    /// </summary>
    public bool TotalAddsUp =>
        Order.Items.Sum(i => i.Amount.Line) + (Order.DeliveryFeeOutsideTotal ? 0m : Order.DeliveryFee) + Order.ServiceFee == Order.TotalAmount;

    /// <summary>
    /// Whether what a product costs is said beside it when it goes. A Yemeksepeti order can have its VAT on top of the lines,
    /// so there it would be too low.
    /// </summary>
    public bool ShowsAmounts => Order.Platform != FoodPlatform.Yemeksepeti || TotalAddsUp;

    /// <summary>The resource key of the platform's short name, as it stands in a sentence.</summary>
    public string PlatformNameKey => ShortNameKey(Order.Platform);

    public static string ShortNameKey(FoodPlatform platform) =>
        platform == FoodPlatform.TrendyolYemek ? "Orders.PlatformTrendyolGoShort" : "Orders.Platform" + platform;
}
