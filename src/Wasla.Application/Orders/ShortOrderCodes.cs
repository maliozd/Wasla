namespace Wasla.Application.Orders;

/// <summary>
/// The platform's short order code beside the order number (WAS-353). Codes repeat over time, so a code finds and shows
/// orders but never identifies one.
/// </summary>
public static class ShortOrderCodes
{
    /// <summary>
    /// The short code to show beside <paramref name="orderCode"/>: null when it is blank, or the same as the order code,
    /// which then already is the short code because the platform sent no number.
    /// </summary>
    public static string? ApartFrom(string? orderCode, string? shortOrderCode)
    {
        var code = shortOrderCode?.Trim();
        return string.IsNullOrEmpty(code) || string.Equals(code, orderCode?.Trim(), StringComparison.Ordinal) ? null : code;
    }

    /// <summary>The upper-case text a search compares with whole short codes, or null when nothing is searched.</summary>
    public static string? SearchTerm(string? search) =>
        string.IsNullOrWhiteSpace(search) ? null : search.Trim().ToUpperInvariant();
}
