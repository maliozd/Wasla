using System.Globalization;
using System.Text;
using System.Text.Json;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Platform.Yemeksepeti;

namespace Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

/// <summary>
/// Reads one order of the Delivery Hero POS middleware's Dispatch Order request (plugin API, <c>pluginOrder.yaml</c>) into
/// an <see cref="ExternalOrderDto"/>. The middleware's order <c>token</c> is the provider order id; the platform's order
/// <c>code</c> is what the restaurant sees. Unknown properties are ignored, as the contract requires. The whole body is
/// kept as the raw payload: accept and reject read their callback addresses from it.
/// </summary>
internal static class YemeksepetiDispatchMapper
{
    /// <summary>The status a newly dispatched Direct-flow order has: waiting for the restaurant's accept or reject.</summary>
    public const string ReceivedStatus = "RECEIVED";

    public static ExternalOrderDto? TryMap(string remoteId, string json, out string? problem)
    {
        problem = null;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            problem = "json-not-readable";
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                problem = "order-validation-error";
                return null;
            }

            var token = Text(root, "token")?.Trim();
            if (string.IsNullOrEmpty(token) || token.Length > 128)
            {
                problem = "order-validation-error: token";
                return null;
            }

            if (!root.TryGetProperty("products", out var products) || products.ValueKind != JsonValueKind.Array)
            {
                problem = "order-validation-error: products";
                return null;
            }

            var items = new List<ExternalOrderItemDto>();
            var index = 0;
            foreach (var product in products.EnumerateArray())
            {
                index++;
                if (product.ValueKind != JsonValueKind.Object)
                    continue;
                var name = Bound(Text(product, "name"), 300);
                if (string.IsNullOrWhiteSpace(name))
                {
                    problem = "order-validation-error: product name";
                    return null;
                }

                var quantity = (int)Math.Max(1, Math.Round(Number(product, "quantity") ?? 1));
                var paid = Number(product, "paidPrice") ?? 0m;
                var unit = Number(product, "unitPrice") ?? (quantity > 0 ? paid / quantity : paid);
                var options = new List<ExternalOrderItemOptionDto>();
                AddToppings(product, options);
                items.Add(new ExternalOrderItemDto(
                    Text(product, "id") ?? index.ToString(CultureInfo.InvariantCulture),
                    name,
                    quantity,
                    unit,
                    paid,
                    Bound(Text(product, "comment"), 1000),
                    options)
                {
                    UnavailabilityHandling = UnavailabilityHandling(product)
                });
            }

