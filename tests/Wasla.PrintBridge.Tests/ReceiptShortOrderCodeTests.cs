using Wasla.PrintBridge.Printing;

namespace Wasla.PrintBridge.Tests;

/// <summary>
/// WAS-353: the server adds <c>shortOrderCode</c> to the receipt payload. This formatter does not print it (WAS-358), so it
/// stands for every Print Bridge that does not know the property: the receipt is the same text with and without it.
/// </summary>
public sealed class ReceiptShortOrderCodeTests
{
    [Fact]
    public void AFormatterThatDoesNotKnowTheShortCode_PrintsTheSameReceiptWithTheNumber()
    {
        const string rest = "\"platform\":\"TrendyolYemek\",\"totalAmount\":145,\"items\":[{\"productName\":\"Ayran\",\"quantity\":1,\"lineTotal\":145}]}";
        var formatter = new ReceiptFormatter();

        var without = formatter.Format("{\"externalOrderCode\":\"1199521762\"," + rest);
        var with = formatter.Format("{\"externalOrderCode\":\"1199521762\",\"shortOrderCode\":\"047\"," + rest);

        Assert.Equal(without, with);
        Assert.Contains("1199521762", with, StringComparison.Ordinal);
        Assert.Contains("Ayran", with, StringComparison.Ordinal);
    }
}
