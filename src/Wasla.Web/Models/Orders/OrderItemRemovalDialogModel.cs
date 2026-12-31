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
    /// What the dialog says under a product, as keys of <c>Orders.ItemRemoval</c> that take the platform's name: what the
    /// platform reports as the customer's wish, and that the product cannot be taken out here. Empty on a platform that
    /// reports none.
    /// </summary>
    public IReadOnlyList<string> NoteOf(OrderDetailResult.ItemResult item)
    {
        if (Order.Platform != FoodPlatform.Yemeksepeti)
            return [];
        if (item.Removable.HasNoCode)
            return ["NoCode"];
        var reported = "Reported." + (item.UnavailabilityHandling?.ToString() ?? "None");
        return item.Removable.Any ? [reported] : [reported, "NotHere"];
    }

    /// <summary>The note that every product has, said once above them; null when they differ or there is none.</summary>
    public IReadOnlyList<string>? SharedNote =>
        Order.Items.Count > 1 && NoteOf(Order.Items[0]) is { Count: > 0 } first && Order.Items.All(i => NoteOf(i).SequenceEqual(first)) ? first : null;

    /// <summary>Some product goes only after a call to the customer.</summary>
    public bool MayNeedACall => CanChoose && Order.Items.Any(i => i.Removable.NeedsACall);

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

    /// <summary>The resource key of the platform's short name, as it stands in a sentence.</summary>
    public string PlatformNameKey => ShortNameKey(Order.Platform);

    public static string ShortNameKey(FoodPlatform platform) =>
        platform == FoodPlatform.TrendyolYemek ? "Orders.PlatformTrendyolGoShort" : "Orders.Platform" + platform;
}
