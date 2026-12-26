using System.Text.RegularExpressions;
using Wasla.PrintBridge.WebShell;
using static Wasla.PrintBridge.Tests.WebShell.WebShellTestSupport;

namespace Wasla.PrintBridge.Tests.WebShell;

/// <summary>
/// The native title bar and the page under it share one colour, so the window reads as one sheet instead of a Windows
/// accent-coloured bar above the app; dialogs continue their own surface. What DWM draws cannot be read back in a test; these
/// tests pin the colours the window hands it and the page tokens they must match.
/// </summary>
public sealed partial class ShellWindowThemeTests
{
    private static readonly string Html = File.ReadAllText(Path.Combine(AssetsDirectory(), "index.html"));
    private static readonly string Css = File.ReadAllText(Path.Combine(AssetsDirectory(), "shell.css"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TitleBar_ContinuesTheWindowUnderIt_AndDimsItsTextWhenInactive(bool dark)
    {
        var palette = ShellPalette.For(dark);

        foreach (var (appWindow, caption) in new[] { (true, palette.Canvas), (false, palette.Surface) })
        {
            var active = ShellWindowTheme.TitleBarColorsFor(dark, active: true, highContrast: false, appWindow);
            var inactive = ShellWindowTheme.TitleBarColorsFor(dark, active: false, highContrast: false, appWindow);

            Assert.Equal(new TitleBarColors(caption, palette.Text, palette.BorderStrong), active);
            Assert.Equal(new TitleBarColors(caption, palette.TextSecondary, palette.Border), inactive);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TitleBar_LeavesEveryColourToWindows_UnderHighContrast(bool dark)
    {
        Assert.Null(ShellWindowTheme.TitleBarColorsFor(dark, active: true, highContrast: true, appWindow: true));
        Assert.Null(ShellWindowTheme.TitleBarColorsFor(dark, active: true, highContrast: true, appWindow: false));
        Assert.Equal(unchecked((int)0xFFFFFFFF), ShellWindowTheme.ToColorRef(null));
    }

    [Fact]
    public void ColorRef_IsBlueGreenRed()
    {
        Assert.Equal(0x004273E8, ShellWindowTheme.ToColorRef(Color.FromArgb(0xE8, 0x73, 0x42)));
    }

    /// <summary>The window opens tall enough for a receipt, and never larger than the screen lets it.</summary>
    [Theory]
    [InlineData(1920, 1040, 776, 839)]
    [InlineData(1366, 728, 776, 691)]
    [InlineData(640, 480, 608, 456)]
    public void TheFirstWindow_FitsTheScreen(int screenWidth, int screenHeight, int width, int height) =>
        Assert.Equal(new Size(width, height), PrintBridgeShellForm.FitTo(new Size(776, 839), new Size(screenWidth, screenHeight)));

    [Fact]
    public void Page_IsTheCanvasTheTitleBarGets_InBothThemes()
    {
        // The header has no colour of its own, so the page's canvas starts right under the title bar.
        Assert.Matches(@"\nbody\s*\{[^}]*background:\s*var\(--wasla-canvas\);", Css);
        Assert.DoesNotMatch(@"\.pb-(header|tabs)\s*\{[^}]*background", Css);

        // The first --wasla-canvas is the light :root value, the second the prefers-color-scheme: dark one.
        var canvases = CanvasTokenRegex().Matches(Css).Select(m => ColorTranslator.FromHtml(m.Groups[1].Value).ToArgb()).ToArray();
        Assert.Equal([ShellPalette.Light.Canvas.ToArgb(), ShellPalette.Dark.Canvas.ToArgb()], canvases);
    }

    [Fact]
    public void Brand_IsTheWaslaLogoAlone_NamedByTheFullAppTitle()
    {
        var title = TitleRegex().Match(Html);

        Assert.True(title.Success);
        Assert.Contains("data-i18n-label=\"Common.AppTitle\"", title.Groups[1].Value, StringComparison.Ordinal);
        var content = title.Groups[2].Value.Trim();
        Assert.Matches(@"^<img class=""pb-brand-logo"" src=""wasla-logo\.svg"" alt=""""[^>]*>$", content);
    }

    [GeneratedRegex(@"--wasla-canvas:\s*(#[0-9A-Fa-f]{6});")]
    private static partial Regex CanvasTokenRegex();

    [GeneratedRegex(@"<h1 class=""pb-title""([^>]*)>(.*?)</h1>", RegexOptions.Singleline)]
    private static partial Regex TitleRegex();
}
