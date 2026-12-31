using System.Text;
using System.Numerics;
using SixLabors.Fonts;
using SixLabors.Fonts.Unicode;

namespace Wasla.PrintBridge.Printing.Imaging;

/// <summary>
/// The receipt's typeface: IBM Plex Sans (Latin, Turkish, Cyrillic) with IBM Plex Sans Arabic behind it, regular and
/// semibold. The four files are inside this library (SIL Open Font License, <c>Fonts/IBMPlex-OFL.txt</c>), so no font has to
/// be installed on the computer. SixLabors.Fonts reads them and joins Arabic letters and orders right-to-left text; it is
/// plain managed code, which a Windows Service may use. Instances are not shared between threads.
/// </summary>
internal sealed class ReceiptFonts
{
    private const char LeftToRightMark = '\u200E';
    private const char RightToLeftMark = '\u200F';

    /// <summary>Everything is shaped once in this size, whose unit is a thousandth of the font size, and scaled when painted.</summary>
    private const float UnitsPerEm = 1000f;

    // From the fonts' own metrics, the same for all four files' Latin letters (IBMPlexSans hhea table).
    private const float Ascent = 1.025f;
    private const float Descent = 0.275f;

    private static readonly Lazy<(Face Regular, Face SemiBold)> Faces = new(() => (Load("Regular"), Load("SemiBold")));

    private readonly Dictionary<(string Text, bool Bold, bool RightToLeft), ShapedText> _shaped = [];

    /// <summary>Whole dots above and below the baseline, as a browser rounds them.</summary>
    public static (int Above, int Below) Extent(int size) =>
        ((int)MathF.Round(size * Ascent, MidpointRounding.AwayFromZero), (int)MathF.Round(size * Descent, MidpointRounding.AwayFromZero));

    public ShapedText Shape(string text, bool bold, bool rightToLeft)
    {
        var key = (text, bold, rightToLeft);
        if (_shaped.TryGetValue(key, out var shaped))
            return shaped;

        // The printer and the app's preview may draw at the same moment, and the library does not promise that.
        lock (Faces)
            return _shaped[key] = (bold ? Faces.Value.SemiBold : Faces.Value.Regular).Shape(text, rightToLeft);
    }

    /// <summary>Whether one of the fonts has the character. Both weights have the same ones.</summary>
    public static bool Has(Rune rune)
    {
        lock (Faces)
            return Faces.Value.Regular.Has(new CodePoint(rune.Value));
    }

    private static Face Load(string weight)
    {
        var fonts = new FontCollection();
        FontFamily Add(string file)
        {
            var name = $"Wasla.PrintBridge.Fonts.{file}-{weight}.ttf";
            using var stream = typeof(ReceiptFonts).Assembly.GetManifestResourceStream(name)
                ?? throw new InvalidDataException($"Embedded font '{name}' is missing.");
            return fonts.Add(stream);
        }

        return new Face(Add("IBMPlexSans"), Add("IBMPlexSansArabic"));
    }

    private sealed class Face
    {
        private readonly Font _latin;
        private readonly Font _arabic;
        private readonly string _latinName;
        private readonly float _latinBaseline;
        private readonly float _arabicBaseline;
        private readonly float _space;
        private readonly float _markWidth;

        public Face(FontFamily latin, FontFamily arabic)
        {
            _latin = latin.CreateFont(UnitsPerEm);
            _arabic = arabic.CreateFont(UnitsPerEm);
            // The library keeps the first character a font lacks for its empty box and hides the box ever after when that one
            // is invisible, as the direction marks are. So each font meets a visible one first: a character of neither.
            foreach (var font in new[] { _latin, _arabic })
                Render("\u4E00", font, false);

            // The letter stands on the baseline. The library sets a line lower when the Latin font is used anywhere in it.
            var latinLetter = Render("H", _latin, false);
            _latinName = latinLetter.Fonts.Single();
            _latinBaseline = latinLetter.Outline.VerticalExtent().Bottom;
            _arabicBaseline = Render("H", _arabic, false).Outline.VerticalExtent().Bottom;
            _space = Render("n n", _latin, false).Width - Render("nn", _latin, false).Width;
            _markWidth = Render($"{LeftToRightMark}n", _latin, false).Width - Render("n", _latin, false).Width;
        }

        public ShapedText Shape(string text, bool rightToLeft)
        {
            var words = text.Trim(' ');
            if (words.Length == 0)
                return new ShapedText(new Outline(), 0, 0, 0, _space * text.Length);

            // The Arabic font leads whenever its letters are in the text: letters the library takes from the second font do not
            // join in the right place.
            var (outline, width, fonts) = Render(words, NeedsArabic(words) ? _arabic : _latin, rightToLeft);
            return new ShapedText(
                outline,
                width,
                fonts.Contains(_latinName) ? _latinBaseline : _arabicBaseline,
                _space * (text.Length - text.TrimStart(' ').Length),
                _space * (text.Length - text.TrimEnd(' ').Length));
        }

