using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Wasla.PrintBridge.Printing.Imaging;

/// <summary>
/// A text of the payload as the drawn receipt prints it: its printable lines, without what nobody sees. The pictures (emoji,
/// dingbats) neither font has are decoration in what a restaurant writes, its product names above all, and are left out
/// there: an empty box in their place says nothing. What a customer writes keeps every one of them, because a picture can be
/// the whole point of it ("Domates 🚫"). A letter of a script the fonts lack is no picture: it is printed as a box in both,
/// so nobody misses that something there could not be read.
/// </summary>
internal static partial class ReceiptText
{
    private static readonly HashSet<Rune> NoSigns = [.. "🚫⛔🛑✕✖✗✘❌❎🙅👎🔕🔇📵🚭🚯🚱🚳🚷".EnumerateRunes()];
    private static readonly HashSet<Rune> YesSigns = [.. "✅✔☑".EnumerateRunes()];

    /// <summary>
    /// The lines a customer wrote. The signs for "no" and "yes" are printed as the cross and the tick the fonts have; any
    /// other picture they lack becomes a box, so the kitchen sees that the note says more than the receipt can show.
    /// </summary>
    public static string Written(string? text) => string.Join('\n', ReceiptPayload.PrintableLines(WithSigns(Seen(text))));

    /// <summary>What a customer wrote, on one line.</summary>
    public static string WrittenOnOneLine(string? text) => string.Join(' ', ReceiptPayload.PrintableLines(WithSigns(Seen(text))));

    /// <summary>The lines of a restaurant's or platform's text, or an empty text. A line that held only pictures is gone.</summary>
    public static string Lines(string? text) => string.Join('\n', ReceiptPayload.PrintableLines(WithoutPictures(Seen(text))));

    public static string OneLine(string? text) => string.Join(' ', ReceiptPayload.PrintableLines(WithoutPictures(Seen(text))));

    /// <summary>A product's name. One of nothing but pictures keeps them, as boxes: a product is never without a name.</summary>
    public static string Product(string? name) =>
        Lines(name) is { Length: > 0 } printable ? printable : string.Join('\n', ReceiptPayload.PrintableLines(Seen(name)));

    /// <summary>
    /// Without the characters nobody sees, which would each be printed as a box: direction marks copied along with a phone
    /// number, soft hyphens, and what only changes an emoji (a joined second one or sign, a skin colour, a style, a key's frame).
    /// </summary>
    private static string Seen(string? text) => text is null ? string.Empty : Unseen().Replace(text, string.Empty);

    private static string WithSigns(string text)
    {
        var written = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
            written.Append(NoSigns.Contains(rune) ? "×" : YesSigns.Contains(rune) ? "✓" : rune.ToString());
        return written.ToString();
    }

    /// <summary>
    /// A picture goes with the space beside it: "Tavuk 🍗 Pilav" becomes "Tavuk Pilav" and "Afiyet olsun 🙏!" "Afiyet
    /// olsun!". Words it stood between stay apart, and brackets that held nothing else go too.
    /// </summary>
    private static string WithoutPictures(string text)
    {
        var kept = new StringBuilder(text.Length);
        var (leftOut, spaceAfter) = (false, false);
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsPicture(rune) && !ReceiptFonts.Has(rune))
            {
                (leftOut, spaceAfter) = (true, false);
                continue;
            }

            if (leftOut)
            {
                if (rune.Value is ' ' or '\t')
                {
                    spaceAfter = true;
                    continue;
                }

                while (kept.Length > 0 && kept[^1] is ' ' or '\t')
                    kept.Length--;
                var before = kept.Length > 0 ? CharUnicodeInfo.GetUnicodeCategory(kept[^1]) : UnicodeCategory.Control;
                var isAfterOpening = before is UnicodeCategory.OpenPunctuation or UnicodeCategory.InitialQuotePunctuation;
                var after = Rune.GetUnicodeCategory(rune);
                if (isAfterOpening && after is UnicodeCategory.ClosePunctuation or UnicodeCategory.FinalQuotePunctuation)
                {
                    kept.Length--;
                    spaceAfter = false;
                    continue;
                }

                var closes = after is UnicodeCategory.OtherPunctuation or UnicodeCategory.ClosePunctuation or UnicodeCategory.FinalQuotePunctuation;
                if (before != UnicodeCategory.Control && !isAfterOpening && (spaceAfter || !closes))
                    kept.Append(' ');
                leftOut = false;
            }

            kept.Append(rune.ToString());
        }

        return kept.ToString();
    }

    /// <summary>
    /// The blocks of arrows, symbols, dingbats and emoji. Not their numbers (➊), nor the units and abbreviations written as
    /// one character (㎏): those say something, so they keep their box.
    /// </summary>
    private static bool IsPicture(Rune rune) =>
        rune.Value is >= 0x2190 and <= 0x21FF or >= 0x2300 and <= 0x23FF or 0x24C2 or >= 0x25A0 and <= 0x27BF or >= 0x2900 and <= 0x297F
            or >= 0x2B00 and <= 0x2BFF or 0x3030 or 0x303D or 0x3297 or 0x3299 or >= 0x1F000 and <= 0x1FAFF
        && Rune.GetUnicodeCategory(rune) != UnicodeCategory.OtherNumber;

    [GeneratedRegex(@"\u200D(?:[\uD83C-\uD83E][\uDC00-\uDFFF]|[\u2190-\u2BFF])|\uD83C[\uDFFB-\uDFFF]|\uDB40[\uDC20-\uDC7F]|[\u00AD\u200B-\u200F\u202A-\u202E\u2060-\u2069\u20E3\uFE0E\uFE0F\uFEFF]")]
    private static partial Regex Unseen();
}
