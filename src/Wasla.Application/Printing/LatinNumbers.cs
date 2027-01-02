using System.Globalization;

namespace Wasla.Application.Printing;

/// <summary>
/// Numbers are written the same way in every language: Latin digits, and in Arabic "," for thousands and "." for decimals
/// ("1,080.50", owner's decision). .NET prints Latin digits for ar-SA but puts the Arabic separators between them; this
/// returns the same culture with the separators, percent sign and minus that Unicode gives Arabic text with Latin digits,
/// which are the ones the browser writes for <c>ar-SA-u-nu-latn</c> (<c>wasla-locale.js</c>). Other languages are unchanged.
/// </summary>
public static class LatinNumbers
{
    // The left-to-right marks keep the sign on its side of the number inside Arabic text.
    private const string Percent = "\u200E%\u200E";
    private const string Minus = "\u200E-";

    public static CultureInfo For(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        if (culture.TwoLetterISOLanguageName != "ar")
            return culture;

        var latin = (CultureInfo)culture.Clone();
        var numbers = latin.NumberFormat;
        numbers.NumberGroupSeparator = numbers.CurrencyGroupSeparator = numbers.PercentGroupSeparator = ",";
        numbers.NumberDecimalSeparator = numbers.CurrencyDecimalSeparator = numbers.PercentDecimalSeparator = ".";
        numbers.PercentSymbol = Percent;
        numbers.NegativeSign = Minus;
        return CultureInfo.ReadOnly(latin);
    }
}
