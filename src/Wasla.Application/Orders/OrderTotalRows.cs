using Wasla.Domain.Entities.TenantDb;

namespace Wasla.Application.Orders;

/// <summary>
/// The discount and the VAT an order shows as rows of their own above the total. The platform's total is the authority and
/// is never recalculated; the rows only explain why the item lines and fees do not add up to it.
/// </summary>
/// <param name="Discount">The discount as a positive amount, taken off the lines; null when there is no row.</param>
/// <param name="Vat">The VAT, on top of the lines; null when there is no row.</param>
public readonly record struct OrderTotalRows(decimal? Discount, decimal? Vat)
{
    /// <summary>
    /// The order has a delivery fee and its total is reached exactly without it, so the total does not contain it (WAS-355).
    /// Its row says so; without the words it would look like a part of the total.
    /// </summary>
    public bool DeliveryFeeOutsideTotal { get; init; }

    /// <summary>
    /// The rows that, with the lines and fees of <paramref name="order"/>, reach its total: the discount alone when the
    /// prices include the VAT, both when they do not, or the VAT alone when there is no discount or the lines already have
    /// it taken off. None when the lines reach the total by themselves, and none when these amounts do not explain the
    /// difference: a row that does not add up would mislead. A total that is not reached with the delivery fee is tried
    /// once more without it. The lines are rounded one by one, so one cent per line is allowed.
    /// </summary>
    public static OrderTotalRows For(Order order)
    {
        var discount = Cents(order.DiscountAmount ?? 0m);
        var vat = Cents(order.VatAmount ?? 0m);
        var beyondLines = order.TotalAmount - order.Items.Sum(i => i.TotalPrice) - order.ServiceFee;

        if (Rows(beyondLines - order.DeliveryFee) is { } rows)
            return rows;
        if (order.DeliveryFee > 0m && Rows(beyondLines) is { } rowsWithoutTheFee)
            return rowsWithoutTheFee with { DeliveryFeeOutsideTotal = true };
        return default;

        OrderTotalRows? Rows(decimal toExplain)
        {
            var difference = Cents(toExplain);
            if (Explains(0m))
                return default(OrderTotalRows);
            if (discount > 0m && Explains(-discount))
                return new OrderTotalRows(discount, null);
            if (discount > 0m && vat > 0m && Explains(vat - discount))
                return new OrderTotalRows(discount, vat);
            if (vat > 0m && Explains(vat))
                return new OrderTotalRows(null, vat);
            return null;

            bool Explains(decimal amount) => Math.Abs(difference - amount) <= 0.01m * order.Items.Count;
        }
    }

    private static decimal Cents(decimal amount) => Math.Round(amount, 2, MidpointRounding.AwayFromZero);
}
