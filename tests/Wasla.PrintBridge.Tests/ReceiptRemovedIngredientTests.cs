using Wasla.PrintBridge.Printing;

namespace Wasla.PrintBridge.Tests;

/// <summary>WAS-352: a removed ingredient is printed with a minus, on its own line like every option; its name is unchanged.</summary>
public sealed class ReceiptRemovedIngredientTests
{
    private const string Payload = """
        {"platform":"TrendyolYemek","externalOrderCode":"1575440960","totalAmount":275,
         "items":[{"productName":"Tavuk Burger","quantity":1,"lineTotal":275,"options":[
           {"name":"Cheddar","price":25},{"name":"Soğan (çıkarıldı)","price":0},{"name":"Menü > Turşu (çıkarıldı)","price":0},{"name":"Kola","price":0}]}]}
        """;

    [Theory]
    [InlineData(true, "  +  Cheddar (25.00)|  -  Sogan (cikarildi)|  -  Menu > Tursu (cikarildi)|  +  Kola")]
    [InlineData(false, "  +  Cheddar (25.00)|  -  Soğan (çıkarıldı)|  -  Menü > Turşu (çıkarıldı)|  +  Kola")]
    public void Format_RemovedIngredient_HasAMinus(bool normalizeTurkishChars, string expected)
    {
        var lines = new ReceiptFormatter().Format(Payload, normalizeTurkishChars).ReplaceLineEndings("\n").Split('\n');

        Assert.Equal(expected.Split('|'), lines.Where(l => l.StartsWith("  +", StringComparison.Ordinal) || l.StartsWith("  -", StringComparison.Ordinal)));
    }
}
