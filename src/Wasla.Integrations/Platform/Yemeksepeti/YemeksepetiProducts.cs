using System.Globalization;
using System.Text.Json;

namespace Wasla.Integrations.Platform.Yemeksepeti;

/// <summary>Whether a request can name a product of a stored middleware order.</summary>
public enum YemeksepetiProductCode
{
    Known = 0,

    /// <summary>Its <c>id</c> or its <c>remoteCode</c> is missing; the contract requires both.</summary>
    Missing = 1,

    /// <summary>Another line of the order has the same <c>id</c>.</summary>
    OnTwoLines = 2
}

/// <summary>How a product of a middleware order is read, for the order's lines and for a request that names one of them.</summary>
public static class YemeksepetiProducts
{
    /// <summary>
    /// For each product of a stored order, in its own list order, whether a request can name it. Nobody knows yet whether a
    /// restaurant without a menu mapping gets a <c>remoteCode</c> (2026-12-31). Empty when the text is no order.
    /// </summary>
    public static IReadOnlyList<YemeksepetiProductCode> CodesOf(string? storedPayloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(storedPayloadJson) ? "{}" : storedPayloadJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("products", out var products) || products.ValueKind != JsonValueKind.Array)
                return [];

            var known = products.EnumerateArray()
                .Where(p => p.ValueKind == JsonValueKind.Object)
                .Select(p => (Id: Text(p, "id"), RemoteCode: Text(p, "remoteCode")))
                .ToList();
            return known
                .Select(p => !IsKnownByCode(p.Id, p.RemoteCode) ? YemeksepetiProductCode.Missing
                    : known.Count(other => other.Id == p.Id) > 1 ? YemeksepetiProductCode.OnTwoLines
                    : YemeksepetiProductCode.Known)
                .ToList();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return [];
        }
    }

    internal static bool IsKnownByCode(string? id, string? remoteCode) => !string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(remoteCode);

    private static string? Text(JsonElement product, string name) =>
        product.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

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
