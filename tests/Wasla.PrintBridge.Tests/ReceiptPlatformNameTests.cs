using System.Text.Json.Nodes;
using Wasla.Application.Printing;
using Wasla.PrintBridge.Printing;

namespace Wasla.PrintBridge.Tests;

/// <summary>
/// WAS-327: the receipt prints the platform's name alone, centred on its own line, without a label (owner decisions of
/// 2026-12-21 and 2026-12-24): "Trendyol Go by Uber Eats" in full, never the enum name, spelled the same in every receipt
/// language. The name comes from the payload's <c>platformDisplayName</c>. A payload from a server before WAS-327 has
/// only <c>platform</c>, the enum name, and prints the name <see cref="ReceiptPlatformNames"/> gives it. The template's
/// <c>showPlatformName</c> still hides the line. The job history keeps reading <c>platform</c>. The payloads are
/// synthetic and shaped like <c>ReceiptPayloadBuilder</c>'s camelCase output.
/// </summary>
public sealed class ReceiptPlatformNameTests
{
    private const string Separator = "--------------------------------";

    // "Deneme Restoran" has 15 characters: (32 - 15) / 2 = 8 spaces before it.
    private const string Header = "        Deneme Restoran";

    [Theory]
    [InlineData("tr", "Sipariş: 1000032762")]
    [InlineData("en", "Order: 1000032762")]
    [InlineData("ar", "الطلب: 1000032762")]
    [InlineData("ru", "Заказ: 1000032762")]
    public void TheName_IsCentredOnItsOwnLine_WithoutALabel_InEveryLanguage(string language, string orderLine)
    {
        var lines = Lines(Payload("TrendyolYemek", ReceiptPlatformNames.TrendyolGo, language));

        // 24 characters: (32 - 24) / 2 = 4 spaces before the name, which is printed whole.
        Assert.Equal([Header, Separator, "    Trendyol Go by Uber Eats", orderLine], lines[..4]);
        Assert.DoesNotContain(lines, l => l.Contains("TrendyolYemek", StringComparison.Ordinal));
        foreach (var label in new[] { "Platform", "Платформа", "المنصة" })
            Assert.DoesNotContain(lines, l => l.Contains(label, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("TrendyolYemek", "Trendyol Go by Uber Eats", "    Trendyol Go by Uber Eats")]
    [InlineData("Yemeksepeti", "Yemeksepeti", "          Yemeksepeti")]
    // A payload from a server before WAS-327: only the enum name.
    [InlineData("TrendyolYemek", null, "    Trendyol Go by Uber Eats")]
    [InlineData("Yemeksepeti", null, "          Yemeksepeti")]
    [InlineData("OwnChannel", null, "          Kendi Kanalı")]
    // A platform this Print Bridge does not know: the server's name, or else the value as it is.
    [InlineData("NewPlatform", "Yeni Platform", "         Yeni Platform")]
    [InlineData("NewPlatform", null, "          NewPlatform")]
    public void TheLine_PrintsTheServersName_OrTheNameOfTheEnumName(string platform, string? displayName, string expected)
    {
        var lines = Lines(Payload(platform, displayName, "tr"));

        Assert.Equal([Header, Separator, expected, "Sipariş: 1000032762"], lines[..4]);
    }

    [Theory]
    [InlineData("tr")]
    [InlineData("ar")]
    public void ShowPlatformNameOff_PrintsNoPlatformLine(string language)
    {
        var lines = Lines(Payload("TrendyolYemek", ReceiptPlatformNames.TrendyolGo, language, showPlatformName: false));

        Assert.Equal(Separator, lines[1]);
        Assert.DoesNotContain(lines, l => l.Contains("Trendyol", StringComparison.Ordinal));
    }

    [Fact]
    public void TheJobHistory_KeepsReadingTheEnumName()
    {
        var payload = Payload("TrendyolYemek", ReceiptPlatformNames.TrendyolGo, "tr");

        Assert.Equal("TrendyolYemek", ReceiptPayloadReader.TryGetPlatform(payload));
    }

    private static string[] Lines(string payload) =>
        new ReceiptFormatter().Format(payload, normalizeTurkishChars: false).Replace("\r\n", "\n").Split('\n');

    private static string Payload(string platform, string? displayName, string language, bool showPlatformName = true)
    {
        var payload = new JsonObject
        {
            ["tenantDisplayName"] = "Deneme Restoran",
            ["platform"] = platform,
            ["externalOrderCode"] = "1000032762",
            ["receivedAtUtc"] = "2026-12-24T10:00:00Z",
            ["totalAmount"] = 145.0m,
            ["template"] = new JsonObject
            {
                ["showRestaurantName"] = true,
                ["showPlatformName"] = showPlatformName,
                ["language"] = language
            },
            ["items"] = new JsonArray
            {
                new JsonObject { ["productName"] = "Kontrat Menü", ["quantity"] = 1, ["unitPrice"] = 145.0m, ["lineTotal"] = 145.0m }
            }
        };
        if (displayName is not null)
            payload["platformDisplayName"] = displayName;
        return payload.ToJsonString();
    }
}
