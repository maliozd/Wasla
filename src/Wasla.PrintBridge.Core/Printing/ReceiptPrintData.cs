using System.Buffers.Binary;
using System.Text;
using Wasla.PrintBridge.Printing.Imaging;

namespace Wasla.PrintBridge.Printing;

/// <summary>
/// The RAW bytes of one printed copy, for an order receipt and for the test print alike: the text as UTF-8, then what
/// brings the paper out of the printer. With automatic cutting on, one ESC/POS feed-and-partial-cut command; each copy is
/// a Windows job of its own, so each copy ends with exactly one cut. With it off, plain line ends that feed the last
/// printed line past the tear bar (<see cref="TearOffEmptyLines"/>).
/// </summary>
public static class ReceiptPrintData
{
    /// <summary>
    /// ESC/POS <c>GS V 66 n</c> with <c>n = 0</c>: feed the paper to the cutting position, then cut it partially (one point
    /// left uncut). The feed moves the last printed line past the cutter, so the cut never runs through text. Printers
    /// without an auto-cutter, or that do not understand ESC/POS, may print these bytes or ignore them, which is why the
    /// setting is off by default.
    /// </summary>
    public static ReadOnlySpan<byte> FeedAndPartialCut => [0x1D, 0x56, 0x42, 0x00];

    /// <summary>
    /// Empty lines after the last printed line when automatic cutting is off. No printer command feeds the paper then:
    /// only line ends advance it, and a receipt printer prints a line only when its line end arrives. On an HPRT TP80NB
    /// (WAS-28, 2026-12-07) three empty lines left the last two lines of a test print, and of an order receipt, behind the
    /// tear bar; with six, a test print's last line only just reached the tear bar; seven brought both out complete.
    /// </summary>
    public const int TearOffEmptyLines = 7;

    private const byte LineFeed = 0x0A;

    /// <summary>
    /// The most dot rows one picture command carries (16 mm). A receipt printer keeps what it received in a small memory, so
    /// a long receipt goes as several pictures one under the other; no paper is fed between them.
    /// </summary>
    public const int ImageBandHeight = 128;

    /// <summary>ESC/POS <c>ESC @</c>: back to the printer's own settings, so no margin or alignment of another program moves the picture.</summary>
    public static ReadOnlySpan<byte> Initialize => [0x1B, 0x40];

    /// <summary>
    /// One copy's RAW data for a receipt drawn as a picture (WAS-332): <see cref="Initialize"/>, the picture in bands of
    /// <see cref="ImageBandHeight"/> rows (<c>GS v 0</c>: bytes in a row, rows, then the rows, one bit for each dot), then the
    /// paper feed of a text receipt: <see cref="FeedAndPartialCut"/>, or <see cref="TearOffEmptyLines"/> line ends.
    /// </summary>
    public static byte[] Encode(ReceiptImage image, bool autoCut)
    {
        ArgumentNullException.ThrowIfNull(image);
        var data = new MemoryStream(image.BytesPerRow * image.Height + 1024);
        data.Write(Initialize);
        Span<byte> command = [0x1D, 0x76, 0x30, 0x00, 0, 0, 0, 0];
        for (var row = 0; row < image.Height; row += ImageBandHeight)
        {
            var rows = Math.Min(ImageBandHeight, image.Height - row);
            BinaryPrimitives.WriteUInt16LittleEndian(command[4..], checked((ushort)image.BytesPerRow));
            BinaryPrimitives.WriteUInt16LittleEndian(command[6..], (ushort)rows);
            data.Write(command);
            data.Write(image.Rows(row, rows));
        }

        if (autoCut)
        {
            data.Write(FeedAndPartialCut);
        }
        else
        {
            for (var line = 0; line < TearOffEmptyLines; line++)
                data.Write(Encoding.UTF8.GetBytes(Environment.NewLine));
        }

        return data.ToArray();
    }

    /// <summary>
    /// One copy's RAW data.
    /// <para>
    /// With <paramref name="autoCut"/> on: the text as UTF-8, then a line feed when the text does not already end one (the
    /// printer prints a line only when it is ended, and the cut command acts at the start of a line), then
    /// <see cref="FeedAndPartialCut"/>.
    /// </para>
    /// <para>
    /// With it off: the text, its last line ended with <see cref="Environment.NewLine"/> when it is open, then as many
    /// <see cref="Environment.NewLine"/> line ends as it takes for <see cref="TearOffEmptyLines"/> empty lines to follow the
    /// last printed line, as UTF-8 and with no printer command; these line ends feed the paper. Empty lines already at the
    /// end count, whether they end with CRLF or a bare LF, and so do lines of only spaces or tabs, which print nothing.
    /// Nothing is removed: when seven or more empty lines already follow the last printed line, the only thing added is
    /// the line end of an open last line (one of only spaces or tabs).
    /// </para>
    /// </summary>
    public static byte[] Encode(string text, bool autoCut)
    {
        ArgumentNullException.ThrowIfNull(text);
        return autoCut ? EncodeWithCut(text) : Encoding.UTF8.GetBytes(WithTearOffFeed(text));
    }

    private static byte[] EncodeWithCut(string text)
    {
        var receipt = Encoding.UTF8.GetBytes(text);
        var endLine = receipt.Length == 0 || receipt[^1] != LineFeed;
        var data = new byte[receipt.Length + (endLine ? 1 : 0) + FeedAndPartialCut.Length];
        receipt.CopyTo(data, 0);
        var offset = receipt.Length;
        if (endLine)
            data[offset++] = LineFeed;
        FeedAndPartialCut.CopyTo(data.AsSpan(offset));
        return data;
    }

    private static string WithTearOffFeed(string text)
    {
        // The last element is what follows the last line end: an open last line, or empty when the text ends with one.
        var lines = text.Split('\n');
        var lastLineOpen = lines[^1].Length > 0;
        var endedLines = lastLineOpen ? lines.Length : lines.Length - 1;

        var emptyLines = 0;
        while (emptyLines < endedLines && PrintsNothing(lines[endedLines - 1 - emptyLines]))
            emptyLines++;

        var lineEnds = (lastLineOpen ? 1 : 0) + Math.Max(0, TearOffEmptyLines - emptyLines);
        var fed = new StringBuilder(text, text.Length + lineEnds * Environment.NewLine.Length);
        for (var i = 0; i < lineEnds; i++)
            fed.Append(Environment.NewLine);
        return fed.ToString();
    }

    private static bool PrintsNothing(string line)
    {
        var content = line.EndsWith('\r') ? line.AsSpan(0, line.Length - 1) : line.AsSpan();
        return content.IndexOfAnyExcept(' ', '\t') < 0;
    }
}