        /// <summary>
        /// The library orders mixed text by the direction of its first letter. Its two fixed directions are no choice: they
        /// turn every number of a right-to-left text around ("07:42" becomes "24:70"). Where the direction has to be the
        /// other one, a direction mark goes first; the library gives it a box of its own, which is taken out again.
        /// </summary>
        private (Outline Outline, float Width, HashSet<string> Fonts) Render(string text, Font font, bool rightToLeft)
        {
            var marked = ReceiptScripts.FirstLetterIsRightToLeft(text) is { } own && own != rightToLeft;
            if (marked)
                text = (rightToLeft ? RightToLeftMark : LeftToRightMark) + text;

            var options = new TextOptions(font)
            {
                Dpi = 72,
                FallbackFontFamilies = [(font == _latin ? _arabic : _latin).Family],
                HintingMode = HintingMode.None,
                KerningMode = KerningMode.Standard,
                ColorFontSupport = ColorFontSupport.None,
                TextDirection = TextDirection.Auto,
                WrappingLength = -1
            };
            var builder = new OutlineBuilder();
            TextRenderer.RenderTextTo(builder, text, options);
            var width = TextMeasurer.MeasureAdvance(text, options).Width;

            // The mark stands where the text starts, whatever the order the letters come in.
            if (marked)
                builder.Letters.Remove(rightToLeft ? builder.Letters.MaxBy(l => l.Left) : builder.Letters.MinBy(l => l.Left));
            return (
                Outline.Join(builder.Letters.Select(l => l.Outline), new Vector2(marked && !rightToLeft ? -_markWidth : 0, 0)),
                marked ? width - _markWidth : width,
                builder.Fonts);
        }

        public bool Has(CodePoint letter) => Has(_latin, letter) || Has(_arabic, letter);

        private bool NeedsArabic(string text)
        {
            foreach (var rune in text.EnumerateRunes())
            {
                var letter = new CodePoint(rune.Value);
                if (!Has(_latin, letter) && Has(_arabic, letter))
                    return true;
            }

            return false;
        }

        /// <summary>For a letter it does not have, the library answers with the font's empty box.</summary>
        private static bool Has(Font font, CodePoint letter) =>
            font.TryGetGlyphs(letter, out var glyphs) && glyphs.All(g => g.GlyphMetrics.GlyphType != GlyphType.Fallback);
    }

    /// <summary>Collects what the library draws. Its y axis points down already.</summary>
    private sealed class OutlineBuilder : IGlyphRenderer
    {
        public List<(float Left, Outline Outline)> Letters { get; } = [];

        public HashSet<string> Fonts { get; } = new(StringComparer.Ordinal);

        public void BeginText(in FontRectangle bounds)
        {
        }

        public void EndText()
        {
        }

        public bool BeginGlyph(in FontRectangle bounds, in GlyphRendererParameters parameters)
        {
            var outline = new Outline();
            Letters.Add((bounds.X, outline));
            Fonts.Add(parameters.Font);
            if (parameters.GlyphType != GlyphType.Fallback)
                return true;

            // A letter neither font has: a box, so the reader sees that something stood here.
            outline.AddBox(new Vector2(bounds.Left, bounds.Bottom), new Vector2(bounds.Right, bounds.Top), UnitsPerEm / 20);
            return false;
        }

        public void EndGlyph()
        {
        }

        public void BeginFigure()
        {
        }

        public void EndFigure() => Letters[^1].Outline.Close();

        public void MoveTo(Vector2 point) => Letters[^1].Outline.MoveTo(point);

        public void LineTo(Vector2 point) => Letters[^1].Outline.LineTo(point);

        public void QuadraticBezierTo(Vector2 secondControlPoint, Vector2 point) => Letters[^1].Outline.QuadraticTo(secondControlPoint, point);

        public void CubicBezierTo(Vector2 secondControlPoint, Vector2 thirdControlPoint, Vector2 point) =>
            Letters[^1].Outline.CubicTo(secondControlPoint, thirdControlPoint, point);

        public TextDecorations EnabledDecorations() => TextDecorations.None;

        public void SetDecoration(TextDecorations textDecorations, Vector2 start, Vector2 end, float thickness)
        {
        }
    }

    /// <summary>A text's shape and measures in thousandths of the font size.</summary>
    /// <param name="Width">Without the spaces at its ends.</param>
    /// <param name="Baseline">How far below the shape's origin the baseline is.</param>
    /// <param name="SpaceBefore">The width of the spaces the text starts with.</param>
    /// <param name="SpaceAfter">The width of the spaces it ends with.</param>
    internal sealed record ShapedText(Outline Outline, float Width, float Baseline, float SpaceBefore, float SpaceAfter)
    {
        public float WidthAt(int size) => Width * size / UnitsPerEm;

        public void Paint(ReceiptImage image, float left, float baseline, int size, bool thicker = false)
        {
            var scale = size / UnitsPerEm;
            Outline.Paint(image, new Vector2(left, baseline - Baseline * scale), scale, thicker);
        }
    }
}
