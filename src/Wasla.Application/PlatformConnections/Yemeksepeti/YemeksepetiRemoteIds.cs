using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Wasla.Domain.Entities.Central;

namespace Wasla.Application.PlatformConnections.Yemeksepeti;

/// <summary>
/// The Remote IDs Wasla generates for Yemeksepeti restaurants (WAS-328): <c>wasla-</c> and the tenant's slug, then
/// <c>-2</c>, <c>-3</c> and so on while a candidate is already taken (by a retired link of the same tenant, or by another
/// tenant whose slug happens to read the same). Lower-case letters, digits and single hyphens only, at most
/// <see cref="YemeksepetiRestaurantLink.RemoteIdMaxLength"/> characters, so the id is safe in the plugin's request path.
/// </summary>
public static partial class YemeksepetiRemoteIds
{
    public const string Prefix = "wasla-";

    /// <summary>How many candidates a request tries before it gives up.</summary>
    public const int MaxCandidates = 50;

    // Room for the longest suffix ("-50") inside the column.
    private const int MaxBaseLength = YemeksepetiRestaurantLink.RemoteIdMaxLength - 3;

    /// <summary>The <paramref name="attempt"/>-th candidate for a tenant slug, counted from 0.</summary>
    public static string Candidate(string? tenantSlug, int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(attempt);
        var baseId = BaseFor(tenantSlug);
        return attempt == 0 ? baseId : baseId + "-" + (attempt + 1).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Whether a Remote ID has the shape Wasla gives: lower-case letters and digits in hyphen-separated parts.</summary>
    public static bool IsValid(string? remoteId) =>
        remoteId is { Length: > 0 and <= YemeksepetiRestaurantLink.RemoteIdMaxLength } && Shape().IsMatch(remoteId);

    private static string BaseFor(string? tenantSlug)
    {
        var builder = new StringBuilder(Prefix);
        var lastWasHyphen = true;
        foreach (var c in (tenantSlug ?? string.Empty).ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                builder.Append(c);
                lastWasHyphen = false;
            }
            else if (!lastWasHyphen)
            {
                builder.Append('-');
                lastWasHyphen = true;
            }
        }

        var value = builder.ToString();
        if (value.Length > MaxBaseLength)
            value = value[..MaxBaseLength];
        value = value.TrimEnd('-');
        // A slug with no letter or digit leaves only the prefix ("wasla" once trimmed).
        return value.Length > Prefix.Length ? value : Prefix + "restaurant";
    }

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();
}
