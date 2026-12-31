using System.Globalization;

namespace Wasla.PrintBridge.Printing.Imaging;

/// <summary>How a text is set. Sizes and line heights are in dots.</summary>
internal readonly record struct TextStyle(int Size, int LineHeight, bool Bold = false);

internal enum PieceDirection
{
    /// <summary>The receipt language's own direction: a label.</summary>
    Receipt,

    LeftToRight,

    /// <summary>What the text's first letter says: a name or a note, whatever the receipt's language is.</summary>
    OwnText
}

/// <summary>A piece of text with one style and one direction. It never mixes with its neighbours' direction.</summary>
internal readonly record struct TextPiece(string Text, TextStyle Style, PieceDirection Direction = PieceDirection.OwnText);

/// <summary>What gives way when a product's name and its amount do not fit beside each other.</summary>
internal enum ProductNameRoom
{
    /// <summary>The name wraps beside the amount, inside a word if it has to.</summary>
    BesideTheAmount,

    /// <summary>The same as long as every word stays whole. Otherwise the name has the line to itself.</summary>
    BesideTheAmountInWholeWords,

    /// <summary>The name has the line to itself; the amount stands at the end of its last line, or under it.</summary>
    TheWholeLine
}

/// <summary>
/// Sets text on a receipt of one width, from the top down, and paints it at the end, when the height is known. Positions
/// are counted from the side where the language starts; an Arabic page is the mirror image. Margins between two blocks do
/// not add up, the larger one counts, as in the approved drawing's style sheet.
/// </summary>
/// <param name="thickerText">Every stroke of a text is one dot thicker. The text takes the same room, and the logo and lines do not change.</param>
internal sealed class ReceiptPage(int width, bool rightToLeft, bool thickerText = false)
{
    private const int MaxBalancedLines = 6;

    /// <summary>More letters than a usual word has, and than most lines hold.</summary>
    private const int MeasuredAtOnce = 64;

    private readonly ReceiptFonts _fonts = new();
    private readonly List<Action<ReceiptImage>> _paint = [];
    private float _y;
    private int _gap;

    public int Width => width;

    /// <summary>
    /// Centred lines are evened out only as far as no word breaks for it. Off for the text size Normal, which stays as the
    /// owner approved it, dot for dot.
    /// </summary>
    public bool KeepsCenteredWordsWhole { get; init; }

    /// <summary>Keeps at least this much paper free before what comes next.</summary>
    public void Gap(int dots) => _gap = Math.Max(_gap, dots);

    /// <summary>Paper that no margin takes back.</summary>
    public void Space(int dots)
    {
        TakeGap();
        _y += dots;
    }

    public ReceiptImage ToImage()
    {
        TakeGap();
        var image = new ReceiptImage(width, Math.Max(1, (int)MathF.Ceiling(_y)));
        foreach (var paint in _paint)
            paint(image);
        return image;
    }

    public void Logo()
    {
        TakeGap();
        var top = _y;
        _paint.Add(image => ReceiptLogo.Paint(image, (width - ReceiptLogo.Width) / 2f, top));
        _y += ReceiptLogo.Height;
    }

    /// <summary>A thin line of dashes from <paramref name="inset"/> to the same distance from the other side.</summary>
    public void Dashes(int inset = 0)
    {
        TakeGap();
        var top = (int)_y;
        _paint.Add(image =>
        {
            for (var x = 0; x < width - 2 * inset; x++)
            {
                if (x % 12 is 0 or 1 or 10 or 11)
                    image.BlackenRectangle(inset + x, top, 1, 2);
            }
        });
        _y += 2;
    }

    /// <summary>What <paramref name="content"/> sets, inside a frame.</summary>
    public void Frame(int border, int paddingTop, int paddingBottom, Action content)
    {
        TakeGap();
        var top = (int)_y;
        _y += border + paddingTop;
        content();
        TakeGap();
        _y += paddingBottom + border;
        var bottom = (int)_y;
        _paint.Add(image =>
        {
            image.BlackenRectangle(0, top, width, border);
            image.BlackenRectangle(0, bottom - border, width, border);
            image.BlackenRectangle(0, top, border, bottom - top);
            image.BlackenRectangle(width - border, top, border, bottom - top);
        });
    }

