using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Wasla.UnitTests.Admin;

/// <summary>
/// Contracts for the central Admin layout on the shared panel shell: its styles, the phone navigation drawer, the
/// detail definition lists and the Admin title strings. The real-browser measurements are in
/// <see cref="AdminRtlLayoutBrowserTests"/> and <see cref="AdminMobileNavigationBrowserTests"/>.
/// </summary>
public sealed partial class AdminLayoutContractTests
{
    private static readonly string[] AdminTitleKeys = ["Layout.CentralAdmin", "Admin.LoginTitle"];

    /// <summary>Brand names written the same in every language, Turkish letters included.</summary>
    private static readonly string[] BrandNames = ["Tıkla Gelsin"];

    [Fact]
    public void Layout_LoadsTheAdminStyles_AfterTheSharedShell()
    {
        var layout = Read("src", "Wasla.Web", "Areas", "Admin", "Views", "Shared", "_AdminLayout.cshtml");

        var order = new[] { "adminlte.min.css", "~/css/wasla-theme.css", "~/css/wasla-foundation.css", "~/css/wasla-admin-layout.css" }
            .Select(file => layout.IndexOf(file, StringComparison.Ordinal))
            .ToList();
        Assert.All(order, at => Assert.True(at > 0));
        Assert.Equal(order.Order(), order);
    }

    [Fact]
    public void AdminStyles_UseNoLargeOffsets_AndKeepTheWaitingCountNamedInTheCollapsedRail()
    {
        // Declarations only, without the comments.
        var css = Regex.Replace(Css(), @"/\*[\s\S]*?\*/", string.Empty);

        Assert.DoesNotMatch(LargeNegativeOffset(), css);
        // The rail hides the visible number only; its hidden text, which names it, stays.
        Assert.Contains("body.wasla-admin.sidebar-collapsed .app-sidebar .wasla-admin-nav-count > [aria-hidden] {\n    display: none;", css, StringComparison.Ordinal);
    }

    [Fact]
    public void PhoneNavigation_IsTheSharedDrawer_WithAnAccessibleNameAndState()
    {
        var layout = Read("src", "Wasla.Web", "Areas", "Admin", "Views", "Shared", "_AdminLayout.cshtml");
        var sidebar = Read("src", "Wasla.Web", "Areas", "Admin", "Views", "Shared", "Components", "AdminSidebar", "Default.cshtml");

        // The ids sidebar-toggle.js drives, on the elements it expects them on.
        var open = Element(layout, "id=\"tenantNavOpen\"");
        foreach (var attribute in new[] { "<button", "type=\"button\"", "aria-controls=\"app-sidebar-tenant\"", "aria-expanded=\"false\"", "aria-label=\"@L[\"Layout.OpenNavigation\"]\"" })
            Assert.Contains(attribute, open, StringComparison.Ordinal);
        Assert.Contains("<main", Element(layout, "id=\"tenant-main\""), StringComparison.Ordinal);
        Assert.Contains("hidden", Element(layout, "id=\"tenantNavBackdrop\""), StringComparison.Ordinal);
        Assert.Contains("aria-label=\"@L[\"Layout.CloseNavigation\"]\"", Element(sidebar, "id=\"tenantNavClose\""), StringComparison.Ordinal);
        Assert.Contains("aria-label=\"@L[\"Layout.CentralAdmin\"]\"", Element(sidebar, "id=\"app-sidebar-tenant\""), StringComparison.Ordinal);

        foreach (var culture in new[] { "", ".tr-TR", ".en-US", ".ar-SA", ".ru-RU" })
        {
            var resources = Load(culture);
            foreach (var key in new[] { "Layout.OpenNavigation", "Layout.CloseNavigation", "Admin.Nav.General", "Admin.Nav.Waiting", "Admin.Nav.Settings", "Admin.Nav.WaitingCount" })
                Assert.False(string.IsNullOrWhiteSpace(resources.GetValueOrDefault(key)), $"{key} missing in '{culture}'");
        }
    }

    [Fact]
    public void AdminDetailDefinitionLists_UseLogicalMargins_AndWrapLongValues()
    {
        var css = Css();

        // Every rule block that styles these dd elements: the start margin is removed logically, never physically.
        var ddRules = Regex.Matches(css, @"(?m)^\.app-main dl\.row > dd \{[^}]*\}").Select(m => m.Value).ToArray();
        Assert.NotEmpty(ddRules);
        Assert.Contains(ddRules, rule => rule.Contains("margin-inline-start: 0;", StringComparison.Ordinal));
        Assert.All(ddRules, rule => Assert.DoesNotMatch(@"margin-(left|right)\s*:", rule));
        var both = Rule(css, ".app-main dl.row > dt,\n.app-main dl.row > dd");
        Assert.Contains("overflow-wrap: anywhere;", both, StringComparison.Ordinal);
        Assert.Contains("min-width: 0;", both, StringComparison.Ordinal);
    }

    [Fact]
    public void AdminTitles_AreArabicInArabic_AndNotTheTurkishText()
    {
        var arabic = Load(".ar-SA");
        var turkish = Load(".tr-TR");

        foreach (var key in AdminTitleKeys)
        {
            Assert.Matches(@"[؀-ۿ]", arabic[key]);
            Assert.DoesNotMatch("[çğıöşüÇĞİÖŞÜ]", arabic[key]);
            Assert.NotEqual(turkish[key], arabic[key]);
            Assert.Contains("Wasla", arabic[key], StringComparison.Ordinal);
        }

        // No Arabic value anywhere in the file carries Turkish-only letters. A platform's brand name keeps its own
        // spelling in every language, so it is taken out before the check.
        Assert.DoesNotContain(
            arabic,
            pair => Regex.IsMatch(WithoutBrandNames(pair.Value), "[çğıöşüÇĞİÖŞÜ]"));
    }

    private static string WithoutBrandNames(string value) =>
        BrandNames.Aggregate(value, (text, brand) => text.Replace(brand, string.Empty, StringComparison.Ordinal));

    private static string Css() => Read("src", "Wasla.Web", "wwwroot", "css", "wasla-admin-layout.css");

    private static string Rule(string css, string selector)
    {
        var start = css.IndexOf(selector + " {", StringComparison.Ordinal);
        Assert.True(start >= 0, $"No rule for {selector}");
        var end = css.IndexOf('}', start);
        return css[start..end];
    }

    /// <summary>The opening tag of the first element whose attributes contain <paramref name="marker"/>.</summary>
    private static string Element(string markup, string marker)
    {
        var at = markup.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(at >= 0, $"No element with {marker}");
        var start = markup.LastIndexOf('<', at);
        var end = markup.IndexOf('>', at);
        return markup[start..(end + 1)];
    }

    private static string Read(params string[] segments) =>
        File.ReadAllText(TenantOperationsRulesTests.RepoFile(segments)).ReplaceLineEndings("\n");

    private static Dictionary<string, string> Load(string culture) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource{culture}.resx"))
            .Root!
            .Elements("data")
            .ToDictionary(e => e.Attribute("name")!.Value, e => e.Element("value")?.Value ?? string.Empty, StringComparer.Ordinal);

    // left/right/inset/margin offsets of 100px or more in the negative direction.
    [GeneratedRegex(@"(left|right|inset[a-z-]*|margin[a-z-]*)\s*:\s*-\d{3,}px")]
    private static partial Regex LargeNegativeOffset();
}
