using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>
/// What a line of an order adds to the total with its paid extras (<see cref="OrderTotalRows.LineAmounts"/>).
/// </summary>
/// <param name="Line">The whole line.</param>
/// <param name="Unit">One of its units, when others stay.</param>
public readonly record struct OrderLineAmount(decimal Line, decimal Unit);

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
    public static OrderTotalRows For(Order order) => For(order, out _);

    /// <summary>
    /// The rows, and what the products and their extras come to: the receipt's subtotal. A Trendyol GO line already has
    /// its extras in it. A Yemeksepeti line does not (<c>paidPrice</c>), so their prices are added here. No order has shown
    /// whether an extra of a line with several products is charged once or for each of them, so the order's own total
    /// decides: the count that reaches it is used.
    /// </summary>
    /// <param name="linesTotal">Null when the total does not tell how often the extras count. There are no rows then.</param>
    public static OrderTotalRows For(Order order, out decimal? linesTotal)
    {
        var lines = order.Items.Sum(i => i.TotalPrice);
        var once = order.Items.Sum(i => i.Options.Sum(o => o.Price));
        // The mock Yemeksepeti client's lines have them too. It states no discount and no VAT, so nothing else can hide there.
        var alreadyInTheLines = order.DiscountAmount is null or 0m && order.VatAmount is null or 0m
            && lines + order.DeliveryFee + order.ServiceFee == order.TotalAmount;
        if (order.Platform != FoodPlatform.Yemeksepeti || once == 0m || alreadyInTheLines)
        {
            linesTotal = lines;
            return Explain(order, lines) ?? default;
        }

        var forEachProduct = order.Items.Sum(i => i.Quantity * i.Options.Sum(o => o.Price));
        decimal[] sums = once == forEachProduct ? [lines + once] : [lines + once, lines + forEachProduct];
        var fitting = sums.Where(sum => Explain(order, sum) is not null).ToList();

        // Both counts can reach the total by chance. By the contract the total is the products and extras, less the discount
        // and with the VAT on top, so the count that needs every stated amount is the right one.
        if (fitting.Count > 1)
        {
            var stated = new OrderTotalRows(
                order.DiscountAmount is > 0m and var discount ? Cents(discount) : null,
                order.VatAmount is > 0m and var vat ? Cents(vat) : null);
            fitting.RemoveAll(sum => Explain(order, sum) != stated);
        }

        linesTotal = fitting.Count == 1 ? fitting[0] : sums.Length == 1 ? sums[0] : null;
        return linesTotal is { } goods ? Explain(order, goods) ?? default : default;
    }

    /// <summary>
    /// What each line adds to the total, its paid extras included, in the order of the lines. The extras count as the rows
    /// above the total count them; where the total does not tell, for each unit of the line, as in the platform's test orders
    /// of 2026-12-31. A VAT on top of the prices and a discount belong to the order and are in no line.
    /// </summary>
    public static IReadOnlyList<OrderLineAmount> LineAmounts(Order order)
    {
        For(order, out var linesTotal);
        var lines = order.Items.Sum(i => i.TotalPrice);
        var areInTheLines = linesTotal == lines;
        var countOnce = linesTotal == lines + order.Items.Sum(ExtrasOf);
        return order.Items.Select(item =>
        {
            var extras = areInTheLines ? 0m : ExtrasOf(item) * (countOnce ? 1 : item.Quantity);
            var line = item.TotalPrice + extras;
            // An extra that counts once stays with the units that are left.
            return new OrderLineAmount(line, item.Quantity > 1 ? Cents((countOnce ? item.TotalPrice : line) / item.Quantity) : line);
        }).ToList();

        static decimal ExtrasOf(OrderItem item) => item.Options.Sum(o => o.Price);
    }

    /// <summary>The rows that bring <paramref name="lines"/> to the order's total, or null when none do.</summary>
    private static OrderTotalRows? Explain(Order order, decimal lines)
    {
        var discount = Cents(order.DiscountAmount ?? 0m);
        var vat = Cents(order.VatAmount ?? 0m);
        var beyondLines = order.TotalAmount - lines - order.ServiceFee;

        if (Rows(beyondLines - order.DeliveryFee) is { } rows)
            return rows;
        if (order.DeliveryFee > 0m && Rows(beyondLines) is { } rowsWithoutTheFee)
            return rowsWithoutTheFee with { DeliveryFeeOutsideTotal = true };
        return null;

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
