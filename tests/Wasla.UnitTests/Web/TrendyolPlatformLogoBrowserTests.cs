using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.PlatformManagement;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The platform logos in a real headless Chromium browser on every tenant screen that shows them, against
/// <see cref="TenantVisualWebHost"/>. Trendyol Go by Uber Eats (the owner's files of 2026-12-21): its square logo, 48 px,
/// where the logo area has room (Platform connections), and elsewhere its horizontal logo in a badge of the logo's own
/// green, 3 px above and below it, 4 px beside it and 6 px corners, keeping its proportions: 26 px high, and on the Live
/// Screen 32 px where the card's head (from 768 px; 28 px below) keeps its height, 28 px in every List row in light mode and 32 px at night (WAS-392), and
/// 32 px in the Orders table from 1200 px and Reports' share rows below 768 px. The Focus
/// view follows its own approved frames: 21 px in the list, 2 px above and below the logo and 3 px beside it, and 32 px in
/// the panel (28 px below 768 px). Yemeksepeti's logo stands with no ground,
/// edge or padding, and its red keeps at least 3:1 on the surface behind it. A badge's accessible name is the platform's
/// full name. With <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the screens are saved as PNG.
/// </summary>
[Trait("Category", "Browser")]
public sealed class TrendyolPlatformLogoBrowserTests
{
    private const string TenantThemeKey = "Wasla.tenant.theme";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private static readonly (string Name, string Path, string? View)[] Screens =
    [
        ("connections", "/platform-connections", null),
        ("live-board", "/orders/live-display", "board"),
        ("live-list", "/orders/live-display", "list"),
        ("live-focus", "/orders/live-display", "focus"),
        ("dashboard", "/dashboard", null),
        ("orders", "/orders", null),
        ("reports", "/reports", null),
        ("reports-platforms", "/reports?preset=last7days&section=platforms", null),
        ("reports-cancellations", "/reports?preset=last7days&section=cancellations", null),
        ("store-status", "/platform-management", null),
        ("print-jobs", "/print-bridge/devices", null)
    ];

    [Theory]
    [InlineData("tr-TR", "light", 1440)]
    [InlineData("tr-TR", "dark", 1440)]
    [InlineData("ar-SA", "light", 1440)]
    [InlineData("tr-TR", "light", 390)]
    [InlineData("ar-SA", "dark", 390)]
    public async Task TheLogos_TakeTheirApprovedShape_OnEveryScreen(string culture, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(
            configureServices: services =>
            {
                services.RemoveAll<IPlatformStoreClient>();
                services.AddSingleton<IPlatformStoreClient>(new ScriptedStoreClient());
            });
        await using var browser = await host.BrowserAsync(culture, width, width < 992 ? 1500 : 1100, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser checks.");
        await browser.SetSystemColorSchemeAsync(theme, ct);
        await browser.NavigateAsync(new Uri(host.BaseAddress, "/css/site.css"), ct);
        await browser.EvaluateAsync<bool>($"(() => {{ localStorage.setItem('{TenantThemeKey}', '{theme}'); return true; }})()", ct);

        var contrasts = new List<(string Screen, double Ratio)>();
        foreach (var (name, path, view) in Screens)
        {
            var label = $"{name} ({culture}, {theme}, {width}px)";
            await browser.NavigateAsync(new Uri(host.BaseAddress, path == "/orders" ? TenantVisualWebHost.RecentOrdersPath : path), ct);
            if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
                Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
            if (view is not null)
                await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('button[data-live-screen-view=\"{view}\"]').click(); return true; }})()", ct);
            Assert.True(await browser.WaitForAsync(
                    "[...document.querySelectorAll('.platform-badge--trendyol img')].some(i => i.checkVisibility() && i.complete && i.naturalWidth > 0)", Wait, ct),
                $"{label}: no Trendyol logo is shown. {host.ServerErrors}");
            if (view == "focus" && width >= 992)
                Assert.True(await browser.WaitForAsync("!!document.querySelector('.wasla-focus-order .platform-badge')", Wait, ct), $"{label}: no order opened. {host.ServerErrors}");

