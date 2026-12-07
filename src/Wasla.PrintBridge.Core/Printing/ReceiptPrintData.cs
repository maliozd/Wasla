using System.Text;

namespace Wasla.PrintBridge.Printing;

/// <summary>
/// The RAW bytes of one printed copy: the receipt text as UTF-8, as before, and with automatic cutting on, one ESC/POS
/// feed-and-partial-cut command after it. Each copy is a Windows job of its own, so each copy ends with exactly one cut.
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

    private const byte LineFeed = 0x0A;

    /// <summary>
    /// With <paramref name="autoCut"/> off, exactly <c>Encoding.UTF8.GetBytes(text)</c>. With it on, the same bytes, then a
    /// line feed when the text does not already end one (the printer prints a line only when it is ended, and the cut
    /// command acts at the start of a line), then <see cref="FeedAndPartialCut"/>.
    /// </summary>
    public static byte[] Encode(string text, bool autoCut)
    {
        ArgumentNullException.ThrowIfNull(text);
        var receipt = Encoding.UTF8.GetBytes(text);
        if (!autoCut)
            return receipt;

        var endLine = receipt.Length == 0 || receipt[^1] != LineFeed;
        var data = new byte[receipt.Length + (endLine ? 1 : 0) + FeedAndPartialCut.Length];
        receipt.CopyTo(data, 0);
        var offset = receipt.Length;
        if (endLine)
            data[offset++] = LineFeed;
        FeedAndPartialCut.CopyTo(data.AsSpan(offset));
        return data;
    }
}