            var price = root.TryGetProperty("price", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
            var total = price.ValueKind == JsonValueKind.Object ? Number(price, "grandTotal") ?? 0m : 0m;
            var deliveryFee = 0m;
            if (price.ValueKind == JsonValueKind.Object && price.TryGetProperty("deliveryFees", out var fees) && fees.ValueKind == JsonValueKind.Array)
            {
                foreach (var fee in fees.EnumerateArray())
                    deliveryFee += fee.ValueKind == JsonValueKind.Object ? Number(fee, "value") ?? 0m : 0m;
            }

            var subtotal = (price.ValueKind == JsonValueKind.Object ? Number(price, "subTotal") : null) ?? items.Sum(i => i.TotalPrice);

            var customer = root.TryGetProperty("customer", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
            var customerName = customer.ValueKind == JsonValueKind.Object
                ? string.Join(' ', new[] { Text(customer, "firstName"), Text(customer, "lastName") }.Where(s => !string.IsNullOrWhiteSpace(s))).Trim()
                : string.Empty;
            var phone = customer.ValueKind == JsonValueKind.Object ? Text(customer, "mobilePhone") : null;

            var code = Text(root, "code") ?? Readable(root, "shortCode") ?? token;
            var pickup = root.TryGetProperty("pickup", out var pickupElement) && pickupElement.ValueKind == JsonValueKind.Object ? pickupElement : default;
            var delivery = Child(root, "delivery");
            var fulfillmentMode = YemeksepetiOrderType.FulfillmentMode(root);
            var payment = PaymentText(root);

            return new ExternalOrderDto(
                ProviderPlatform.Yemeksepeti,
                token,
                Bound(code, 128)!,
                Time(root, "createdAt"),
                Bound(customerName, 200) ?? string.Empty,
                Bound(phone, 50) ?? string.Empty,
                Bound(Address(root), 1000) ?? string.Empty,
                subtotal,
                deliveryFee,
                0m,
                total,
                payment.Method,
                PaymentStatus(root),
                ReceivedStatus,
                json,
                items,
                Bound(Note(root), NoteMaxLength))
            {
                ProviderStoreId = remoteId,
                CustomerAddressDirections = Bound(Directions(root), DirectionsMaxLength),
                AddressParts = AddressParts(Child(delivery, "address"), fulfillmentMode),
                FulfillmentMode = fulfillmentMode,
                MealCard = payment.MealCard,
                // WAS-320: the pickup object (pluginOrder.yaml "Pickup"): an optional code, empty by default, and the time
                // the order should be ready for the customer (null: as soon as possible).
                PickupCode = pickup.ValueKind == JsonValueKind.Object && Bound(Text(pickup, "pickupCode"), 64) is { Length: > 0 } pickupCode ? pickupCode : null,
                PickupAtUtc = pickup.ValueKind == JsonValueKind.Object ? Time(pickup, "pickupTime") : null,
                // Information for the restaurant: a value that is missing or cannot be read never refuses the order.
                ShortOrderCode = Whole(root, "shortCode", ExternalOrderDto.ShortOrderCodeMaxLength),
                IsPreOrder = Flag(root, "preOrder"),
                ExpectedDeliveryAtUtc = PlannedTime(delivery, "expectedDeliveryTime"),
                CourierPickupAtUtc = PlannedTime(delivery, "riderPickupTime"),
                CustomerDoorCode = Whole(Child(delivery, "address"), "intercom", ExternalOrderDto.CustomerDoorCodeMaxLength),
                VatAmount = Amount(price, "vatTotal"),
                DiscountAmount = Discount(root, price)
            };
        }
    }

    /// <summary>
    /// <c>comments.customerComment</c> without the payment words (WAS-394): Yemeksepeti sends the order's own
    /// <c>payment.type</c> as the comment, alone or after "; ".
    /// </summary>
    private static string? Note(JsonElement root)
    {
        var text = NoteAsSent(root)?.Trim();
        if (string.IsNullOrEmpty(text) || PaymentWords(root) is not { } payment)
            return text;

        return WithoutPaymentWords(text, payment).Trim() is { Length: > 0 } note ? note : null;
    }

    private static string? NoteAsSent(JsonElement root) =>
        Child(root, "comments") is { ValueKind: JsonValueKind.Object } comments ? Text(comments, "customerComment") : null;

    /// <summary>
    /// <c>delivery.address.deliveryInstructions</c>, the directions to a vendor-delivery order's address (WAS-330). Kept
    /// apart from the address text; an order without a delivery address has none. Yemeksepeti sends
    /// "1 | what the customer typed; payment.type" (WAS-394): the payment words are left out, and the first part too when
    /// it only repeats the floor or the entrance. Any other first part may be the customer's own and stays.
    /// </summary>
    private static string? Directions(JsonElement root)
    {
        var text = DirectionsAsSent(root)?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;
        if (PaymentWords(root) is not { } payment)
            return text;

        const string separator = " | ";
        var address = Child(Child(root, "delivery"), "address");
        var end = text.IndexOf(separator, StringComparison.Ordinal);
        if (end < 0)
        {
            text = WithoutPaymentWords(text, payment).Trim();
            return text.Length == 0 || IsFloorOrEntrance(address, text) ? null : text;
        }

        var first = text[..end];
        var typed = WithoutPaymentWords(text[(end + separator.Length)..], payment);
        if (IsFloorOrEntrance(address, first))
            text = typed.Trim();
        else
            text = string.IsNullOrWhiteSpace(typed) ? first : (first + separator + typed).Trim();
        return text.Length == 0 ? null : text;
    }

    private static string? DirectionsAsSent(JsonElement root) =>
        Child(Child(root, "delivery"), "address") is { ValueKind: JsonValueKind.Object } address ? Text(address, "deliveryInstructions") : null;

