using System.Text.Json;
using Wasla.Application.Orders;

namespace Wasla.PrintBridge.Printing;

internal static class ReceiptPayloadReader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static string? TryGetPlatform(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var root = doc.RootElement;
            if (TryGetString(root, "platform", out var platform) && !string.IsNullOrWhiteSpace(platform))
                return platform.Trim();
            if (TryGetString(root, "Platform", out platform) && !string.IsNullOrWhiteSpace(platform))
                return platform.Trim();
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    /// <summary>
    /// The order's codes for the app's own job list: the restaurant's number and the platform's codes (WAS-358), or the
    /// platform's number alone for a payload without an own number.
    /// </summary>
    public static string? TryGetOrderDisplay(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("waslaOrderNumber", out var own)
                && own.ValueKind == JsonValueKind.Number
                && own.TryGetInt32(out var number))
            {
                TryGetString(root, "externalOrderCode", out var orderCode);
                TryGetString(root, "shortOrderCode", out var shortCode);
                TryGetString(root, "externalOrderId", out var orderId);
                return OrderCodeDisplay.For(number, orderCode, shortCode, orderId).Line;
            }

            if (TryGetString(root, "externalOrderCode", out var code) && !string.IsNullOrWhiteSpace(code))
                return code.Trim();
            if (TryGetString(root, "ExternalOrderCode", out code) && !string.IsNullOrWhiteSpace(code))
                return code.Trim();
            if (TryGetString(root, "externalOrderId", out var id) && !string.IsNullOrWhiteSpace(id))
                return id.Trim();
            if (TryGetString(root, "ExternalOrderId", out id) && !string.IsNullOrWhiteSpace(id))
                return id.Trim();
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    private static bool TryGetString(JsonElement root, string propertyName, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(propertyName, out var prop))
            return false;
        if (prop.ValueKind != JsonValueKind.String)
            return false;
        value = prop.GetString() ?? string.Empty;
        return true;
    }
}