    /// <summary>Text that starts at <paramref name="indent"/> and wraps before <paramref name="endIndent"/>.</summary>
    public void Text(int indent, int endIndent, params TextPiece[] pieces) =>
        Place(Set(pieces, width - indent - endIndent), indent);

    /// <summary>Centred text of at most <paramref name="maxWidth"/>, its lines about equally long.</summary>
    public void Centered(int maxWidth, params TextPiece[] pieces)
    {
        var available = Math.Min(width, maxWidth);
        var block = Set(pieces, available);
        if (block.Lines.Count is > 1 and <= MaxBalancedLines)
        {
            var narrow = KeepsCenteredWordsWhole ? Math.Min((int)MathF.Ceiling(WidestWord(pieces)), available) - 1 : 0;
            var wide = available;
            while (narrow + 1 < wide)
            {
                var middle = (narrow + wide) / 2;
                if (Set(pieces, middle).Lines.Count > block.Lines.Count)
                    narrow = middle;
                else
                    wide = middle;
            }

            block = Set(pieces, wide);
        }

        TakeGap();
        foreach (var line in block.Lines)
            PlaceLine(line, (width - line.Width) / 2f);
    }

    /// <summary>
    /// Two texts on one line, at its two ends and on one baseline. When they do not fit beside each other, the second goes
    /// under the first or, with <paramref name="wrapFirst"/>, the first wraps beside it as long as none of its words has to
    /// be broken for that. Nothing is ever cut.
    /// </summary>
    /// <param name="between">The least room between the two when they stand beside each other.</param>
    public void Row(TextPiece[] first, TextPiece[] second, int between, bool wrapFirst = false)
    {
        var end = Set(second, width);
        var available = width - end.Width - between;
        var start = Set(first, wrapFirst && WidestWord(first) <= available ? available : width);
        if (start.Lines.Count == 0 || end.Lines.Count == 0 || end.Lines.Count > 1 || start.Width > available)
        {
            Place(start, 0);
            Place(end, 0, atEnd: wrapFirst || (start.Lines.Count == 0 && end.Lines.Count == 1));
            return;
        }

        PlaceBeside(onOneBaseline: true, (start, 0), (end, width - end.Width));
    }

    /// <summary>A product: its quantity, its name and its amount in three columns, the name wrapping in its own.</summary>
    public void Product(TextPiece quantity, int quantityWidth, TextPiece name, TextPiece? amount, int beforeAmount, ProductNameRoom room)
    {
        const int between = 8;
        var count = Set([quantity], width);
        var price = Set(amount is { } piece ? [piece] : [], width);
        // An amount as wide as the name's column leaves no room for a name: it stands alone under it then.
        var nameWidth = width - quantityWidth - between - (price.Width > 0 ? price.Width + beforeAmount : beforeAmount);
        var beside = nameWidth >= width / 4f;
        var wholeLine = price.Lines.Count == 1 && room switch
        {
            ProductNameRoom.TheWholeLine => true,
            ProductNameRoom.BesideTheAmountInWholeWords => beside && WidestWord([name]) > nameWidth,
            _ => false
        };
        var text = Set([name], beside && !wholeLine ? nameWidth : width - quantityWidth - between);
        if (beside && !wholeLine)
        {
            PlaceBeside(onOneBaseline: false, (count, 0), (text, quantityWidth + between), (price, width - price.Width));
            return;
        }

        PlaceBeside(onOneBaseline: false, (count, 0), (text, quantityWidth + between));
        if (wholeLine && text.Lines.Count > 0 && quantityWidth + between + text.Lines[^1].Width + beforeAmount + price.Width <= width)
            PlaceOnLastLine(text.Lines[^1], price.Lines[0]);
        else
            Place(price, 0, atEnd: true);
    }

    /// <summary>A sign or a label with its text beside it in a column of its own.</summary>
    public void Hanging(int indent, int textIndent, TextPiece sign, params TextPiece[] text) =>
        PlaceBeside(onOneBaseline: true, (Set([sign], width), indent), (Set(text, width - textIndent), textIndent));

