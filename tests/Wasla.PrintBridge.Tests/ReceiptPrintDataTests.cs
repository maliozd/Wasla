using System.Text;
using Wasla.PrintBridge.Printing;

namespace Wasla.PrintBridge.Tests;

/// <summary>The RAW bytes of one copy, with automatic cutting off and on.</summary>
public sealed class ReceiptPrintDataTests
{
    private static readonly byte[] FeedAndPartialCut = [0x1D, 0x56, 0x42, 0x00];

    [Theory]
    [InlineData("Wasla Print Bridge\nTest print\n07.12.2026 03:20")]
    [InlineData("Sipariş: YS-ORDER-81806\nMüşteri: Gülşen Avcı\nTOPLAM: 835,00\n")]
    [InlineData("طلب\r\nИтого\r\n")]
    [InlineData("")]
    public void Off_IsExactlyTheUtf8TextAsBefore(string text)
    {
        Assert.Equal(Encoding.UTF8.GetBytes(text), ReceiptPrintData.Encode(text, autoCut: false));
    }

    [Theory]
    [InlineData("TOPLAM: 835,00\n")]
    [InlineData("TOPLAM: 835,00\r\n")]
    public void On_AfterAnEndedLine_AppendsOnlyTheFeedAndPartialCut(string text)
    {
        var expected = Encoding.UTF8.GetBytes(text).Concat(FeedAndPartialCut).ToArray();

        Assert.Equal(expected, ReceiptPrintData.Encode(text, autoCut: true));
    }

    [Fact]
    public void On_AfterAnOpenLine_EndsThatLineFirst_SoItIsPrintedInFullBeforeTheCut()
    {
        const string text = "Wasla Print Bridge\r\nTest print\r\n07.12.2026 03:20";
        var expected = Encoding.UTF8.GetBytes(text).Append((byte)0x0A).Concat(FeedAndPartialCut).ToArray();

        Assert.Equal(expected, ReceiptPrintData.Encode(text, autoCut: true));
    }

    [Fact]
    public void On_KeepsTheTextBytesUnchanged_AndCutsExactlyOnceAtTheEnd()
    {
        const string text = "Sipariş: YS-ORDER-31612\nNot: Porsiyon küçük olsun.\nTOPLAM: 1.009,90\n";
        var textBytes = Encoding.UTF8.GetBytes(text);

        var data = ReceiptPrintData.Encode(text, autoCut: true);

        Assert.Equal(textBytes, data.Take(textBytes.Length));
        Assert.Equal(FeedAndPartialCut, data.Skip(data.Length - FeedAndPartialCut.Length));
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
