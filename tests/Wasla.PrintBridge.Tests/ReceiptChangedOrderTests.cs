using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Printing;
using Wasla.PrintBridge.Printing;

namespace Wasla.PrintBridge.Tests;

/// <summary>
/// WAS-375: the receipt of an order whose products were taken out after an earlier receipt says so before anything else,
/// names the time and lists what is gone. No template setting hides it, and a payload without it prints as before.
/// </summary>
public sealed class ReceiptChangedOrderTests
{
    private const string Order = """
        "tenantDisplayName":"Örnek Restoran","platform":"TrendyolYemek","externalOrderCode":"11900000482","receivedAtUtc":"2026-12-27T11:19:00Z","totalAmount":570,
         "items":[{"productName":"Lahmacun","quantity":2,"lineTotal":180},{"productName":"Ayran","quantity":2,"lineTotal":70}]
        """;

    private const string Changed = """
        "changed":{"changedAtUtc":"2026-12-27T11:33:00Z","removedItems":[{"productName":"Lahmacun","quantity":1},{"productName":"Künefe","quantity":1}]}
        """;

    [Fact]
    public void AChangedOrder_IsMarkedAtTheTop_AndListsWhatIsGone_AfterWhatIsLeft()
    {
        var lines = Lines($"{{{Order},{Changed}}}");

        Assert.Equal(
            ["################################", "######  DEĞİŞEN SİPARİŞ  #######", "################################"],
            lines.Take(3));
        Assert.Contains("Örnek Restoran", lines[3], StringComparison.Ordinal);
        Assert.Contains(lines, l => l.StartsWith("Değişti: 27.12.2026", StringComparison.Ordinal));
        var left = Array.IndexOf(lines, "2x Ayran");
        var gone = Array.IndexOf(lines, "SİPARİŞTEN ÇIKARILDI:");
        Assert.True(left >= 0 && gone > left);
        Assert.Equal(["1x Lahmacun", "1x Künefe"], lines.Skip(gone + 1).Take(2));
        Assert.All(lines, l => Assert.True(l.Length <= 32, l));
    }

    [Fact]
    public void NoTemplateSettingHidesIt()
    {
        const string template = """
            "template":{"showRestaurantName":false,"showPlatformName":false,"showReceivedTime":false,"showProductNotes":false,"showProductOptions":false,"showSubtotal":false,"showFooterMessage":false}
            """;

        var lines = Lines($"{{{Order},{Changed},{template}}}");

        Assert.Equal("######  DEĞİŞEN SİPARİŞ  #######", lines[1]);
        Assert.Contains("1x Künefe", lines);
    }

    [Fact]
    public void AnOrderThatDidNotChange_PrintsWithoutIt()
    {
        var text = string.Join('\n', Lines($"{{{Order}}}"));

        Assert.DoesNotContain("####", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ÇIKARILDI", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ReceiptLanguageCodes.Turkish)]
    [InlineData(ReceiptLanguageCodes.English)]
    [InlineData(ReceiptLanguageCodes.Arabic)]
    [InlineData(ReceiptLanguageCodes.Russian)]
    public void EveryReceiptLanguage_HasItsOwnWords_ThatFitThePaper(string language)
    {
        foreach (var key in new[] { ReceiptLabelLocalizer.ChangedOrder, ReceiptLabelLocalizer.ChangedAt, ReceiptLabelLocalizer.TakenOut })
        {
            var label = ReceiptLabelLocalizer.GetLabel(language, key);
            Assert.NotEqual(key, label);
            Assert.True(label.Length <= 28, label);
        }

        Assert.All(ReceiptPreOrderBlock.Band(ReceiptLabelLocalizer.GetLabel(language, ReceiptLabelLocalizer.ChangedOrder)), l => Assert.Equal(32, l.Length));
    }

    private static string[] Lines(string payload) =>
        new ReceiptFormatter().Format(payload, normalizeTurkishChars: false).ReplaceLineEndings("\n").Split('\n');
}
