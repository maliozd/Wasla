using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wasla.Application.Orders;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Platform.Yemeksepeti;

namespace Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

/// <summary>
/// What a change of its products makes of a stored Yemeksepeti order (WAS-375). The middleware's
/// <c>PRODUCT_ORDER_MODIFICATION_SUCCESSFUL</c> notice carries the updated order (plugin API, <c>updatedOrder</c>). Only its
/// products and amounts are taken, into the stored body: everything else of the order, the customer and the callback
/// addresses of its later steps included, stays what it was, whatever the notice leaves out.
/// </summary>
/// <param name="Order">The order as it is now, read like a dispatched one; its raw payload is the changed body.</param>
/// <param name="Added">Products the order has more of than before. Wasla never asks for that.</param>
internal sealed record YemeksepetiChangedOrder(
    ExternalOrderDto Order, PackageReplacement Replacement, IReadOnlyList<(string ProductName, decimal UnitPrice)> Added)
{
    private static readonly JsonSerializerOptions Written = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The lines are not the same any more.</summary>
    public bool ChangesTheProducts => Replacement.Removed.Count > 0 || Added.Count > 0;

    /// <summary>The notice repeats what the order already holds.</summary>
    public bool IsKnown { get; private init; }

    /// <summary>
    /// Reads the updated order, or returns null with the reason. An order that is not the stored one, or whose products,
    /// quantities, line prices or total cannot be read, is not used in part: an amount is never guessed.
    /// </summary>
    public static YemeksepetiChangedOrder? Read(string? storeId, string externalOrderId, string storedPayloadJson, string? updatedOrderJson, out string? problem)
    {
        problem = Problem(externalOrderId, updatedOrderJson);
        if (problem is not null)
            return null;

        var stored = Parse(storedPayloadJson);
        var updated = Parse(updatedOrderJson);
        if (stored is null || updated is null)
        {
            problem = "stored-order-not-readable";
            return null;
        }

        var isKnown = Changed.All(name => JsonNode.DeepEquals(stored[name], updated[name]));
        foreach (var name in Changed)
        {
            stored.Remove(name);
            if (updated[name] is { } value)
                stored[name] = value.DeepClone();
        }

        try
        {
            var change = Compare(storeId, storedPayloadJson, stored);
            problem = change is null ? "order-validation-error" : null;
            return change is null ? null : change with { IsKnown = isKnown };
        }
        catch (InvalidOperationException)
        {
            // A text that is not valid Unicode.
            problem = "order-validation-error";
            return null;
        }
    }

    /// <summary>
    /// The stored order without the products that were asked for, for a notice that says they are out but has no order that
    /// can be read. The amounts in it are the earlier ones. Null when the stored order does not have these products as they
    /// were asked for.
    /// </summary>
    public static YemeksepetiChangedOrder? Without(string? storeId, string storedPayloadJson, IReadOnlyList<OrderItemRemovalLine> asked)
    {
        if (asked.Count == 0 || Parse(storedPayloadJson) is not { } stored || stored["products"] is not JsonArray products
            || Lines(storeId, storedPayloadJson) is not { } lines || lines.Count != products.Count
            || asked.Any(a => a.Line < 0 || a.Line >= lines.Count || lines[a.Line].ProductName != a.ProductName || lines[a.Line].Quantity != a.Of)
            || asked.Sum(a => a.Quantity) >= lines.Sum(l => l.Quantity))
        {
            return null;
        }

        foreach (var line in asked.OrderByDescending(a => a.Line))
        {
            if (line.Quantity >= line.Of)
            {
                products.RemoveAt(line.Line);
                continue;
            }

            // What the units that are left cost by the unit price the platform stated; the order's total stays unknown.
            var left = line.Of - line.Quantity;
            products[line.Line]!["quantity"] = left.ToString(CultureInfo.InvariantCulture);
            products[line.Line]!["paidPrice"] = (lines[line.Line].UnitPrice * left).ToString(CultureInfo.InvariantCulture);
        }

        return Compare(storeId, storedPayloadJson, stored);
    }

    /// <summary>The parts of an order body that a change of its products changes.</summary>
    private static readonly string[] Changed = ["products", "price", "discounts"];

    private sealed record Line(string? Id, string ProductName, int Quantity, decimal UnitPrice);

    private static YemeksepetiChangedOrder? Compare(string? storeId, string earlierPayloadJson, JsonObject changed)
    {
        var payload = changed.ToJsonString(Written);
        if (YemeksepetiDispatchMapper.TryMap(storeId ?? string.Empty, payload, out _) is not { } order
            || Lines(storeId, earlierPayloadJson) is not { } earlier || Lines(storeId, payload) is not { } now)
        {
            return null;
        }

        var placeOf = new int?[earlier.Count];
        var isTaken = new bool[now.Count];
        Match((before, after) => before.Id is not null && before.Id == after.Id);
        // The platform may give the products of a changed order new ids.
        Match((before, after) => before.ProductName == after.ProductName && before.UnitPrice == after.UnitPrice);

        var removed = new List<RemovedPackageUnits>();
        var added = now.Where((_, i) => !isTaken[i]).Select(l => (l.ProductName, l.UnitPrice)).ToList();
        var map = new List<(int Line, bool IsLeft)>();
        var next = 0;
        for (var i = 0; i < earlier.Count; i++)
        {
            var line = earlier[i];
            map.Add((placeOf[i] ?? next, placeOf[i] is not null));
            if (placeOf[i] is not { } place)
            {
                removed.Add(new RemovedPackageUnits(line.ProductName, line.Quantity, line.UnitPrice, next, IsWholeLine: true));
                continue;
            }

            if (now[place].Quantity < line.Quantity)
                removed.Add(new RemovedPackageUnits(line.ProductName, line.Quantity - now[place].Quantity, line.UnitPrice, place, IsWholeLine: false));
            else if (now[place].Quantity > line.Quantity)
                added.Add((line.ProductName, line.UnitPrice));
            next = place + 1;
        }

        return new YemeksepetiChangedOrder(order, new PackageReplacement(removed, map), added);

        void Match(Func<Line, Line, bool> isSame)
        {
            for (var i = 0; i < earlier.Count; i++)
            {
                for (var j = 0; j < now.Count && placeOf[i] is null; j++)
                {
                    if (isTaken[j] || !isSame(earlier[i], now[j]))
                        continue;
                    placeOf[i] = j;
                    isTaken[j] = true;
                }
            }
        }
    }

    /// <summary>The products as the order's lines are stored, with the platform's id of each; null when the body is no order.</summary>
    private static List<Line>? Lines(string? storeId, string payloadJson)
    {
        if (YemeksepetiDispatchMapper.TryMap(storeId ?? string.Empty, payloadJson, out _) is not { } order)
            return null;
        using var document = JsonDocument.Parse(payloadJson);
        var ids = document.RootElement.GetProperty("products").EnumerateArray()
            .Where(p => p.ValueKind == JsonValueKind.Object)
            .Select(p => p.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null)
            .ToList();
        return order.Items.Zip(ids, (item, id) => new Line(id, item.ProductName, item.Quantity, item.UnitPrice)).ToList();
    }

    private static string? Problem(string externalOrderId, string? updatedOrderJson)
    {
        if (string.IsNullOrWhiteSpace(updatedOrderJson))
            return "no-updated-order";
        try
        {
            using var document = JsonDocument.Parse(updatedOrderJson);
            var order = document.RootElement;
            if (order.ValueKind != JsonValueKind.Object)
                return "no-updated-order";
            if (order.TryGetProperty("token", out var token) && token.ValueKind == JsonValueKind.String && token.GetString() != externalOrderId)
                return "another-order";
            if (!order.TryGetProperty("products", out var products) || products.ValueKind != JsonValueKind.Array || products.GetArrayLength() == 0
                || products.EnumerateArray().Any(p => p.ValueKind != JsonValueKind.Object || YemeksepetiProducts.Quantity(p) is null || !IsAmount(p, "paidPrice")))
                return "products-not-readable";
            return order.TryGetProperty("price", out var price) && price.ValueKind == JsonValueKind.Object && IsAmount(price, "grandTotal")
                ? null
                : "total-not-readable";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return "json-not-readable";
        }
    }

    private static bool IsAmount(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind is JsonValueKind.String or JsonValueKind.Number
        && decimal.TryParse(value.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var amount)
        && amount >= 0m;

    private static JsonObject? Parse(string? json)
    {
        try
        {
            var order = string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json) as JsonObject;
            // Reads the names now, so that a name that stands twice is refused here.
            return order?.Count >= 0 ? order : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }
    }
}
