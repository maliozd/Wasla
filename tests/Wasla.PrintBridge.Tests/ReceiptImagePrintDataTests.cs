using Wasla.PrintBridge.Printing;
using Wasla.PrintBridge.Printing.Imaging;

namespace Wasla.PrintBridge.Tests;

/// <summary>
/// The bytes of a receipt sent as a picture (WAS-332), read back the way a printer reads them. This shows what is sent, not
/// what comes out on paper.
/// </summary>
public sealed class ReceiptImagePrintDataTests
{
    [Theory]
    [InlineData(576, 1)]
    [InlineData(576, 128)]
    [InlineData(576, 129)]
    [InlineData(384, 1000)]
    public void ThePicture_GoesInBandsThatJoinToItAgain(int width, int height)
    {
        var image = Pattern(width, height);

        var (picture, bands, tail) = Read(ReceiptPrintData.Encode(image, autoCut: true));

        Assert.True(image.Rows(0, height).SequenceEqual(picture));
        Assert.All(bands, band => Assert.InRange(band, 1, ReceiptPrintData.ImageBandHeight));
        Assert.Equal((height + 127) / 128, bands.Count);
        // The same feed and one cut a text receipt ends with.
        Assert.Equal(ReceiptPrintData.FeedAndPartialCut.ToArray(), tail);
    }

    [Fact]
    public void WithoutAutoCut_ThePaperIsFedPastTheTearBar_AsForText()
    {
        var (_, _, tail) = Read(ReceiptPrintData.Encode(Pattern(384, 200), autoCut: false));

        Assert.Equal(string.Concat(Enumerable.Repeat("\r\n", ReceiptPrintData.TearOffEmptyLines)), System.Text.Encoding.ASCII.GetString(tail));
    }

    [Fact]
    public void AWholeReceipt_ReachesThePrinterDotByDot()
    {
        var image = ReceiptImageTests.Draw(ReceiptImageTests.Stored("everything.80mm"), ReceiptPaper.Mm80);

        var (picture, _, _) = Read(ReceiptPrintData.Encode(image, autoCut: true));

        Assert.True(image.Rows(0, image.Height).SequenceEqual(picture));
    }

    private static ReceiptImage Pattern(int width, int height)
    {
        var image = new ReceiptImage(width, height);
        for (var y = 0; y < height; y++)
        {
            for (var x = y % 7; x < width; x += 7)
                image.Blacken(x, y);
        }

        return image;
    }

    /// <summary>The picture's rows, the height of each band, and what follows the last one.</summary>
    internal static (byte[] Picture, List<int> Bands, byte[] Tail) Read(byte[] data)
    {
        Assert.Equal([0x1B, 0x40], data[..2]);
        var picture = new List<byte>();
        var bands = new List<int>();
        var at = 2;
        while (at + 8 <= data.Length && data[at] == 0x1D && data[at + 1] == 0x76)
        {
            Assert.Equal([0x30, 0x00], data[(at + 2)..(at + 4)]);
            var bytes = (data[at + 4] | (data[at + 5] << 8)) * (data[at + 6] | (data[at + 7] << 8));
            bands.Add(data[at + 6] | (data[at + 7] << 8));
            picture.AddRange(data[(at + 8)..(at + 8 + bytes)]);
            at += 8 + bytes;
        }

        return ([.. picture], bands, data[at..]);
    }
}
