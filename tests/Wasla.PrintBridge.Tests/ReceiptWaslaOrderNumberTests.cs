using System.Text.Json.Nodes;
using Wasla.PrintBridge.Printing;

namespace Wasla.PrintBridge.Tests;

/// <summary>
/// WAS-358: the receipt prints the restaurant's own order number and, on the next line, the platform's codes. An order
/// without an own number (stored before WAS-358, or a payload from an older server) prints the platform's number as before.
/// The payloads are synthetic and shaped like <c>ReceiptPayloadBuilder</c>'s camelCase output.
/// </summary>
public sealed class ReceiptWaslaOrderNumberTests
{
    private const int LineWidth = 32;

    [Theory]
    [InlineData("tr", "Sipariş: 47", "Platform: 11979932505 / 1E1")]
    [InlineData("en", "Order: 47", "Platform: 11979932505 / 1E1")]
    [InlineData("ar", "الطلب: 47", "المنصة: 11979932505 / 1E1")]
    [InlineData("ru", "Заказ: 47", "Платформа: 11979932505 / 1E1")]
    public void TheOwnNumberComesFirst_AndThePlatformsCodesBelowIt(string language, string orderLine, string codesLine)
    {
        var lines = Lines(Payload(47, "11979932505", "1E1", language));

        var order = Array.IndexOf(lines, orderLine);
        Assert.True(order > 0, string.Join('\n', lines));
        Assert.Equal(codesLine, lines[order + 1]);
    }

    [Theory]
    [InlineData(null)]
    // The same code twice is printed once.
    [InlineData("11979932505")]
    public void WithoutASecondCode_ThePlatformsNumberStandsAlone(string? shortCode)
    {
        var lines = Lines(Payload(999999, "11979932505", shortCode, "tr"));

        var order = Array.IndexOf(lines, "Sipariş: 999999");
        Assert.Equal("Platform: 11979932505", lines[order + 1]);
    }

