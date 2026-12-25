using System.Text.Json.Nodes;
using Wasla.PrintBridge.Printing;

namespace Wasla.PrintBridge.Tests;

/// <summary>
/// WAS-330 adds <c>deliveryAddressDirections</c> and <c>customerCallCode</c> to the receipt payload. This Print Bridge
/// formatter, the text receipt until layout D2 (WAS-332) prints them, skips unknown payload properties: a payload with
/// the new properties prints exactly what the same payload without them prints, whatever the visibility settings say.
/// The payload is synthetic and shaped like <c>ReceiptPayloadBuilder</c>'s camelCase output.
/// </summary>
public sealed class ReceiptPayloadAddressDirectionsTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void NewProperties_AreIgnored_AndChangeNothingPrinted(bool showAddress, bool showPhone)
    {
        var withoutNewFields = Payload(showAddress, showPhone);
        var withNewFields = JsonNode.Parse(withoutNewFields)!.AsObject();
        withNewFields["deliveryAddressDirections"] = "Arka kapı, zil bozuk";
        withNewFields["customerCallCode"] = "673985557";

        var formatter = new ReceiptFormatter();
        var before = formatter.Format(withoutNewFields, normalizeTurkishChars: false);
        var after = formatter.Format(withNewFields.ToJsonString(), normalizeTurkishChars: false);

        Assert.Equal(before, after);
        Assert.DoesNotContain("Invalid payload", after, StringComparison.Ordinal);
        Assert.DoesNotContain("zil bozuk", after, StringComparison.Ordinal);
        Assert.DoesNotContain("673985557", after, StringComparison.Ordinal);
        Assert.Equal(showAddress, after.Contains("Kontrat Sokak 1", StringComparison.Ordinal));
    }

    private static string Payload(bool showAddress, bool showPhone) =>
        new JsonObject
        {
            ["platform"] = "TrendyolYemek",
            ["externalOrderCode"] = "1199521762",
            ["receivedAtUtc"] = "2026-12-21T10:00:00Z",
            ["customerName"] = "Oms M",
            ["customerPhone"] = "0212 365 34 03",
            ["deliveryAddress"] = "Kontrat Sokak 1, Moda, İstanbul",
            ["totalAmount"] = 145.0m,
            ["template"] = new JsonObject
            {
                ["showCustomerName"] = true,
                ["showCustomerPhone"] = showPhone,
                ["showDeliveryAddress"] = showAddress,
                ["language"] = "tr"
            },
            ["items"] = new JsonArray
            {
                new JsonObject { ["productName"] = "Kontrat Menü", ["quantity"] = 1, ["unitPrice"] = 145.0m, ["lineTotal"] = 145.0m }
            }
        }.ToJsonString();
}