    public float WidthOf(TextPiece piece) => Set([piece], int.MaxValue).Width;

    private float WidestWord(IEnumerable<TextPiece> pieces) =>
        pieces.SelectMany(piece => Words(piece.Text).Select(word => WidthOf(piece with { Text = word }))).DefaultIfEmpty(0).Max();

    private void TakeGap()
    {
        _y += _gap;
        _gap = 0;
    }

    private void Place(SetText block, float indent, bool atEnd = false)
    {
        if (block.Lines.Count == 0)
            return;

        TakeGap();
        foreach (var line in block.Lines)
            PlaceLine(line, atEnd ? width - line.Width : indent);
    }

    /// <summary>Sets <paramref name="line"/> at the end of the line that was set last, on its baseline.</summary>
    private void PlaceOnLastLine(TextLine last, TextLine line)
    {
        var bottom = _y;
        _y = bottom - last.Below - line.Above;
        PlaceLine(line, width - line.Width);
        _y = Math.Max(bottom, _y);
    }

    /// <summary>Sets blocks side by side, with their first lines on one baseline or with their tops at one height.</summary>
    private void PlaceBeside(bool onOneBaseline, params (SetText Block, float Indent)[] blocks)
    {
        var filled = blocks.Where(b => b.Block.Lines.Count > 0).ToArray();
        if (filled.Length == 0)
            return;

        TakeGap();
        var top = _y;
        var above = filled.Max(b => b.Block.Lines[0].Above);
        var bottom = top;
        foreach (var (block, indent) in filled)
        {
            _y = onOneBaseline ? top + above - block.Lines[0].Above : top;
            foreach (var line in block.Lines)
                PlaceLine(line, indent);
            bottom = Math.Max(bottom, _y);
        }

        _y = bottom;
    }

    private void PlaceLine(TextLine line, float indent)
    {
        var baseline = _y + line.Above;
        var x = indent;
        foreach (var part in line.Parts)
        {
            x += part.Before;
            var left = rightToLeft ? width - x - part.Width : x;
            _paint.Add(image => part.Shape.Paint(image, left, baseline, part.Size, thickerText));
            x += part.Width + part.After;
        }

        _y += line.Above + line.Below;
    }

    /// <summary>
    /// Breaks the pieces into lines: at spaces, after a hyphen or slash inside a word, at the text's own line ends, and
    /// inside a word only when it is wider than a whole line.
    /// </summary>
    private SetText Set(IReadOnlyList<TextPiece> pieces, float available)
    {
        var lines = new List<TextLine>();
        var current = new List<Run>();
        void EndLine()
        {
            if (Measure(current) is { Parts.Count: > 0 } line)
                lines.Add(line);
            current = [];
        }

        for (var index = 0; index < pieces.Count; index++)
        {
            var piece = pieces[index];
            var direction = Reads(piece);
            var paragraphs = piece.Text.Split('\n');
            for (var paragraph = 0; paragraph < paragraphs.Length; paragraph++)
            {
                if (paragraph > 0)
                    EndLine();

                foreach (var word in Words(paragraphs[paragraph]))
                {
                    var rest = word;
                    while (rest.Length > 0)
                    {
                        bool Fits(string part) => Measure([new Run(index, part, piece.Style, direction)]).Width <= available;

                        var measured = MeasuredPart(rest, Fits);
                        var longer = With(current, new Run(index, measured, piece.Style, direction));
                        if (Measure(longer).Width <= available)
                        {
                            current = longer;
                            break;
                        }

                        if (current.Any(run => !string.IsNullOrWhiteSpace(run.Text)))
                        {
                            EndLine();
                            rest = rest.TrimStart(' ');
                            continue;
                        }

                        var fits = FittingPart(measured, Fits);
                        current = [new Run(index, rest[..fits], piece.Style, direction)];
                        EndLine();
                        rest = rest[fits..];
                    }
                }
            }
        }

        EndLine();
        return new SetText(lines, lines.Count == 0 ? 0 : lines.Max(l => l.Width));
    }

