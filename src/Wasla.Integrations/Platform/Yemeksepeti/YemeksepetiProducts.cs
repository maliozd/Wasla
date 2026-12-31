using System.Globalization;
using System.Text.Json;

namespace Wasla.Integrations.Platform.Yemeksepeti;

/// <summary>How a product of a middleware order is read, for the order's lines and for a request that names one of them.</summary>
public static class YemeksepetiProducts
{
    /// <summary>
    /// The product's <c>quantity</c>, which the contract sends as a text ("2"), sometimes as a number; null when it is
    /// missing, unreadable or not above 0.
    /// </summary>
    public static int? Quantity(JsonElement product)
    {
        if (!product.TryGetProperty("quantity", out var value))
            return null;
        var stated = value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetDecimal(out var number) ? number : (decimal?)null,
            JsonValueKind.String => decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null,
            _ => null
        };
        return stated is > 0m and <= int.MaxValue and var quantity ? (int)Math.Max(1m, Math.Round(quantity)) : null;
    }
}
