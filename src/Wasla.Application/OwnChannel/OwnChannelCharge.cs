namespace Wasla.Application.OwnChannel;

/// <summary>
/// From when the own order page is charged (docs/orders/own-channel.md): free from its first publishing until the business's
/// next monthly payment, which is the first one that holds the price. There are no part-month amounts. A business that pays
/// its plan once a year has no such payment, so its page is free for the first month and then charged monthly on its own.
/// </summary>
public static class OwnChannelCharge
{
    /// <param name="paymentDayUtc">Any day on which the business's monthly payment falls due, past or future; null when unknown.</param>
    /// <returns>The day of the first payment that holds the price, or null when the payment day is not known.</returns>
    public static DateTime? StartsAt(DateTime firstPublishedUtc, bool paysYearly, DateTime? paymentDayUtc)
    {
        if (paysYearly)
            return firstPublishedUtc.AddMonths(1);
        if (paymentDayUtc is not { } day)
            return null;

        // Counted from the known day every time, so a payment on the 31st stays the last day of a shorter month only there.
        var months = (firstPublishedUtc.Year - day.Year) * 12 + firstPublishedUtc.Month - day.Month;
        var inThatMonth = day.AddMonths(months);
        return inThatMonth > firstPublishedUtc ? inThatMonth : day.AddMonths(months + 1);
    }
}
