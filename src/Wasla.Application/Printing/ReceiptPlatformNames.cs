using Wasla.Domain.Enums;

namespace Wasla.Application.Printing;

/// <summary>
/// The platform name a receipt prints (WAS-327): the brand name users read, "Trendyol Go by Uber Eats" in full (owner
/// decision 2026-12-21), spelled the same in every receipt language, the restaurant's own channel included. The server writes it into the receipt payload as
/// <c>platformDisplayName</c> beside <c>platform</c>, which stays the enum name. Print Bridge prints the payload's name
/// and falls back to <see cref="Find"/> for a payload without one. The receipt settings' preview shows the same name.
/// </summary>
public static class ReceiptPlatformNames
{
    public const string TrendyolGo = "Trendyol Go by Uber Eats";
    public const string Yemeksepeti = "Yemeksepeti";
    public const string OwnChannel = "Kendi Kanalı";

    public static string Get(FoodPlatform platform) => platform switch
    {
        FoodPlatform.TrendyolYemek => TrendyolGo,
        FoodPlatform.Yemeksepeti => Yemeksepeti,
        FoodPlatform.OwnChannel => OwnChannel,
        _ => platform.ToString()
    };

    /// <summary>The name for a payload's <c>platform</c> value, the enum name; null for a value that names no platform.</summary>
    public static string? Find(string? platform)
    {
        if (string.IsNullOrWhiteSpace(platform))
            return null;

        var value = platform.Trim();
        foreach (var known in Enum.GetValues<FoodPlatform>())
        {
            if (string.Equals(known.ToString(), value, StringComparison.Ordinal))
                return Get(known);
        }

        return null;
    }
}
