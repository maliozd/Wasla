using System.Text;
using Wasla.PrintBridge.UI;
using static Wasla.PrintBridge.Tests.WebShell.WebShellTestSupport;

namespace Wasla.PrintBridge.Tests;

/// <summary>
/// Print Bridge ships the canonical Wasla logo owned by Wasla.Web (linked, not copied): the same bytes go to
/// shell-ui for the WebView2 page and into the assembly for the window icon, and the geometry is read exactly as
/// the SVG defines it.
/// </summary>
public sealed class WaslaLogoTests
{
    [Fact]
    public void ShippedLogo_IsTheCanonicalWebAsset()
    {
        var canonical = File.ReadAllBytes(Path.Combine(
            FindRepositoryRoot(), "src", "Wasla.Web", "wwwroot", "images", "brand", "wasla-logo.svg"));

        using var resource = typeof(WaslaLogoShape).Assembly.GetManifestResourceStream(WaslaLogoShape.ResourceName);
        Assert.NotNull(resource);
        using var embedded = new MemoryStream();
        resource.CopyTo(embedded);

        Assert.Equal(canonical, embedded.ToArray());
        Assert.Equal(canonical, File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "shell-ui", "wasla-logo.svg")));
    }

    /// <summary>The receipt list shows Wasla.Web's own platform logo files, linked in the same way.</summary>
    [Theory]
    [InlineData("uber-eats-trendyol-go-06c167.svg")]
    [InlineData("yemeksepeti.svg")]
    public void ShippedPlatformLogos_AreTheWebAssets(string file)
    {
        var web = File.ReadAllBytes(Path.Combine(
            FindRepositoryRoot(), "src", "Wasla.Web", "wwwroot", "images", "platforms", file));

        Assert.Equal(web, File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "shell-ui", "platforms", file)));
    }

    [Fact]
    public void EmbeddedLogo_KeepsTheSvgGeometryAndColour()
    {
        var shape = WaslaLogoShape.LoadEmbedded();

        Assert.Equal(new RectangleF(213.9F, 255.4F, 180.14F, 68.1F), shape.ViewBox);
        Assert.Equal(5, shape.Parts.Count); // w, a, s, l, a
        Assert.All(shape.Parts, part => Assert.Equal(Color.FromArgb(0xE8, 0x73, 0x42).ToArgb(), part.Fill.ToArgb()));
        Assert.All(shape.Parts, part =>
        {
            // Flatten first: the bounds of an unflattened path include Bézier control points, not just the ink.
            using var ink = part.CreatePath();
            ink.Flatten(null, 0.01F);
            Assert.True(shape.ViewBox.Contains(ink.GetBounds()), "A glyph is clipped by the viewBox.");
        });
        Assert.Equal(180.14F / 68.1F, WaslaLogoShape.AspectRatio, 3);
    }

    [Theory]
    [InlineData("M 0 0 H 10 Z")]
    [InlineData("m 0 0 l 1 1 z")]
    [InlineData("M 0 0 C 1 1 2 2")]
    public void UnsupportedPathData_IsRejected(string data)
    {
        var svg = $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 10 10\"><path d=\"{data}\"/></svg>";

        Assert.Throws<InvalidDataException>(() => WaslaLogoShape.Load(new MemoryStream(Encoding.UTF8.GetBytes(svg))));
    }
}
