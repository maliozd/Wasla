using System.Globalization;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;

namespace Wasla.Application.Printing;

/// <summary>
/// Amounts on the receipt Print Bridge draws (WAS-332) and in its preview in Wasla Web: "₺1.886,50" in Turkish, a discount
/// "−₺50,00". Thousands and decimals are separated as Wasla Web does it in the receipt's language, written out here so a
/// receipt does not depend on the language data of the computer it is made on. Arabic writes numbers like English
/// (<see cref="LatinNumbers"/>). The lira sign stands first in every language.
/// </summary>
public static class ReceiptAmounts
{
    private const string Minus = "\u2212";

    private static readonly NumberFormatInfo Turkish = Separators(".", ",");
    private static readonly NumberFormatInfo English = Separators(",", ".");
    private static readonly NumberFormatInfo Russian = Separators("\u00A0", ",");

    public static string InLira(string? language, decimal amount) =>
        (amount < 0 ? Minus : string.Empty) + OrderCurrency.Symbol + Math.Abs(amount).ToString(
            "N2",
            ReceiptLanguageCodes.Normalize(language) switch
            {
                ReceiptLanguageCodes.English or ReceiptLanguageCodes.Arabic => English,
                ReceiptLanguageCodes.Russian => Russian,
                _ => Turkish
            });

    private static NumberFormatInfo Separators(string thousands, string decimals) =>
        new() { NumberGroupSeparator = thousands, NumberDecimalSeparator = decimals };
}