    /// <summary>This order's own <c>payment.type</c>. The only text ever cut: never a list of known words.</summary>
    private static string? PaymentWords(JsonElement root) => Payment(root, "type")?.Trim() is { Length: > 0 } type ? type : null;

    /// <summary>Empty when the text is the payment words alone; otherwise without one "; payment words" at its end.</summary>
    private static string WithoutPaymentWords(string text, string payment)
    {
        if (string.Equals(text.Trim(), payment, StringComparison.Ordinal))
            return string.Empty;
        var ending = "; " + payment;
        return text.EndsWith(ending, StringComparison.Ordinal) ? text[..^ending.Length] : text;
    }

    private static bool IsFloorOrEntrance(JsonElement address, string text) =>
        text.Trim() is { Length: > 0 } value
        && (string.Equals(Readable(address, "floor")?.Trim(), value, StringComparison.Ordinal)
            || string.Equals(Readable(address, "entrance")?.Trim(), value, StringComparison.Ordinal));

    /// <summary>
    /// An order stored before WAS-394 holds the note and the directions with the payment words. When the platform delivers
    /// the same text again, the stored one stays, so the repeated dispatch is no change. A text the platform did change is
    /// read as for a new order.
    /// </summary>
    public static ExternalOrderDto KeepStoredTexts(ExternalOrderDto external, string? storedNote, string? storedDirections)
    {
        var noteDiffers = !string.IsNullOrEmpty(storedNote) && storedNote != external.CustomerNote;
        var directionsDiffer = !string.IsNullOrEmpty(storedDirections) && storedDirections != external.CustomerAddressDirections;
        if (external.Platform != ProviderPlatform.Yemeksepeti || (!noteDiffers && !directionsDiffer))
            return external;

        try
        {
            using var document = JsonDocument.Parse(external.RawPayloadJson);
            var root = document.RootElement;
            if (noteDiffers && Bound(NoteAsSent(root), NoteMaxLength)?.Trim() == storedNote)
                external = external with { CustomerNote = storedNote };
            if (directionsDiffer && Bound(DirectionsAsSent(root), DirectionsMaxLength)?.Trim() == storedDirections)
                external = external with { CustomerAddressDirections = storedDirections };
            return external;
        }
        catch (JsonException)
        {
            // Not a dispatch body (a mock order): there is nothing to compare with.
            return external;
        }
    }

    private const int NoteMaxLength = 2000;
    private const int DirectionsMaxLength = 500;

    /// <summary>
    /// <c>itemUnavailabilityHandling</c>, what the customer wants when the item is not available. The contract says to
    /// expect more values, so an unknown one reads as absent.
    /// </summary>
    private static ProviderItemUnavailabilityHandling? UnavailabilityHandling(JsonElement product) =>
        Readable(product, "itemUnavailabilityHandling")?.Trim().ToUpperInvariant() switch
        {
            "REMOVE" => ProviderItemUnavailabilityHandling.Remove,
            "REDUCE_QUANTITY" => ProviderItemUnavailabilityHandling.ReduceQuantity,
            "CALL_CUSTOMER_AND_REPLACE" => ProviderItemUnavailabilityHandling.CallCustomerAndReplace,
            "CANCEL_ORDER" => ProviderItemUnavailabilityHandling.CancelOrder,
            _ => null
        };

    /// <summary>
    /// The sum of the order's own <c>discounts</c>, or the deprecated <c>price.discountAmountTotal</c> when that list is
    /// missing or empty. The <c>discounts</c> of products and toppings are not added: they are not further discounts. A sum
    /// of 0 is no discount. When one entry has no readable amount the sum would be wrong, so there is none.
    /// </summary>
    private static decimal? Discount(JsonElement root, JsonElement price)
    {
        var sum = 0m;
        if (root.TryGetProperty("discounts", out var discounts) && discounts.ValueKind == JsonValueKind.Array && discounts.GetArrayLength() > 0)
        {
            foreach (var discount in discounts.EnumerateArray())
            {
                if (Amount(discount, "amount") is not { } amount)
                    return null;
                sum += amount;
            }
        }
        else
        {
            sum = Amount(price, "discountAmountTotal") ?? 0m;
        }

        return sum is > 0m and < MaxAmount ? sum : null;
    }

