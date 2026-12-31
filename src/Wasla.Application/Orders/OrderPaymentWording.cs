using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>Which words a payment method takes on the screens and on the receipt (WAS-394).</summary>
public enum OrderPaymentWording
{
    /// <summary>The method's own words. A meal card's own words are about the door.</summary>
    AsMethod,

    /// <summary>Cash or a card the courier still collects at the door.</summary>
    AtTheDoor,

    /// <summary>A card used at the counter of a pickup order, which has no door. Cash there keeps its own word.</summary>
    AtPickup
}

/// <summary>The one rule for who still owes the money, for every screen and the receipt.</summary>
public static class OrderPaymentWordings
{
    /// <summary>
    /// The money is taken when the order is handed over, at the door or at the counter. Both the method and the status must
    /// say so: a paid, failed or unknown payment, or an unknown method, is not known to be open.
    /// </summary>
    public static bool IsToCollect(PaymentMethod method, PaymentStatus status) =>
        status == PaymentStatus.Pending && method is (PaymentMethod.Cash or PaymentMethod.CreditCard or PaymentMethod.MealCard);

    public static OrderPaymentWording For(PaymentMethod method, PaymentStatus status, OrderFulfillmentMode? mode)
    {
        var pickup = mode == OrderFulfillmentMode.CustomerPickup;
        return method switch
        {
            PaymentMethod.MealCard => pickup ? OrderPaymentWording.AtPickup : OrderPaymentWording.AsMethod,
            PaymentMethod.CreditCard when IsToCollect(method, status) => pickup ? OrderPaymentWording.AtPickup : OrderPaymentWording.AtTheDoor,
            PaymentMethod.Cash when IsToCollect(method, status) && !pickup => OrderPaymentWording.AtTheDoor,
            _ => OrderPaymentWording.AsMethod
        };
    }
}
