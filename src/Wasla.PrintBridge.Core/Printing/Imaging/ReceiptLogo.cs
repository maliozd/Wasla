using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Wasla.PrintBridge.Printing.Imaging;

/// <summary>
/// The Wasla logo for the receipt (WAS-80), read from the product's one logo file (Wasla.Web's <c>wasla-logo.svg</c>, linked
/// into this library) and painted black whatever its colours are. It reads what that file uses: a <c>viewBox</c>,
/// <c>translate</c> transforms and absolute M, L, C and Z commands.
/// </summary>
internal static partial class ReceiptLogo
{
    /// <summary>The approved size, 4.25 by about 11 mm (owner, 2026-12-31).</summary>
    public const int Height = 34;
    public const int Width = 90;

    private const string ResourceName = "Wasla.PrintBridge.Core.Brand.wasla-logo.svg";

    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";
    private static readonly Lazy<(Outline Outline, Vector2 Origin, float Height)> Shape = new(Load);

    public static void Paint(ReceiptImage image, float left, float top)
    {
        var (outline, origin, height) = Shape.Value;
        var scale = Height / height;
        outline.Paint(image, new Vector2(left, top) - origin * scale, scale);
    }

    private static (Outline, Vector2, float) Load()
    {
        using var stream = typeof(ReceiptLogo).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException($"Embedded resource '{ResourceName}' is missing.");
        var root = XDocument.Load(stream).Root ?? throw new InvalidDataException("The logo SVG is empty.");
        var box = Numbers((string?)root.Attribute("viewBox"));

        var outline = new Outline();
        foreach (var path in root.Descendants(Svg + "path"))
        {
            var offset = Vector2.Zero;
            foreach (var transform in path.AncestorsAndSelf().Select(e => (string?)e.Attribute("transform")).OfType<string>())
            {
                var translate = Numbers(transform);
                offset += new Vector2(translate[0], translate[1]);
            }

            foreach (Match command in Command().Matches((string?)path.Attribute("d") ?? string.Empty))
            {
                var numbers = Numbers(command.Groups[2].Value);
                Vector2 Point(int index) => new Vector2(numbers[index * 2], numbers[index * 2 + 1]) + offset;
                switch (command.Groups[1].Value)
                {
                    case "M":
                        outline.MoveTo(Point(0));
                        break;
                    case "L":
                        outline.LineTo(Point(0));
                        break;
                    case "C":
                        outline.CubicTo(Point(0), Point(1), Point(2));
                        break;
                    case "Z":
                        outline.Close();
                        break;
                    default:
                        throw new InvalidDataException($"The logo SVG uses the path command '{command.Groups[1].Value}'.");
                }
            }
        }

        return (outline, new Vector2(box[0], box[1]), box[3]);
    }

    private static float[] Numbers(string? text) =>
        Number().Matches(text ?? string.Empty).Select(m => float.Parse(m.Value, CultureInfo.InvariantCulture)).ToArray();

    [GeneratedRegex(@"([A-Za-z])([^A-Za-z]*)")]
    private static partial Regex Command();

    [GeneratedRegex(@"-?\d+(?:\.\d+)?")]
    private static partial Regex Number();
}
