using System.Globalization;

namespace Wasla.Application.Orders;

/// <summary>
/// The codes people read for one order (WAS-358): the restaurant's own number with the platform's codes below it, or the
/// platform's order number alone for an order without an own number. The own number is never shown without the
/// platform's codes, and none of them identifies the order in Wasla.
/// </summary>
/// <param name="Main">The large code: the own number, otherwise the platform's order number.</param>
/// <param name="PlatformCodes">The smaller codes below it: the platform's order number and short code. Empty without an own number.</param>
public sealed record OrderCodeDisplay(string Main, IReadOnlyList<string> PlatformCodes)
{
    /// <summary>The platform's codes as one line, or null when there are none. Reads left to right in every language.</summary>
    public string? PlatformLine => PlatformCodes.Count == 0 ? null : string.Join(" · ", PlatformCodes);

    /// <summary>Every code as one line, for places with a single text.</summary>
    public string Line => PlatformLine is null ? Main : $"{Main} · {PlatformLine}";

    /// <param name="externalOrderId">Stands in for a missing order number.</param>
    public static OrderCodeDisplay For(int? waslaOrderNumber, string? orderCode, string? shortOrderCode, string? externalOrderId = null)
    {
        if (waslaOrderNumber is not { } number)
            return new OrderCodeDisplay(orderCode ?? string.Empty, []);

        var platformNumber = string.IsNullOrWhiteSpace(orderCode) ? externalOrderId?.Trim() : orderCode.Trim();
        string?[] codes = [platformNumber, ShortOrderCodes.ApartFrom(platformNumber, shortOrderCode)];
        return new OrderCodeDisplay(
            number.ToString(CultureInfo.InvariantCulture),
            codes.OfType<string>().Where(code => code.Length > 0).ToList());
    }

    /// <summary>
    /// The own number a search text stands for, or null. Only digits without a leading zero: "047" is a platform's short
    /// code, never number 47.
    /// </summary>
    public static int? SearchNumber(string? search)
    {
        var term = search?.Trim();
        return !string.IsNullOrEmpty(term)
            && term[0] != '0'
            && int.TryParse(term, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? number
                : null;
    }
}
