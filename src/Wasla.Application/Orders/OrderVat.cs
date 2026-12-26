namespace Wasla.Application.Orders;

/// <summary>
/// When an order's VAT is shown as its own row above the total. The platform's total is the authority and is never
/// recalculated; the row only explains why the item lines do not add up to it.
/// </summary>
public static class OrderVat
{
    /// <summary>
    /// <paramref name="vatAmount"/> when the item lines and fees are net, so that they add up to
    /// <paramref name="totalAmount"/> with it. Null when the platform sent no VAT, when the lines already reach the total
    /// (their prices include it, so a row would read as an extra charge), and when something else is part of the
    /// difference, such as a discount. The lines are rounded one by one, so one cent per line is allowed.
    /// </summary>
    public static decimal? Row(
        decimal? vatAmount, decimal totalAmount, decimal deliveryFee, decimal serviceFee, IReadOnlyCollection<decimal> lineTotals)
    {
        if (vatAmount is not { } vat)
            return null;

        vat = Math.Round(vat, 2, MidpointRounding.AwayFromZero);
        var missing = Math.Round(totalAmount - lineTotals.Sum() - deliveryFee - serviceFee, 2, MidpointRounding.AwayFromZero);
        return vat > 0m && missing > 0m && Math.Abs(missing - vat) <= 0.01m * lineTotals.Count ? vat : null;
    }
}
