using System.Text.RegularExpressions;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// Source contracts behind the tenant dark mode. The painted result is checked in a real browser by
/// <see cref="TenantDarkModeBrowserTests"/>; these keep the token structure that makes it work from drifting.
/// </summary>
public sealed class TenantDarkThemeContractTests
{
    private const string LightShell = "body.wasla-tenant-shell {";
    private const string DarkShell = "[data-bs-theme=\"dark\"] body.wasla-tenant-shell {";
    private const string NightPalette = "[data-bs-theme=\"dark\"] body.wasla-orders-live-display,\n[data-bs-theme=\"dark\"] body.wasla-tenant-shell {";

    [Fact]
    public void EveryLiteralColourTokenOfTheTenantShell_HasADarkValue()
    {
        var foundation = Css("wasla-foundation.css");
        var light = Tokens(Block(foundation, LightShell));
        var dark = Tokens(Block(foundation, DarkShell));

        // Tokens with a literal colour (hex or rgb/rgba, shadows included); tokens that only alias another token
        // follow it automatically.
        var literal = light.Where(t => Regex.IsMatch(t.Value, "#[0-9a-fA-F]{3,8}\\b|rgba?\\(")).Select(t => t.Key).ToList();
        Assert.NotEmpty(literal);
        var missing = literal.Where(name => !dark.ContainsKey(name)).ToList();
        Assert.True(missing.Count == 0, "Tenant shell colour tokens without a dark value: " + string.Join(", ", missing));
    }

    [Fact]
    public void TheNightPalette_IsOneBlockForTheTenantShellAndTheLiveScreen_AndTheSharedPaletteStays()
    {
        var foundation = Css("wasla-foundation.css");
        var theme = Css("wasla-theme.css");

        Assert.Single(Regex.Matches(foundation, Regex.Escape(DarkShell)));
        Assert.DoesNotContain(":root {", foundation, StringComparison.Ordinal);

        // The shared dark palette under it is unchanged. Central Admin is on the tenant shell, so it shows the night palette.
        var sharedDark = Tokens(Block(theme, "[data-bs-theme=\"dark\"] {"));
        Assert.Equal("#737b89", sharedDark["--color-text-muted"]);
        Assert.Equal("#ff7d4f", sharedDark["--color-accent-hover"]);

        // One night palette (warm graphite) for the tenant shell and the Live Screen, defined once.
        Assert.Single(Regex.Matches(theme, Regex.Escape(NightPalette)));
        var night = Tokens(Block(theme, NightPalette));

        // The shared block declares its aliases on <html>, where they resolve to the shared palette; every one the two
        // screens read is declared again on their body. The sidebar's tokens belong to the tenant shell (foundation).
        var shellOnly = new[] { "--wasla-primary-light", "--wasla-shadow", "--wasla-topbar-bg" };
        var leaking = sharedDark.Keys
            .Where(name => !name.Contains("sidebar", StringComparison.Ordinal) && !shellOnly.Contains(name))
            .Where(name => !night.ContainsKey(name))
            .ToList();
        Assert.True(leaking.Count == 0, "Shared dark tokens the night palette does not declare again: " + string.Join(", ", leaking));

        // The tenant shell's and the Live Screen's dark blocks only map names onto the night palette: neither repeats a
        // colour of its own, apart from the sidebar's surface and the shadows.
        var literal = new Regex("#[0-9a-fA-F]{3,8}\\b|rgba?\\(");
        var shellLiterals = Tokens(Block(foundation, DarkShell))
            .Where(t => literal.IsMatch(t.Value) && !t.Key.Contains("shadow", StringComparison.Ordinal))
            .Select(t => t.Key)
            .ToList();
        Assert.Equal(new[] { "--color-sidebar-bg" }, shellLiterals);
        var liveDark = Tokens(Block(theme, "[data-bs-theme=\"dark\"] body.wasla-orders-live-display {"));
        Assert.DoesNotContain(liveDark, t => literal.IsMatch(t.Value));
    }

    [Fact]
    public void TheDarkLinkColour_LeavesWaslaButtonsRenderedAsLinksAlone()
    {
        var theme = Css("wasla-theme.css");

        var linkRules = Regex.Matches(theme, @"\[data-bs-theme=""dark""\] body\.wasla-tenant\.wasla-app a:not\([^{]*\{").Select(m => m.Value).ToList();
        Assert.Equal(2, linkRules.Count);
        Assert.All(linkRules, rule => Assert.Contains(":not(.wasla-btn)", rule, StringComparison.Ordinal));
    }

    private static Dictionary<string, string> Tokens(string block) =>
        Regex.Matches(block, @"(--[\w-]+)\s*:\s*([^;]+);")
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value.Trim(), StringComparer.Ordinal);

    // The declarations of the first rule that starts with exactly this selector (rules here do not nest).
    private static string Block(string css, string selector)
    {
        var match = Regex.Match(css, "(^|\\n)" + Regex.Escape(selector));
        Assert.True(match.Success, $"No rule starts with {selector}");
        var start = match.Index + match.Length;
        return css[start..css.IndexOf('}', start)];
    }

    // Line endings as Git checks them out on the machine (CRLF on Windows with autocrlf), read as LF.
    private static string Css(string name) =>
        File.ReadAllText(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "wwwroot", "css", name)).Replace("\r\n", "\n", StringComparison.Ordinal);
}