    private static List<Run> With(List<Run> line, Run added)
    {
        var longer = new List<Run>(line);
        if (longer.Count > 0 && longer[^1].Piece == added.Piece)
            longer[^1] = longer[^1] with { Text = longer[^1].Text + added.Text };
        else
            longer.Add(added);
        return longer;
    }

    /// <summary>
    /// The word itself, or a start of it that is already wider than the line: enough to see that the word does not fit and
    /// where it breaks. A word of thousands of letters (a note without a space) is not shaped whole for every line it fills.
    /// </summary>
    private static string MeasuredPart(string word, Func<string, bool> fits)
    {
        var length = 0;
        for (var wanted = MeasuredAtOnce; ; wanted *= 2)
        {
            while (length < wanted && length < word.Length)
                length += StringInfo.GetNextTextElementLength(word, length);
            if (length == word.Length || !fits(word[..length]))
                return word[..length];
        }
    }

    /// <summary>The length of the longest start of a word that fits, at least one character as people see it.</summary>
    private static int FittingPart(string word, Func<string, bool> fits)
    {
        var ends = StringInfo.ParseCombiningCharacters(word).Skip(1).Append(word.Length).ToArray();
        var (low, high) = (0, ends.Length - 1);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (fits(word[..ends[middle]]))
                low = middle;
            else
                high = middle - 1;
        }

        return ends[low];
    }

    private static IEnumerable<string> Words(string text)
    {
        var start = 0;
        for (var i = 1; i < text.Length; i++)
        {
            var previous = text[i - 1];
            if ((previous == ' ' && text[i] != ' ')
                || (previous is '-' or '/' && i > 1 && text[i - 2] != ' ' && char.IsLetter(text[i])))
            {
                yield return text[start..i];
                start = i;
            }
        }

        if (start < text.Length)
            yield return text[start..];
    }

    /// <summary>The spaces at a line's two ends take no room.</summary>
    private TextLine Measure(List<Run> runs)
    {
        var parts = new List<LinePart>();
        var (above, below) = (0, 0);
        for (var i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            var shape = _fonts.Shape(run.Text, run.Style.Bold, run.RightToLeft);
            if (shape.Width == 0 && parts.Count == 0)
                continue;

            var scale = run.Style.Size / 1000f;
            parts.Add(new LinePart(shape, run.Style.Size, parts.Count == 0 ? 0 : shape.SpaceBefore * scale, shape.WidthAt(run.Style.Size), shape.SpaceAfter * scale));
            var (runAbove, runBelow) = Leading(run.Style);
            (above, below) = (Math.Max(above, runAbove), Math.Max(below, runBelow));
        }

        while (parts.Count > 0 && parts[^1].Width == 0)
            parts.RemoveAt(parts.Count - 1);
        if (parts.Count > 0)
            parts[^1] = parts[^1] with { After = 0 };

        return new TextLine(parts, parts.Sum(p => p.Before + p.Width + p.After), above, below);
    }

    /// <summary>How far a line reaches above and below its baseline: the letters' own room, the rest shared out around it.</summary>
    private static (int Above, int Below) Leading(TextStyle style)
    {
        var (above, below) = ReceiptFonts.Extent(style.Size);
        var extra = (int)MathF.Floor((style.LineHeight - above - below) / 2f);
        return (above + extra, style.LineHeight - above - extra);
    }

    private bool Reads(TextPiece piece) => piece.Direction switch
    {
        PieceDirection.Receipt => rightToLeft,
        PieceDirection.LeftToRight => false,
        _ => ReceiptScripts.FirstLetterIsRightToLeft(piece.Text) == true
    };

    private readonly record struct Run(int Piece, string Text, TextStyle Style, bool RightToLeft);

    private sealed record LinePart(ReceiptFonts.ShapedText Shape, int Size, float Before, float Width, float After);

    private sealed record TextLine(List<LinePart> Parts, float Width, int Above, int Below);

    private sealed record SetText(IReadOnlyList<TextLine> Lines, float Width);
}
