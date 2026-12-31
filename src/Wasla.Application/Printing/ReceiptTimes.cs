using System.Globalization;
using Wasla.Application.Abstractions.Printing;

namespace Wasla.Application.Printing;

/// <summary>
/// Times and dates on the receipt Print Bridge draws (WAS-332) and in its preview in Wasla Web. They are written out for each
/// receipt language, so a receipt does not depend on the language data of the computer it is made on.
/// </summary>
public static class ReceiptTimes
{
    /// <summary>The time's figures. In Arabic and English a day has twice twelve hours: see <see cref="Half"/>.</summary>
    public static string Figures(string? language, DateTime at) => at.ToString(
        ReceiptLanguageCodes.Normalize(language) switch
        {
            ReceiptLanguageCodes.Arabic => "hh:mm",
            ReceiptLanguageCodes.English => "h:mm",
            _ => "HH:mm"
        },
        CultureInfo.InvariantCulture);

    /// <summary>What follows the figures to tell morning from evening, with the space before it; empty for a 24-hour time.</summary>
    public static string Half(string? language, DateTime at) => ReceiptLanguageCodes.Normalize(language) switch
    {
        ReceiptLanguageCodes.Arabic => at.Hour < 12 ? " ص" : " م",
        ReceiptLanguageCodes.English => at.Hour < 12 ? " AM" : " PM",
        _ => string.Empty
    };

    public static string Date(string? language, DateTime at) => at.ToString(
        ReceiptLanguageCodes.Normalize(language) switch
        {
            ReceiptLanguageCodes.Arabic => "dd/MM/yyyy",
            ReceiptLanguageCodes.English => "M/d/yyyy",
            _ => "dd.MM.yyyy"
        },
        CultureInfo.InvariantCulture);
}
