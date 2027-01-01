using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Platform.Yemeksepeti;

namespace Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

/// <summary>
/// What a change of its products makes of a stored Yemeksepeti order (WAS-375). The middleware's
/// <c>PRODUCT_ORDER_MODIFICATION_SUCCESSFUL</c> notice carries the updated order (plugin API, <c>updatedOrder</c>). Only its
/// products and amounts are taken, into the stored body: everything else of the order, the customer and the callback
/// addresses of its later steps included, stays what it was, whatever the notice leaves out. So do the note, the toppings,
/// the code and the wish of a product that the notice names by the same <c>id</c> without them
/// (<see cref="KeepWhatIsLeftOut"/>).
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

        try
        {
            KeepWhatIsLeftOut(stored["products"] as JsonArray, (JsonArray)updated["products"]!);
            var isKnown = Changed.All(name => JsonNode.DeepEquals(stored[name], updated[name]));
            foreach (var name in Changed)
            {
                stored.Remove(name);
                if (updated[name] is { } value)
                    stored[name] = value.DeepClone();
            }

            var change = Compare(storeId, storedPayloadJson, stored);
            problem = change is null ? "order-validation-error" : null;
            return change is null ? null : change with { IsKnown = isKnown };
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // A text that is not valid Unicode, or a product with the same field twice.
            problem = "order-validation-error";
            return null;
        }
    }

    /// <summary>
    /// Gives a product of the updated order what the notice does not say about it, from the stored product with the same
    /// <c>id</c>. No real updated order was seen yet (2026-12-31), and a kitchen that loses a note about an allergy because
    /// another product was taken out is the worst that can happen here.
    /// <list type="bullet">
    /// <item><c>comment</c>, <c>remoteCode</c> and <c>itemUnavailabilityHandling</c>: kept when the field is missing, null or
    /// an empty text. Taking a product out gives nobody a reason to empty them on another one.</item>
    /// <item>The toppings: kept when the list is missing or null. An empty list is what the platform says: toppings are part
    /// of the price, and that is taken from the notice too.</item>
    /// <item>Quantities and amounts: never. Without them the notice cannot be used (<see cref="Problem"/>).</item>
    /// </list>
    /// </summary>
    private static void KeepWhatIsLeftOut(JsonArray? stored, JsonArray updated)
    {
        var known = (stored ?? []).OfType<JsonObject>().ToLookup(IdOf);
        foreach (var products in updated.OfType<JsonObject>().ToLookup(IdOf))
        {
            if (products.Key is null || products.Count() != 1 || known[products.Key].Count() != 1)
                continue;

            var (product, before) = (products.Single(), known[products.Key].Single());
            foreach (var name in KeptTexts)
            {
                if (IsEmpty(product[name]) && !IsEmpty(before[name]))
                    product[name] = before[name]!.DeepClone();
            }

            if (Toppings.All(name => product[name] is null) && Toppings.FirstOrDefault(name => before[name] is not null) is { } list)
                product[list] = before[list]!.DeepClone();
        }

        static string? IdOf(JsonObject product) => TextOf(product["id"]);
        static bool IsEmpty(JsonNode? field) => field is null || TextOf(field) is { } text && string.IsNullOrWhiteSpace(text);
        static string? TextOf(JsonNode? field) => field?.GetValueKind() == JsonValueKind.String ? field.GetValue<string>() : null;
    }

    private static readonly string[] KeptTexts = ["comment", "remoteCode", "itemUnavailabilityHandling"];

    /// <summary>The two names a product's toppings have (<see cref="YemeksepetiDispatchMapper"/>).</summary>
    private static readonly string[] Toppings = ["selectedToppings", "children"];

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

    /// <param name="Amount">What the line adds to the order's total, its paid extras included.</param>
    private sealed record Line(string? Id, string ProductName, int Quantity, decimal UnitPrice, OrderLineAmount Amount)
    {
        /// <summary>The amount of so many units that are gone; null when it is the unit price for each.</summary>
        public decimal? AmountOf(int units)
        {
            var amount = units == Quantity ? Amount.Line : Amount.Unit * units;
            return amount == UnitPrice * units ? null : amount;
        }
    }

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
                removed.Add(new RemovedPackageUnits(line.ProductName, line.Quantity, line.UnitPrice, next, IsWholeLine: true, line.AmountOf(line.Quantity)));
                continue;
            }

            if (line.Quantity - now[place].Quantity is > 0 and var units)
                removed.Add(new RemovedPackageUnits(line.ProductName, units, line.UnitPrice, place, IsWholeLine: false, line.AmountOf(units)));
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

    /// <summary>What each product adds to the total, by the one rule for it, which reads the order as it is stored.</summary>
    private static IReadOnlyList<OrderLineAmount> AmountsOf(ExternalOrderDto order) => OrderTotalRows.LineAmounts(new Order
    {
        Platform = FoodPlatform.Yemeksepeti,
        TotalAmount = order.Total,
        DeliveryFee = order.DeliveryFee,
        ServiceFee = order.ServiceFee,
        VatAmount = order.VatAmount,
        DiscountAmount = order.DiscountAmount,
        Items = order.Items.Select(item => new OrderItem
        {
            Quantity = item.Quantity,
            TotalPrice = item.TotalPrice,
            Options = item.Options.Select(option => new OrderItemOption { Price = option.Price }).ToList()
        }).ToList()
    });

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
        return order.Items.Zip(ids, AmountsOf(order)).Select(l => new Line(l.Second, l.First.ProductName, l.First.Quantity, l.First.UnitPrice, l.Third)).ToList();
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
