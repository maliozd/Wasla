using Wasla.PrintBridge.Printing;

namespace Wasla.PrintBridge.Tests;

/// <summary>
/// WAS-353: the server adds <c>shortOrderCode</c> to the receipt payload. It is printed only below the restaurant's own
/// number (WAS-358, <see cref="ReceiptWaslaOrderNumberTests"/>): the receipt of an order without one is the same text with
/// and without it.
/// </summary>
public sealed class ReceiptShortOrderCodeTests
{
    [Fact]
    public void WithoutAnOwnNumber_TheShortCodeChangesNothingOnTheReceipt()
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