    [Theory]
    [InlineData("tr")]
    [InlineData("ru")]
    public void LongCodes_WrapAndAreNeverCut(string language)
    {
        const string longNumber = "4D5AC-2026-1199-7000";
        var lines = Lines(Payload(123456, longNumber, "99887766", language));

        Assert.Contains(lines, l => l.Contains(longNumber, StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("99887766", StringComparison.Ordinal));
        Assert.All(lines, l => Assert.True(l.Length <= LineWidth, l));
    }

    /// <summary>A code without spaces that is wider than the paper: whole on its lines, none wider than the paper.</summary>
    [Theory]
    [InlineData("tr", "Platform:")]
    [InlineData("ar", "المنصة:")]
    [InlineData("ru", "Платформа:")]
    public void ACodeWiderThanThePaper_IsBrokenAtTheLineWidth(string language, string label)
    {
        const string first32 = "4d5ac0e1b2c3d4e5f60718293a4b5c6d";
        const string next32 = "7e8f90a1b2c3d4e5f60718293a4b5c6e";
        var lines = Lines(Payload(47, first32 + next32 + "7f80", "1E1", language));

        var start = Array.IndexOf(lines, label);
        Assert.True(start > 0, string.Join('\n', lines));
        Assert.Equal([first32, next32, "7f80 / 1E1"], lines[(start + 1)..(start + 4)]);
        Assert.All(lines, l => Assert.True(l.Length <= LineWidth, l));
    }

    /// <summary>The other wrapped values: the labelled address and note, the product (its first word is the quantity) and an option.</summary>
    [Fact]
    public void AWordWiderThanThePaper_IsBroken_AfterItsLabelToo()
    {
        var wide = new string('A', 32) + new string('B', 32) + "CC";
        var payload = JsonNode.Parse(Payload(47, "11979932505", null, "tr"))!.AsObject();
        payload["deliveryAddress"] = wide + " Sokak";
        payload["items"] = new JsonArray
        {
            new JsonObject
            {
                ["productName"] = wide, ["quantity"] = 2, ["lineTotal"] = 10m, ["notes"] = wide,
                ["options"] = new JsonArray { new JsonObject { ["name"] = wide, ["price"] = 0m } }
            }
        };

        var lines = Lines(payload.ToJsonString());

        string[] broken = [new('A', 32), new('B', 32)];
        foreach (var (label, tail) in new[] { ("Adres ", "CC Sokak"), ("2x", "CC"), ("  Not ", "CC"), ("  + ", "CC") })
        {
            var start = Array.IndexOf(lines, label);
            Assert.True(start > 0, label + "\n" + string.Join('\n', lines));
            Assert.Equal([.. broken, tail], lines[(start + 1)..(start + 4)]);
        }

        Assert.All(lines, l => Assert.True(l.Length <= LineWidth, l));
    }

    /// <summary>Under a label the next line is indented by two: a word of 30 keeps the indent, one of 31 or 32 stands whole without it.</summary>
    [Theory]
    [InlineData(30, "  ")]
    [InlineData(31, "")]
    [InlineData(32, "")]
    public void AWordThatFitsThePaper_IsNeverBroken(int length, string indent)
    {
        var word = new string('A', length);
        var payload = JsonNode.Parse(Payload(47, "11979932505", null, "tr"))!.AsObject();
        payload["deliveryAddress"] = word;

        var lines = Lines(payload.ToJsonString());

        Assert.Equal(indent + word, lines[Array.IndexOf(lines, "Adres ") + 1]);
    }

    [Fact]
    public void ABrokenWord_KeepsACharacterOfTwoHalvesWhole()
    {
        var name = new string('A', 31) + "🍕" + new string('B', 5);
        var payload = JsonNode.Parse(Payload(47, "11979932505", null, "tr"))!.AsObject();
        payload["items"]![0]!["productName"] = name;

        var lines = Lines(payload.ToJsonString());

        var start = Array.IndexOf(lines, "1x");
        Assert.Equal([new string('A', 31), "🍕BBBBB"], lines[(start + 1)..(start + 3)]);
    }

    /// <summary>A customer's own line breaks without spaces: every line fits, so the text prints exactly as it was written.</summary>
    [Fact]
    public void AValueWithItsOwnLineBreaks_IsNotBroken_WhenEveryLineFits()
    {
        const string address = "Cumhuriyet\nMahallesi\nAtatürk\nCaddesi\nNumara:12";
        var payload = JsonNode.Parse(Payload(47, "11979932505", null, "tr"))!.AsObject();
        payload["deliveryAddress"] = address;

        Assert.Contains("Adres " + Environment.NewLine + "  " + address + Environment.NewLine,
            new ReceiptFormatter().Format(payload.ToJsonString(), normalizeTurkishChars: false), StringComparison.Ordinal);
    }

    [Fact]
    public void AnOrderWithoutAnOwnNumber_PrintsAsBefore()
    {
        var lines = Lines(Payload(null, "11979932505", "1E1", "tr"));

        Assert.Contains("Sipariş: 11979932505", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("Platform:", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("1E1", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(47, "11979932505", "1E1", "47 · 11979932505 · 1E1")]
    [InlineData(47, "11979932505", null, "47 · 11979932505")]
    [InlineData(null, "11979932505", "1E1", "11979932505")]
    public void TheJobList_ShowsTheSameCodesOnOneLine(int? own, string code, string? shortCode, string expected) =>
        Assert.Equal(expected, ReceiptPayloadReader.TryGetOrderDisplay(Payload(own, code, shortCode, "tr")));

    private static string[] Lines(string payload) =>
        new ReceiptFormatter().Format(payload, normalizeTurkishChars: false).Replace("\r\n", "\n").Split('\n');

    private static string Payload(int? own, string code, string? shortCode, string language)
    {
        var payload = new JsonObject
        {
            ["tenantDisplayName"] = "Deneme Restoran",
            ["platform"] = "TrendyolYemek",
            ["platformDisplayName"] = "Trendyol Go by Uber Eats",
            ["externalOrderCode"] = code,
            ["totalAmount"] = 145.0m,
            ["template"] = new JsonObject { ["showRestaurantName"] = true, ["showPlatformName"] = true, ["language"] = language },
            ["items"] = new JsonArray
            {
                new JsonObject { ["productName"] = "Kontrat Menü", ["quantity"] = 1, ["unitPrice"] = 145.0m, ["lineTotal"] = 145.0m }
            }
        };
        if (own is not null)
            payload["waslaOrderNumber"] = own;
        if (shortCode is not null)
            payload["shortOrderCode"] = shortCode;
        return payload.ToJsonString();
    }
}
