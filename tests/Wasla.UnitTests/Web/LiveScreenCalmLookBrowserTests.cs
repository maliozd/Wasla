using System.Text.Json;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The calm light look of the Live Screen (WAS-392, owner 2026-12-29) in a real headless browser: Board, List, Focus, the top
/// bar and the order dialog stand on paper and the page on sand, with product names and buttons at their size and every text
/// readable. The night palette keeps its colours and sizes, and the side window and the order's page, which share the
/// dialog's sheet, keep theirs. Orders from <see cref="LiveScreenFocusSeed"/>. Same browser and CDN prerequisites as the
/// other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class LiveScreenCalmLookBrowserTests : IAsyncLifetime
{
    private const string Paper = "rgb(248, 246, 241)";
    private const string Sand = "rgb(239, 233, 220)";
    private const string Night = "rgb(27, 25, 22)";
    private const string NightCard = "rgb(35, 32, 28)";
    private const string NightPanel = "rgb(44, 40, 36)";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private TenantVisualWebHost _host = null!;

    // The ground and the text size of the first element a selector finds, and every text below 4.5:1 inside a root.
    private const string Read = """
        const ground = s => getComputedStyle(document.querySelector(s)).backgroundColor;
        const size = s => getComputedStyle(document.querySelector(s)).fontSize;
        const canvas = document.createElement('canvas'); canvas.width = canvas.height = 1;
        const pen = canvas.getContext('2d', { willReadFrequently: true });
        const over = (top, under) => { for (const c of [under, top]) { pen.fillStyle = c; pen.fillRect(0, 0, 1, 1); } return `rgb(${[...pen.getImageData(0, 0, 1, 1).data].slice(0, 3)})`; };
        const lum = c => { const [r, g, b] = c.match(/\d+/g).map(v => { v /= 255; return v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; }); return 0.2126 * r + 0.7152 * g + 0.0722 * b; };
        const pale = root => [...document.querySelectorAll(root + ' *')].filter(e => [...e.childNodes].some(n => n.nodeType === 3 && n.data.trim())
          && e.getBoundingClientRect().width > 2 && getComputedStyle(e).visibility !== 'hidden' && !e.closest('.visually-hidden, .platform-badge')).map(e => {
            let behind = '#fff'; const chain = [];
            for (let n = e; n; n = n.parentElement) {
              chain.unshift(getComputedStyle(n).backgroundColor);
              const tint = getComputedStyle(n, '::before');
              if (n.matches('.wasla-live-screen-card, .wasla-live-line, .wasla-live-line__button') && tint.content !== 'none') chain.splice(1, 0, tint.backgroundColor);
            }
            for (const c of chain) behind = over(c, behind);
            const [a, b] = [lum(over(getComputedStyle(e).color, behind)), lum(behind)].sort((p, q) => q - p);
            return [(a + 0.05) / (b + 0.05), e.className + ': ' + e.textContent.trim().slice(0, 30)];
          }).filter(([ratio]) => ratio < 4.5).map(([ratio, what]) => ratio.toFixed(2) + ' ' + what).join('; ');
        """;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: LiveScreenFocusSeed.Add);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("board", "light")]
    [InlineData("board", "dark")]
    [InlineData("list", "light")]
    [InlineData("list", "dark")]
    [InlineData("focus", "light")]
    [InlineData("focus", "dark")]
    public async Task EveryView_StandsOnPaperAndSandInLight_AndOnTheNightPaletteInDark(string view, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(1440, 900, theme, ct);
        await LoadAsync(browser, view, ct);
        var light = theme == "light";
        // The waiting order's own row or card, and in Focus the panel.
        var order = $"#ordersLiveScreenHost .wasla-live-screen-card[data-order-id=\"{LiveScreenFocusSeed.PreparingId}\"]";
        if (view == "list")
            order = $"#ordersLiveScreenHost .wasla-live-line[data-order-id=\"{LiveScreenFocusSeed.PreparingId}\"]";
        // The List is one sheet: its lines have no ground of their own.
        var surface = view switch { "focus" => ".wasla-live-focus__panel", "list" => ".wasla-live-lines", _ => order };

        var look = await browser.EvaluateAsync<JsonElement>($$"""
            (() => { {{Read}}
              return { page: ground('body'), bar: ground('.wasla-live-display-header'), surface: ground('{{surface}}'),
                       product: {{(view == "focus" ? "null" : $"size('{order} {(view == "list" ? ".wasla-live-line__products" : ".wasla-live-screen-card__product")}')")}},
                       action: {{(view == "focus" ? "null" : $"size('{order} [data-order-action]')")}},
                       pale: pale('#ordersLiveScreenHost') }; })()
            """, ct);

        string? Of(string name) => look.GetProperty(name).GetString();
        Assert.Equal(view == "list" ? light ? Paper : NightCard : light ? Sand : Night, Of("page"));
        Assert.Equal(light ? Paper : NightCard, Of("bar"));
        Assert.Equal(light ? Paper : view == "focus" ? NightPanel : NightCard, Of("surface"));
        if (view != "focus")
        {
            Assert.Equal(view == "list" ? "18px" : "16px", Of("product"));
            Assert.Equal(view == "list" ? "16px" : "15px", Of("action"));
        }
        if (light)
            Assert.Equal("", Of("pale"));
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("light", Paper, "34px")]
    [InlineData("dark", NightCard, "44px")]
    public async Task TheDialog_IsPaperInLight_AndKeepsTheNightPaletteInDark(string theme, string ground, string code)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(1440, 900, theme, ct);
        await LoadAsync(browser, "board", ct);
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('#ordersLiveScreenHost [data-order-detail=\"{LiveScreenFocusSeed.PreparingId}\"]').click(); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#ordersLiveDetailModal.show [data-od-sheet]')", Wait, ct), $"The dialog did not open. {_host.ServerErrors}");

        var look = await SheetAsync(browser, "#ordersLiveDetailModal", ct);
        Assert.Equal((ground, code, "18px", "14px"), look.Values);
        if (theme == "light")
            Assert.Equal("", look.Pale);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The Orders list's side window and the order's page on a phone show the same sheet, on their own ground.</summary>
    [Theory]
    [InlineData("window")]
    [InlineData("page")]
    public async Task TheSideWindowAndTheOrdersPage_KeepTheirLook(string place)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(place == "page" ? 390 : 1440, 900, "light", ct);
        await browser.NavigateAsync(new Uri(_host.BaseAddress, place == "page" ? $"/orders/details/{LiveScreenFocusSeed.PreparingId}" : TenantVisualWebHost.RecentOrdersPath), ct);
        if (place == "window")
        {
            Assert.True(await browser.WaitForAsync($"!!window.WaslaOrders?.orderWindow && !!document.querySelector('.wasla-orders-row[data-order-id=\"{LiveScreenFocusSeed.PreparingId}\"]')", Wait, ct), $"The list did not load. {_host.ServerErrors}");
            await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('.wasla-orders-row[data-order-id=\"{LiveScreenFocusSeed.PreparingId}\"] a[href*=\"/orders/details/\"]').click(); return true; }})()", ct);
        }
        var root = place == "page" ? ".wasla-od-page__phone" : ".wasla-od-window.show";
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{root} [data-od-sheet]')", Wait, ct), $"The order did not open. {_host.ServerErrors}");

        Assert.Equal(("rgb(255, 254, 250)", "44px", "18px", "14px"), (await SheetAsync(browser, root, ct)).Values);
        Assert.Null(_host.ServerErrors);
    }

    private static async Task<((string?, string?, string?, string?) Values, string? Pale)> SheetAsync(HeadlessChromium browser, string root, CancellationToken ct)
    {
        var look = await browser.EvaluateAsync<JsonElement>($$"""
            (() => { {{Read}}
              return { ground: ground('{{root}} .wasla-od-sheet__detail'), code: size('{{root}} .wasla-od-code'), product: size('{{root}} .wasla-od-item__name'),
                       button: size('{{root}} .wasla-od-btn'), pale: pale('{{root}}') }; })()
            """, ct);
        string? Of(string name) => look.GetProperty(name).GetString();
        return ((Of("ground"), Of("code"), Of("product"), Of("button")), Of("pale"));
    }

    private async Task<HeadlessChromium> BrowserAsync(int width, int height, string theme, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync("tr-TR", width, height, mobile: width < 768, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the calm look checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); return true; }})()", ct);
        });
    }

    private async Task LoadAsync(HeadlessChromium browser, string view, CancellationToken ct)
    {
        await browser.EvaluateAsync<bool>($"(() => {{ localStorage.setItem('Wasla.liveScreen.viewMode', '{view}'); return true; }})()", ct);
        var page = new Uri(_host.BaseAddress, "/orders/live-display");
        try { await browser.NavigateAsync(page, ct); }
        catch (TimeoutException) { await browser.NavigateAsync(page, ct); }
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be measured.");
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('.wasla-live-screen-host--{view} [data-order-id=\"{LiveScreenFocusSeed.PickupId}\"]')", Wait, ct),
            $"The {view} view did not show the seeded orders. {_host.ServerErrors}");
        await Task.Delay(300, ct);
    }
}
