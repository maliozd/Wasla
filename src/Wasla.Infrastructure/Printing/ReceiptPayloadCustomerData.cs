using System.Text.Json;
using System.Text.Json.Nodes;
using Wasla.Application.Printing;

namespace Wasla.Infrastructure.Printing;

/// <summary>
/// Takes the customer out of a stored receipt (<c>PrintJob.PayloadJson</c>, WAS-369) and leaves the rest of it as it was
/// printed. <see cref="OrderProperties"/> and <see cref="ItemProperties"/> name every property of
/// <see cref="ReceiptPayloadBuilder"/>'s payload that holds personal data; a test fails when a new property is on neither
/// these lists nor its list of kept ones.
/// </summary>
internal static class ReceiptPayloadCustomerData
{
    internal static readonly string[] OrderProperties =
    [
        "customerName",
        "customerPhone",
        "customerCallCode",
        "deliveryAddress",
        "deliveryAddressWithoutDirections",
        "deliveryAddressDirections",
        "customerDoorCode",
        "customerNote"
    ];

    internal static readonly string[] ItemProperties = ["notes"];

    private const string EmptyPayload = "{}";

    private static readonly JsonNodeOptions IgnoreCase = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// The receipt without the customer, or null when <paramref name="payloadJson"/> holds none and stays as it is. A
    /// payload that cannot be read becomes an empty one: nothing could tell what is in it.
    /// </summary>
    public static string? Remove(string payloadJson)
    {
        try
        {
            if (JsonNode.Parse(payloadJson, IgnoreCase) is not JsonObject receipt)
                return EmptyPayload;

            var removed = RemoveFrom(receipt, OrderProperties) | RemoveCash(receipt);
            if (receipt["items"] is JsonArray items)
            {
                foreach (var item in items.OfType<JsonObject>())
                    removed |= RemoveFrom(item, ItemProperties);
            }

            return removed ? receipt.ToJsonString() : null;
        }
        // ArgumentException: the same property twice in one object.
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return EmptyPayload;
        }
    }

    /// <summary>
    /// The way to pay stays. The lines under it say what the customer hands over in cash (<see cref="ReceiptPaymentTexts"/>)
    /// and go, as <c>Order.CashGiven</c> does.
    /// </summary>
    private static bool RemoveCash(JsonObject receipt)
    {
        if (receipt["paymentMethod"] is not JsonValue value || !value.TryGetValue<string>(out var payment) || payment.IndexOf('\n') is not (>= 0 and var end))
            return false;

        receipt["paymentMethod"] = payment[..end];
        return true;
    }

    private static bool RemoveFrom(JsonObject target, string[] properties)
    {
        var removed = false;
        foreach (var property in properties)
            removed |= target.Remove(property);
        return removed;
    }
}
