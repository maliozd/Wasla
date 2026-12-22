using System.Text.RegularExpressions;
using Wasla.Domain.Entities.Central;

namespace Wasla.Application.PlatformConnections.Yemeksepeti;

/// <summary>Why a restaurant's Yemeksepeti link or code cannot be used.</summary>
public enum YemeksepetiReferenceError
{
    None = 0,
    Required = 1,
    TooLong = 2,

    /// <summary>Neither a Yemeksepeti restaurant page address nor a restaurant code.</summary>
    NotRecognised = 3
}

/// <summary>
/// The restaurant's Yemeksepeti link or code (WAS-328), which is all a restaurant gives Wasla to connect: the address of
/// its Yemeksepeti restaurant page (<c>https://www.yemeksepeti.com/restaurant/ab12/ornek-lokanta</c>, with or without the
/// scheme) or the restaurant code alone (<c>ab12</c>). The code is what a Wasla operator sends to Yemeksepeti; it is kept
/// in lower case, as Yemeksepeti writes it.
/// </summary>
public static partial class YemeksepetiRestaurantReference
{
    private const string Host = "yemeksepeti.com";

    public static YemeksepetiReferenceError TryParse(string? input, out string reference, out string vendorCode)
    {
        reference = string.Empty;
        vendorCode = string.Empty;
        var text = input?.Trim() ?? string.Empty;
        if (text.Length == 0)
            return YemeksepetiReferenceError.Required;
        if (text.Length > YemeksepetiRestaurantLink.RestaurantReferenceMaxLength)
            return YemeksepetiReferenceError.TooLong;

        string? code;
        if (CodePattern().IsMatch(text))
        {
            code = text;
        }
        else
        {
            code = CodeFromAddress(text);
            if (code is null)
                return YemeksepetiReferenceError.NotRecognised;
        }

        reference = text;
        vendorCode = code.ToLowerInvariant();
        return YemeksepetiReferenceError.None;
    }

    /// <summary>The code in a Yemeksepeti restaurant page address: the segment after <c>/restaurant/</c>.</summary>
    private static string? CodeFromAddress(string text)
    {
        var candidate = text.Contains("://", StringComparison.Ordinal) ? text : "https://" + text;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var url)
            || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(url.UserInfo))
        {
            return null;
        }

        var host = url.IdnHost.ToLowerInvariant();
        if (host != Host && !host.EndsWith("." + Host, StringComparison.Ordinal))
            return null;

        var segments = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 1 < segments.Length; i++)
        {
            if (string.Equals(segments[i], "restaurant", StringComparison.OrdinalIgnoreCase) && CodePattern().IsMatch(segments[i + 1]))
                return segments[i + 1];
        }

        return null;
    }

    [GeneratedRegex("^[A-Za-z0-9]{2,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();
}