    private const decimal MaxAmount = 1_000_000_000m;

    /// <summary>An amount that is only shown. A negative or impossibly large one reads as absent.</summary>
    private static decimal? Amount(JsonElement element, string name) =>
        decimal.TryParse(Readable(element, name), NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) && amount is >= 0m and < MaxAmount
            ? amount
            : null;

    /// <summary>
    /// A time the order is planned for. It normally lies in the future, so only the year is checked: a placeholder such as
    /// 0001-01-01 reads as absent.
    /// </summary>
    private static DateTime? PlannedTime(JsonElement element, string name) =>
        DateTimeOffset.TryParse(Readable(element, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
        && time.UtcDateTime is { Year: >= 2000 and < 2100 } utc
            ? utc
            : null;

    private static bool? Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    /// <summary>A code that is only useful whole: trimmed, and absent when it is blank or longer than <paramref name="max"/>.</summary>
    private static string? Whole(JsonElement element, string name, int max) =>
        Readable(element, name)?.Trim() is { Length: > 0 } text && text.Length <= max ? text : null;

    private static JsonElement Child(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var child) && child.ValueKind == JsonValueKind.Object ? child : default;

    /// <summary>
    /// The text or number of an optional field, or null, also for a text that is not valid Unicode (an unpaired surrogate
    /// escape), which <see cref="JsonElement.GetString"/> refuses.
    /// </summary>
    private static string? Readable(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number)
            return value.GetRawText();
        if (value.ValueKind != JsonValueKind.String)
            return null;
        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The identifiers of a dispatched order that operators may see for an unknown Remote ID (WAS-328): the middleware's
    /// order id, the order code, the Yemeksepeti restaurant code and the test flag. Never the customer, the address or the
    /// items. A body that is not a JSON object gives no identifier.
    /// </summary>
    public static YemeksepetiOrderIdentifiers ReadIdentifiers(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new YemeksepetiOrderIdentifiers(null, null, null, false);

            var vendorCode = root.TryGetProperty("platformRestaurant", out var restaurant) && restaurant.ValueKind == JsonValueKind.Object
                ? Text(restaurant, "id")
                : null;
            var isTest = root.TryGetProperty("test", out var test) && test.ValueKind == JsonValueKind.True;
            return new YemeksepetiOrderIdentifiers(Text(root, "token"), Text(root, "code") ?? Readable(root, "shortCode"), vendorCode, isTest);
        }
        catch (JsonException)
        {
            return new YemeksepetiOrderIdentifiers(null, null, null, false);
        }
    }

    /// <summary>
    /// The delivery address of a vendor-delivery order. Own-delivery and pickup orders carry none (the platform's rider
    /// or the customer collects the order), so their address stays empty.
    /// </summary>
    private static string? Address(JsonElement root)
    {
        if (!root.TryGetProperty("delivery", out var delivery) || delivery.ValueKind != JsonValueKind.Object
            || !delivery.TryGetProperty("address", out var address) || address.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var street = string.Join(' ', new[] { Text(address, "street"), Text(address, "number") }.Where(s => !string.IsNullOrWhiteSpace(s)));
        // Values only: the receipt and the screens show the address as the platform wrote it, in any language.
        var unit = string.Join(", ", new[]
        {
            Text(address, "building"),
            Text(address, "entrance"),
            Text(address, "floor"),
            Text(address, "flatNumber")
        }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()));
        var area = string.Join(", ", new[]
        {
            Text(address, "deliveryArea"),
            Text(address, "deliveryMainArea"),
            Text(address, "city"),
            Text(address, "postcode")
        }.Where(s => !string.IsNullOrWhiteSpace(s)));
        // The workplace the customer named, unless another part already says it (often as the building).
        var company = Readable(address, "company")?.Trim();
        if (AddressNames.Any(name => SameText(Text(address, name), company)))
            company = null;
        // The delivery instructions are the address directions, stored on their own (Directions), not in this text.
        var parts = new[] { street, company, unit, area }.Where(s => !string.IsNullOrWhiteSpace(s));
        var text = string.Join(" / ", parts);
        return text.Length == 0 ? null : text;
    }

    /// <summary>
    /// The parts and the location of the address (WAS-365), each as the platform sent it. An order the platform's rider
    /// delivers or the customer collects has none, whatever its address object holds. A value that cannot be read or used
    /// is absent and never refuses the order.
    /// </summary>
    private static ExternalAddressParts? AddressParts(JsonElement address, ProviderFulfillmentMode? mode) =>
        mode is ProviderFulfillmentMode.PlatformCourier or ProviderFulfillmentMode.CustomerPickup
            ? null
            : ExternalAddressParts.From(
                street: Readable(address, "street"),
                houseNumber: Readable(address, "number"),
                building: Readable(address, "building"),
                entrance: Readable(address, "entrance"),
                floor: Readable(address, "floor"),
                flat: Readable(address, "flatNumber"),
                area: Readable(address, "deliveryArea"),
                mainArea: Readable(address, "deliveryMainArea"),
                city: Readable(address, "city"),
                postcode: Readable(address, "postcode"),
                latitude: Readable(address, "latitude"),
                longitude: Readable(address, "longitude"));

    private static readonly string[] AddressNames =
        ["street", "number", "building", "entrance", "floor", "flatNumber", "deliveryArea", "deliveryMainArea", "city", "postcode"];

    /// <summary>The same words whatever their case, with the Turkish i and ı.</summary>
    private static bool SameText(string? left, string? right) =>
        string.Compare(left?.Trim(), right, CultureInfo.GetCultureInfo("tr-TR"), CompareOptions.IgnoreCase) == 0;

    private static void AddToppings(JsonElement parent, List<ExternalOrderItemOptionDto> options)
    {
        if (!parent.TryGetProperty("selectedToppings", out var toppings) && !parent.TryGetProperty("children", out toppings))
            return;
        if (toppings.ValueKind != JsonValueKind.Array)
            return;

        foreach (var topping in toppings.EnumerateArray())
        {
            if (topping.ValueKind != JsonValueKind.Object)
                continue;
            var name = Bound(Text(topping, "name"), 200);
            if (!string.IsNullOrWhiteSpace(name))
            {
                var quantity = Number(topping, "quantity") ?? 1m;
                var label = quantity > 1 ? $"{quantity.ToString("0.##", CultureInfo.InvariantCulture)} x {name}" : name;
                options.Add(new ExternalOrderItemOptionDto(Bound(label, 200)!, Number(topping, "price") ?? 0m));
            }

            if (topping.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
                AddToppings(topping, options);
        }
    }

    private static ProviderPaymentStatus PaymentStatus(JsonElement root)
    {
        var status = Payment(root, "status");
        return status?.ToLowerInvariant() switch
        {
            "paid" => ProviderPaymentStatus.Paid,
            "pending" => ProviderPaymentStatus.Pending,
            _ => ProviderPaymentStatus.Unknown
        };
    }

    private static YemeksepetiPaymentText PaymentText(JsonElement root) =>
        YemeksepetiPaymentText.Read(Payment(root, "type"), paid: PaymentStatus(root) == ProviderPaymentStatus.Paid);

    /// <summary>
    /// <c>payment.type</c> when Wasla does not know all of its words (WAS-378), for the log: it is the only way to learn
    /// what the platform really sends. The text alone, on one line, at most 40 characters and with every digit as #: free
    /// text could hold the number of a card.
    /// </summary>
    public static string? UnrecognisedPaymentType(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (PaymentText(document.RootElement).IsRecognised || Payment(document.RootElement, "type")?.Trim() is not { Length: > 0 } type)
            return null;

        return string.Concat(type.EnumerateRunes().Take(40).Select(rune => Rune.IsDigit(rune) ? "#" : Rune.IsControl(rune) ? " " : rune.ToString()));
    }

    private static string? Payment(JsonElement root, string name) => Readable(Child(root, "payment"), name);

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>A money or count field: the contract sends them as strings ("8.00"), sometimes as numbers.</summary>
    private static decimal? Number(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static DateTime? Time(JsonElement element, string name) =>
        DateTimeOffset.TryParse(Text(element, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time.UtcDateTime
            : null;

    private static string? Bound(string? value, int max)
    {
        if (value is null)
            return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}
