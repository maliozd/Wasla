using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Wasla.Application.Abstractions.PlatformManagement;

namespace Wasla.Web.PlatformManagement;

/// <summary>
/// The price an operator types in the price dialog (WAS-295), read in the page's language. Only the language's decimal
/// separator is accepted (Turkish and Russian <c>,</c>, English <c>.</c>, Arabic <c>٫</c> and also <c>.</c>), never a group
/// separator, so <c>1.234</c> is never read as a thousand in one language and as one in another: it is refused. Arabic-Indic
/// digits are read as digits. A leading or trailing <c>₺</c> and spaces are ignored. Whether the value is a price Wasla may
/// ask for is <see cref="PlatformPriceLimits.IsValidPrice"/>'s decision, on the server.
/// </summary>
public static partial class PlatformPriceInput
{
    private const int MaxLength = 32;

    /// <summary>Reads <paramref name="text"/> as a price in <paramref name="culture"/>; false when it is not a number there.</summary>
    public static bool TryParse(string? text, CultureInfo culture, out decimal price)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return TryParse(text, DecimalSeparators(culture), out price);
    }

    /// <summary>Reads <paramref name="text"/> with each of <paramref name="separators"/> as the decimal separator.</summary>
    internal static bool TryParse(string? text, IReadOnlySet<char> separators, out decimal price)
    {
        price = 0m;
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxLength)
            return false;

        var normalized = new StringBuilder(text.Length);
        foreach (var c in text.Trim().Trim('₺').Trim())
        {
            if (c is >= '0' and <= '9')
                normalized.Append(c);
            else if (c is >= '٠' and <= '٩')
                normalized.Append((char)('0' + (c - '٠')));
            else if (c is >= '۰' and <= '۹')
                normalized.Append((char)('0' + (c - '۰')));
            else if (separators.Contains(c))
                normalized.Append('.');
            else
                return false;
        }

        var value = normalized.ToString();
        return Number().IsMatch(value)
               && decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out price);
    }

    /// <summary>A price as the dialog's field shows it in <paramref name="culture"/>: two decimals, no group separator.</summary>
    public static string Format(decimal price, CultureInfo culture) => price.ToString("0.00", culture);

    private static HashSet<char> DecimalSeparators(CultureInfo culture)
    {
        var separators = new HashSet<char>();
        if (culture.NumberFormat.NumberDecimalSeparator is { Length: 1 } own)
            separators.Add(own[0]);
        // Arabic keyboards type the Arabic decimal separator or a full stop; both mean the decimal point there.
        if (culture.TwoLetterISOLanguageName == "ar")
        {
            separators.Add('٫');
            separators.Add('.');
        }

        return separators;
    }

    [GeneratedRegex(@"^[0-9]+(\.[0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex Number();
}
