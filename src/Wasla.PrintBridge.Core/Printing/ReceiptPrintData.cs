using System.Text;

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