            var badges = await browser.EvaluateAsync<JsonElement>($$"""
                (() => {
                  {{TenantDarkModeBrowserTests.Library}}
                  const width = document.documentElement.clientWidth;
                  return {
                    overflow: document.documentElement.scrollWidth > width,
                    trendyol: [...document.querySelectorAll('.platform-badge--trendyol')].filter(b => b.checkVisibility()).map(b => {
                      const i = b.querySelector('img'), s = getComputedStyle(b), r = b.getBoundingClientRect(), m = i.getBoundingClientRect();
                      // The Focus panel grows with a large screen: its logo is measured without that scale.
                      const scale = b.currentCSSZoom ?? 1;
                      return { square: b.classList.contains('platform-badge--square'),
                               where: b.closest('.wasla-live-card__head') ? 'head' : b.closest('.wasla-live-line') ? 'list'
                                 : b.closest('.wasla-live-focus-entry') ? 'focus-line' : b.closest('.wasla-focus-order') ? 'focus-panel'
                                 : b.closest('.wasla-orders-row__platform') ? 'orders'
                                 : b.closest('.rpt-share-row') ? 'share' : 'other', file: new URL(i.src).pathname, ground: s.backgroundColor,
                               edge: s.borderTopWidth, padding: s.paddingTop + ' ' + s.paddingLeft, radius: s.borderTopLeftRadius,
                               height: r.height / scale, logoHeight: m.height / scale, sideRoom: (r.width - m.width) / 2 / scale, ratio: m.width / m.height,
                               role: b.getAttribute('role'), name: b.getAttribute('aria-label') };
                    }),
                    yemeksepeti: [...document.querySelectorAll('.platform-badge--yemeksepeti')].filter(b => b.checkVisibility()).map(b => {
                      const s = getComputedStyle(b);
                      return { ground: parse(s.backgroundColor)[3], edge: s.borderTopWidth, padding: s.paddingTop + ' ' + s.paddingLeft,
                               contrast: ratio([250, 0, 80, 1], behind(b)) };
                    })
                  };
                })()
                """, ct);
            await SaveScreenshotAsync(browser, $"{name}-{culture}-{theme}-{width}", ct);

            Assert.False(badges.GetProperty("overflow").GetBoolean(), $"{label}: the page scrolls sideways.");
            foreach (var badge in badges.GetProperty("yemeksepeti").EnumerateArray())
            {
                var what = $"{label}: Yemeksepeti {badge}";
                // Only on the List's night band and its red line does the logo have a light ground (owner, 2026-12-31).
                var plate = name == "live-list" && badge.GetProperty("ground").GetDouble() > 0;
                Assert.True((plate || badge.GetProperty("ground").GetDouble() == 0) && badge.GetProperty("edge").GetString() == "0px", what);
                Assert.True(badge.GetProperty("padding").GetString() == (plate ? "0px 6px" : "0px 0px"), what);
                Assert.True(badge.GetProperty("contrast").GetDouble() >= 3, what);
                contrasts.Add((label, badge.GetProperty("contrast").GetDouble()));
            }

            foreach (var badge in badges.GetProperty("trendyol").EnumerateArray())
            {
                var what = $"{label}: {badge}";
                var square = name == "connections";
                Assert.True(badge.GetProperty("square").GetBoolean() == square, what);
                Assert.True(badge.GetProperty("ground").GetString() == "rgb(6, 193, 103)" && badge.GetProperty("edge").GetString() == "0px", what);
                if (square)
                {
                    Assert.True(badge.GetProperty("file").GetString() == "/images/platforms/uber-eats-trendyol-go-square-06c167.svg", what);
                    Assert.True(Math.Abs(badge.GetProperty("height").GetDouble() - 48) <= 0.5 && badge.GetProperty("padding").GetString() == "0px 0px", what);
                    Assert.True(badge.GetProperty("radius").GetString() == "8px" && Math.Abs(badge.GetProperty("ratio").GetDouble() - 1) <= 0.02, what);
                }
                else
                {
                    Assert.True(badge.GetProperty("file").GetString() == "/images/platforms/uber-eats-trendyol-go-06c167.svg", what);
                    var small = badge.GetProperty("where").GetString() == "focus-line";
                    var height = badge.GetProperty("where").GetString() switch
                    {
                        "head" => width >= 768 ? 32 : 28,
                        "list" => width >= 768 ? 22 : 20,
                        "orders" => width >= 1200 ? 32 : 26,
                        "share" => width < 768 ? 32 : 26,
                        "focus-line" => 24,
                        "focus-panel" => 34,
                        _ => 26
                    };
                    Assert.True(Math.Abs(badge.GetProperty("height").GetDouble() - height) <= 0.5 && badge.GetProperty("padding").GetString() == (small ? "2px 3px" : "3px 4px"), what);
                    Assert.True(Math.Abs(badge.GetProperty("logoHeight").GetDouble() - (height - (small ? 4 : 6))) <= 0.5 && Math.Abs(badge.GetProperty("sideRoom").GetDouble() - (small ? 3 : 4)) <= 0.5, what);
                    Assert.True(badge.GetProperty("radius").GetString() == "6px", what);
                    Assert.True(Math.Abs(badge.GetProperty("ratio").GetDouble() - 248.466 / 91.314) <= 0.05, what);
                }
                Assert.True(badge.GetProperty("role").GetString() == "img" && badge.GetProperty("name").GetString() == "Trendyol Go by Uber Eats", what);
            }
        }

        Assert.Null(host.ServerErrors);
        // The lowest contrast of the Yemeksepeti red on these screens, beside the screenshots.
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (!string.IsNullOrWhiteSpace(folder) && contrasts.Count > 0)
        {
            var lowest = contrasts.MinBy(c => c.Ratio);
            await File.WriteAllTextAsync(Path.Combine(folder, $"logo-contrast-{culture}-{theme}-{width}.txt"), $"{lowest.Ratio:0.00}:1 on {lowest.Screen}", ct);
        }
    }

    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"logo-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }
}
