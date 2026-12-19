using System.Text;
using Wasla.PrintBridge.Printing;

namespace Wasla.PrintBridge.Tests;

/// <summary>
/// The RAW bytes of one copy, with automatic cutting off and on. Every test compares the whole RAW data with the bytes
/// expected, so one line end too many or too few fails it.
/// </summary>
public sealed class ReceiptPrintDataTests
{
    private const string CrLf = "\r\n";
    private static readonly byte[] FeedAndPartialCut = [0x1D, 0x56, 0x42, 0x00];

    private static string LineEnds(int count) => string.Concat(Enumerable.Repeat(CrLf, count));

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    // With the cut off: the last line ended, then seven empty lines after it (WAS-28, HPRT TP80NB).

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void Off_AfterAnEndedLastLine_AddsLineEndsUntilSevenEmptyLinesFollowIt(int emptyLines)
    {
        var text = "TOPLAM: 835,00" + CrLf + LineEnds(emptyLines);

        Assert.Equal(Utf8("TOPLAM: 835,00" + CrLf + LineEnds(7)), ReceiptPrintData.Encode(text, autoCut: false));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    public void Off_AfterMoreThanSevenEmptyLines_SendsTheTextAsItIs_RemovingNothing(int emptyLines)
    {
        var text = "TOPLAM: 835,00" + CrLf + LineEnds(emptyLines);

        Assert.Equal(Utf8(text), ReceiptPrintData.Encode(text, autoCut: false));
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public void Off_AfterSevenOrMoreEmptyLines_EndsOnlyAnOpenLastLineOfSpaces(int emptyLines)
    {
        var text = "TOPLAM: 835,00" + CrLf + LineEnds(emptyLines) + "  ";

        Assert.Equal(Utf8(text + CrLf), ReceiptPrintData.Encode(text, autoCut: false));
    }

    [Fact]
    public void Off_AfterAnOpenLastLine_EndsItThenAddsSevenEmptyLines()
    {
        const string text = "Wasla Print Bridge\r\nTest print\r\n07.12.2026 03:20";

        Assert.Equal(Utf8(text + CrLf + LineEnds(7)), ReceiptPrintData.Encode(text, autoCut: false));
    }

    [Theory]
    [InlineData("TOPLAM\n", "TOPLAM\n" + "\r\n\r\n\r\n\r\n\r\n\r\n\r\n")]
    [InlineData("TOPLAM\n\n\n", "TOPLAM\n\n\n" + "\r\n\r\n\r\n\r\n\r\n")]
    [InlineData("TOPLAM\r\n\n\r\n", "TOPLAM\r\n\n\r\n" + "\r\n\r\n\r\n\r\n\r\n")]
    [InlineData("Wasla Receipt\nInvalid payload.", "Wasla Receipt\nInvalid payload." + "\r\n\r\n\r\n\r\n\r\n\r\n\r\n\r\n")]
    public void Off_CountsABareLineFeedAsALineEnd_AndAddsOnlyCrLf(string text, string expected)
    {
        Assert.Equal(Utf8(expected), ReceiptPrintData.Encode(text, autoCut: false));
    }

    [Theory]
    [InlineData("TOPLAM\r\n   \r\n\t\r\n", "TOPLAM\r\n   \r\n\t\r\n" + "\r\n\r\n\r\n\r\n\r\n")]
    [InlineData("TOPLAM\r\n \t ", "TOPLAM\r\n \t " + "\r\n" + "\r\n\r\n\r\n\r\n\r\n\r\n")]
    public void Off_CountsALineOfOnlySpacesOrTabsAsEmpty_SinceItPrintsNothing(string text, string expected)
    {
        Assert.Equal(Utf8(expected), ReceiptPrintData.Encode(text, autoCut: false));
    }

    [Fact]
    public void Off_ALineWithTextAfterSpaces_IsTheLastPrintedLine()
    {
        const string text = "TOPLAM\r\n\r\n   x\r\n";

        Assert.Equal(Utf8(text + LineEnds(7)), ReceiptPrintData.Encode(text, autoCut: false));
    }

    [Theory]
    [InlineData("", "\r\n\r\n\r\n\r\n\r\n\r\n\r\n")]
    [InlineData("\r\n", "\r\n" + "\r\n\r\n\r\n\r\n\r\n\r\n")]
    [InlineData("\n\n", "\n\n" + "\r\n\r\n\r\n\r\n\r\n")]
    [InlineData("   ", "   " + "\r\n" + "\r\n\r\n\r\n\r\n\r\n\r\n")]
    public void Off_TextThatPrintsNothing_GetsSevenEmptyLinesInAll(string text, string expected)
    {
        Assert.Equal(Utf8(expected), ReceiptPrintData.Encode(text, autoCut: false));
    }

    [Fact]
    public void Off_IsTheUtf8Text_WithNoPrinterCommand()
    {
        const string text = "Sipariş: YS-ORDER-81806\r\nطلب\r\nИтого: 835,00\r\n";

        var data = ReceiptPrintData.Encode(text, autoCut: false);

        Assert.Equal(Utf8(text + LineEnds(7)), data);
        Assert.DoesNotContain(data, b => b < 0x20 && b is not (byte)'\r' and not (byte)'\n');
    }

    [Fact]
    public void Off_AFormattedReceipt_KeepsItsTextAndGetsFourMoreLineEnds_SevenEmptyLinesAfterItsFooter()
    {
        const string payload = """
            {"tenantDisplayName":"Print Test","platform":"Yemeksepeti","externalOrderCode":"YS-ORDER-44849","totalAmount":3070.0,
             "template":{"footerText":"Bizi tercih ettiğiniz için teşekkür ederiz.","showFooterMessage":true,"language":"tr"}}
            """;
        var receipt = new ReceiptFormatter().Format(payload);

        var data = ReceiptPrintData.Encode(receipt, autoCut: false);

        // The formatter ends a receipt with its last line and three empty lines; four more make seven.
        Assert.EndsWith("Bizi tercih ettiginiz icin tesekkur ederiz." + LineEnds(1 + 3), receipt, StringComparison.Ordinal);
        Assert.Equal(Utf8(receipt + LineEnds(4)), data);
    }

    [Fact]
    public void Off_AnInvalidPayloadReceipt_EndsItsOpenLastLineThenGetsSevenEmptyLines()
    {
        var receipt = new ReceiptFormatter().Format("not json");

        Assert.Equal(
            Utf8("Wasla Receipt\nInvalid payload." + CrLf + LineEnds(7)),
            ReceiptPrintData.Encode(receipt, autoCut: false));
    }

    // With the cut on: #189's bytes, and no tear-off line ends.

    [Theory]
    [InlineData("TOPLAM: 835,00\n")]
    [InlineData("TOPLAM: 835,00\r\n")]
    [InlineData("TOPLAM: 835,00\r\n\r\n\r\n\r\n")]
    public void On_AfterAnEndedLine_AppendsOnlyTheFeedAndPartialCut(string text)
    {
        var expected = Utf8(text).Concat(FeedAndPartialCut).ToArray();

        Assert.Equal(expected, ReceiptPrintData.Encode(text, autoCut: true));
    }

    [Theory]
    [InlineData("Wasla Print Bridge\r\nTest print\r\n07.12.2026 03:20")]
    [InlineData("")]
    public void On_AfterAnOpenLine_EndsThatLineFirst_SoItIsPrintedInFullBeforeTheCut(string text)
    {
        var expected = Utf8(text).Append((byte)0x0A).Concat(FeedAndPartialCut).ToArray();

        Assert.Equal(expected, ReceiptPrintData.Encode(text, autoCut: true));
    }

    [Fact]
    public void On_KeepsTheTextBytesUnchanged_AndCutsExactlyOnceAtTheEnd()
    {
        const string text = "Sipariş: YS-ORDER-31612\nNot: Porsiyon küçük olsun.\nTOPLAM: 1.009,90\n";

        var data = ReceiptPrintData.Encode(text, autoCut: true);

        Assert.Equal(Utf8(text).Concat(FeedAndPartialCut).ToArray(), data);
        Assert.Equal(1, CountCuts(data));
    }

    [Fact]
    public void TheCutCommand_IsEscPosFeedAndPartialCut()
    {
        // GS V 66 n, n = 0: feed to the cutting position, then cut with one point left uncut.
        Assert.Equal(FeedAndPartialCut, ReceiptPrintData.FeedAndPartialCut.ToArray());
    }

    internal static int CountCuts(byte[] data)
    {
        var count = 0;
        for (var i = 0; i + 1 < data.Length; i++)
        {
            if (data[i] == 0x1D && data[i + 1] == 0x56)
                count++;
        }

        return count;
    }
}
