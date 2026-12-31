using System.Text.Json;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The Panel ("Dolu Panel", 2026-12-31) in a real headless browser: every state of the owner's drawing at its width, in the
/// night theme, in Arabic and on a tablet. Nothing is cut, covered or pushed out of the page, the texts stand out from their
/// ground, and the chart keeps its direction. With <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the pages are saved as PNG.
/// Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class DashboardPanelBrowserTests(DashboardPanelBrowserTests.Hosts hosts) : IClassFixture<DashboardPanelBrowserTests.Hosts>
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(PanelScene.Working, "tr-TR", 1440, "light")]
    [InlineData(PanelScene.Working, "tr-TR", 390, "light")]
    [InlineData(PanelScene.Working, "tr-TR", 360, "light")]
    [InlineData(PanelScene.Working, "tr-TR", 820, "light")]
    [InlineData(PanelScene.Working, "tr-TR", 1440, "dark")]
    [InlineData(PanelScene.Working, "ar-SA", 1440, "light")]
    [InlineData(PanelScene.Working, "ar-SA", 390, "dark")]
    [InlineData(PanelScene.Working, "ru-RU", 1440, "light")]
    [InlineData(PanelScene.Working, "ru-RU", 390, "light")]
    [InlineData(PanelScene.Working, "en-US", 1200, "light")]
    [InlineData(PanelScene.Calm, "tr-TR", 1440, "light")]
    [InlineData(PanelScene.PrinterGone, "tr-TR", 1440, "light")]
    [InlineData(PanelScene.PrinterGone, "ru-RU", 390, "dark")]
    [InlineData(PanelScene.Long, "tr-TR", 1440, "light")]
    [InlineData(PanelScene.Long, "ru-RU", 1100, "light")]
    [InlineData(PanelScene.Long, "tr-TR", 360, "light")]
    [InlineData(PanelScene.Long, "tr-TR", 390, "dark")]
    [InlineData(PanelScene.Long, "ar-SA", 390, "light")]
    [InlineData(PanelScene.New, "tr-TR", 1440, "light")]
    [InlineData(PanelScene.New, "tr-TR", 390, "light")]
    [InlineData(PanelScene.New, "ar-SA", 820, "dark")]
    [InlineData(PanelScene.NewWithPlatform, "tr-TR", 1440, "light")]
    [InlineData(PanelScene.NewWithPlatform, "ru-RU", 390, "light")]
    public async Task EveryState_IsWholeAndReadable(PanelScene scene, string culture, int width, string theme)
    {
        var host = await hosts.OfAsync(scene);
        await using var browser = await BrowserAsync(host, culture, width, theme);
        await SaveAsync(browser, $"panel-{scene.ToString().ToLowerInvariant()}-{culture}-{width}-{theme}");

        var page = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const root = document.querySelector('.wasla-dashboard'), rtl = document.documentElement.dir === 'rtl';
              const rgb = c => (c.match(/[\d.]+/g) || []).map(Number);
              const light = ([r, g, b]) => { const f = v => (v /= 255) <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; return 0.2126 * f(r) + 0.7152 * f(g) + 0.0722 * f(b); };
              const over = ([r, g, b, a = 1], [x, y, z]) => [r * a + x * (1 - a), g * a + y * (1 - a), b * a + z * (1 - a)];
              const ground = e => { const layers = []; for (; e; e = e.parentElement) layers.push(rgb(getComputedStyle(e).backgroundColor)); return layers.reverse().reduce((below, c) => c.length ? over(c, below) : below, [255, 255, 255]); };
              const ratio = e => { const [a, b] = [light(rgb(getComputedStyle(e).color)), light(ground(e))].sort((x, y) => y - x); return (a + 0.05) / (b + 0.05); };
              const own = e => [...e.childNodes].some(n => n.nodeType === 3 && n.textContent.trim());
              const texts = [...root.querySelectorAll('*')].filter(e => own(e) && e.checkVisibility({ visibilityProperty: true }) && !e.closest('.visually-hidden'));
              // The letters only: a line's box is higher than what is written in it.
              const text = e => {
                const boxes = [...e.childNodes].filter(n => n.nodeType === 3 && n.textContent.trim()).map(n => { const r = document.createRange(); r.selectNodeContents(n); return r.getBoundingClientRect(); });
                const top = Math.min(...boxes.map(b => b.top)), bottom = Math.max(...boxes.map(b => b.bottom)), spare = parseFloat(getComputedStyle(e).fontSize) * 0.3;
                // A name that ends in an ellipsis takes no more than its own box.
                const box = getComputedStyle(e).overflowX === 'visible' ? { left: -Infinity, right: Infinity } : e.getBoundingClientRect();
                return { left: Math.max(box.left, Math.min(...boxes.map(b => b.left))), right: Math.min(box.right, Math.max(...boxes.map(b => b.right))), top: top + spare, bottom: bottom - spare };
              };
              const name = e => `${e.className || e.tagName}: ${e.textContent.trim().slice(0, 40)}`;
              const cards = [...root.querySelectorAll('.wasla-dash-card')];
              const covers = (a, b) => a.left < b.right - 1 && b.left < a.right - 1 && a.top < b.bottom - 1 && b.top < a.bottom - 1;
              // Every written text, also one whose own box has shrunk to nothing.
              const spots = texts.map(e => [e, text(e)]).filter(([, r]) => r.right > r.left);
              const chart = root.querySelector('.wasla-dash-chart'), hours = [...chart.querySelectorAll('.wasla-dash-chart__axis > span')];
              return {
                sideways: document.documentElement.scrollWidth - document.documentElement.clientWidth,
                outside: spots.filter(([e, r]) => { const card = (e.closest('.wasla-dash-card') || root).getBoundingClientRect(); return r.left < card.left - 1 || r.right > card.right + 1 || r.bottom > card.bottom + 1; }).map(([e]) => name(e)),
                covered: spots.flatMap(([a, x], i) => spots.slice(i + 1).filter(([b, y]) => !a.contains(b) && !b.contains(a) && covers(x, y)).map(([b]) => `${name(a)} / ${name(b)}`)),
                cardsCovered: cards.flatMap((a, i) => cards.slice(i + 1).filter(b => covers(a.getBoundingClientRect(), b.getBoundingClientRect())).map(name)),
                touching: [...root.querySelectorAll('.wasla-dash-orders tr')].flatMap(row => {
                  const line = spots.filter(([e]) => row.contains(e) && !e.closest('.wasla-order-codes'));
                  return line.flatMap(([a, x], i) => line.slice(i + 1).filter(([b, y]) => a.closest('td, th') !== b.closest('td, th') && x.top < y.bottom && y.top < x.bottom && x.left < y.right + 6 && y.left < x.right + 6).map(([b]) => `${name(a)} / ${name(b)}`));
                }),
                faint: texts.filter(e => ratio(e) < 4.5 && !(e.closest('.btn-primary') && ratio(e) >= 2.7)).map(e => `${name(e)} ${ratio(e).toFixed(2)}`),
                small: texts.filter(e => parseFloat(getComputedStyle(e).fontSize) < 12).map(name),
                primary: [...root.querySelectorAll('.btn-primary')].filter(e => e.checkVisibility()).length,
                leftToRight: hours[0].getBoundingClientRect().left < hours.at(-1).getBoundingClientRect().left,
                stripAtStart: !root.querySelector('.wasla-dash-work') || getComputedStyle(root.querySelector('.wasla-dash-work'))[rtl ? 'borderRightWidth' : 'borderLeftWidth'] === '4px'
              };
            })()
            """, Ct);

        Assert.True(page.GetProperty("sideways").GetDouble() <= 0, $"The page scrolls sideways: {page}");
        foreach (var fault in new[] { "outside", "covered", "cardsCovered", "touching", "faint", "small" })
            Assert.True(page.GetProperty(fault).GetArrayLength() == 0, $"{fault}: {page.GetProperty(fault)}");
        Assert.Equal(scene is PanelScene.Calm ? 0 : 1, page.GetProperty("primary").GetInt32());
        Assert.True(page.GetProperty("leftToRight").GetBoolean(), "The hours do not run left to right.");
        Assert.True(page.GetProperty("stripAtStart").GetBoolean(), "The strip's edge is not at the start.");
        Assert.Null(host.ServerErrors);
    }

    /// <summary>Everything that can be used is reached with the keyboard, in the order it is read, with a visible ring.</summary>
    [Fact]
    public async Task TheKeyboard_ReachesEveryLink_InReadingOrder()
    {
        var host = await hosts.OfAsync(PanelScene.Working);
        await using var browser = await BrowserAsync(host, "tr-TR", 1440, "light");
        await browser.EvaluateAsync<bool>("(() => { const first = document.querySelector('.wasla-dashboard'); first.tabIndex = -1; first.focus(); return true; })()", Ct);

        var reached = new List<string>();
        var links = await browser.EvaluateAsync<int>("document.querySelectorAll('.wasla-dashboard a').length", Ct);
        for (var i = 0; i < links; i++)
        {
            await browser.PressKeyAsync("Tab", shift: false, Ct);
            var focused = await browser.EvaluateAsync<JsonElement>("""
                (() => { const e = document.activeElement, s = getComputedStyle(e);
                  return { inside: !!e.closest('.wasla-dashboard'), href: e.getAttribute('href'), ring: s.outlineStyle !== 'none' && parseFloat(s.outlineWidth) >= 2 || s.boxShadow !== 'none' }; })()
                """, Ct);
            Assert.True(focused.GetProperty("inside").GetBoolean() && focused.GetProperty("ring").GetBoolean(), $"Tab {i + 1}: {focused}");
            reached.Add(focused.GetProperty("href").GetString()!);
        }

        Assert.Equal(["/print-bridge/devices#recent-print-activity", "/orders/live-display", "/reports?preset=today", "/orders/live-display", "/orders"], reached.Take(5));
        Assert.Equal(7, reached.Count(href => href.StartsWith("/orders/details/", StringComparison.Ordinal)));
    }

    private static async Task<HeadlessChromium> BrowserAsync(TenantVisualWebHost host, string culture, int width, string theme)
    {
        // Tall enough to show, and to save, the whole page.
        var browser = await host.BrowserAsync(culture, width, width < 640 ? 2400 : width < 1100 ? 1900 : 1064, mobile: width < 992, Ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the Panel checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.NavigateAsync(new Uri(host.BaseAddress, "/css/site.css"), Ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); return true; }})()", Ct);
            await started.NavigateAsync(new Uri(host.BaseAddress, "/dashboard"), Ct);
            if (!await started.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, Ct))
                Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be measured.");
            Assert.True(await started.WaitForAsync("document.readyState === 'complete' && !!document.querySelector('.wasla-dashboard')", Wait, Ct), $"The Panel did not open. {host.ServerErrors}");
            await started.EvaluateAsync<bool>("document.fonts.ready.then(() => true)", Ct);
        });
    }

    /// <summary>One host per scene for the whole class: the pages are only read.</summary>
    public sealed class Hosts : IAsyncDisposable
    {
        private readonly Dictionary<PanelScene, TenantVisualWebHost> _started = [];

        internal async Task<TenantVisualWebHost> OfAsync(PanelScene scene) =>
            _started.TryGetValue(scene, out var host) ? host : _started[scene] = await DashboardPanelSeed.StartAsync(scene);

        public async ValueTask DisposeAsync()
        {
            foreach (var host in _started.Values)
                await host.DisposeAsync();
        }
    }

    private static async Task SaveAsync(HeadlessChromium browser, string name)
    {
        if (Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS") is not { Length: > 0 } folder)
            return;
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"{name}.png"), await browser.CaptureScreenshotAsync(Ct), Ct);
    }
}
