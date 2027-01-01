using System.Text.Json;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The owner's colour rule of 2026-12-26 for the restaurant's last action, in a real headless browser on the Board,
/// in Focus and in the order dialog: "Mark ready" and "Picked up by customer" are black in light mode and the night orange in
/// dark mode (the List's steps are outlined, <see cref="LiveScreenListBrowserTests"/>). The current step of the Focus panel
/// is orange in both. Orders from <see cref="LiveScreenFocusSeed"/>; with <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the
/// screens are saved as PNG files. Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class LiveScreenActionColourBrowserTests : IAsyncLifetime
{
    private const string Graphite = "rgb(42, 42, 40)";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private TenantVisualWebHost _host = null!;

    // The contrast of a text colour on an opaque colour behind it, both as computed styles give them.
    private const string Contrast = """
        const rgb = c => c.match(/[\d.]+/g).slice(0, 3).map(Number);
        const lum = c => { const [r, g, b] = rgb(c).map(v => { v /= 255; return v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; }); return 0.2126 * r + 0.7152 * g + 0.0722 * b; };
        const contrast = (a, b) => { const [x, y] = [lum(a), lum(b)].sort((p, q) => q - p); return (x + 0.05) / (y + 0.05); };
        """;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: LiveScreenFocusSeed.Add);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("board", "light")]
    [InlineData("board", "dark")]
    [InlineData("focus", "light")]
    [InlineData("focus", "dark")]
    public async Task MarkReadyAndPickedUp_AreBlackInLight_AndTheNightOrangeInDark(string view, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, theme, view, ct);
        await LoadAsync(browser, view, ct);
        await SaveScreenshotAsync(browser, $"{view}-1440-{theme}-tr", ct);

        var wrong = new List<string>();
        foreach (var (id, action) in new[] { (LiveScreenFocusSeed.PreparingId, "mark-ready"), (LiveScreenFocusSeed.PickupId, "mark-delivered") })
        {
            if (view == "focus")
            {
                await SelectAsync(browser, id, ct);
                await SaveScreenshotAsync(browser, $"{view}-1440-{theme}-tr-{action}", ct);
            }
            await CheckActionAsync(wrong, browser, $"#ordersLiveScreenHost [data-order-action=\"{action}\"][data-order-id=\"{id}\"]", theme, $"{view} {theme} {action}", ct);
        }

        if (view == "board")
            foreach (var (id, action) in new[] { (LiveScreenFocusSeed.PreparingId, "mark-ready"), (LiveScreenFocusSeed.PickupId, "mark-delivered") })
            {
                await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('#ordersLiveScreenHost [data-order-detail=\"{id}\"]').click(); return true; }})()", ct);
                var button = $"#ordersLiveDetailModal.show [data-order-action=\"{action}\"][data-order-id=\"{id}\"]";
                Assert.True(await browser.WaitForAsync($"!!document.querySelector('{button}')", Wait, ct), $"The dialog of {id} did not open. {_host.ServerErrors}");
                await Task.Delay(500, ct);
                await SaveScreenshotAsync(browser, $"dialog-1440-{theme}-tr-{action}", ct);
                await CheckActionAsync(wrong, browser, button, theme, $"dialog {theme} {action}", ct);
                await browser.EvaluateAsync<bool>("(() => { bootstrap.Modal.getInstance(document.getElementById('ordersLiveDetailModal')).hide(); return true; })()", ct);
                Assert.True(await browser.WaitForAsync("getComputedStyle(document.getElementById('ordersLiveDetailModal')).display === 'none' && !document.querySelector('.modal-backdrop')", Wait, ct), "The dialog did not close.");
            }
        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>Whatever the order's status: finished steps are green, the current one is orange with its words, later ones are empty.</summary>
    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public async Task TheCurrentStep_IsOrange_BetweenGreenFinishedStepsAndEmptyLaterOnes(string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, theme, "focus", ct);
        await LoadAsync(browser, "focus", ct);

        foreach (var (id, current) in new[] { (LiveScreenFocusSeed.PreOrderId, 1), (LiveScreenFocusSeed.PreparingId, 2), (LiveScreenFocusSeed.PickupId, 3), (LiveScreenFocusSeed.OnTheWayId, 4) })
        {
            await SelectAsync(browser, id, ct);
            var panel = await browser.EvaluateAsync<JsonElement>($$"""
                (() => {
                  {{Contrast}}
                  const panel = document.querySelector('#ordersLiveFocusDetail .wasla-focus-order');
                  const colour = value => { const p = document.createElement('span'); p.style.color = value; panel.appendChild(p); const c = getComputedStyle(p).color; p.remove(); return c; };
                  const behind = getComputedStyle(document.querySelector('.wasla-live-focus__panel')).backgroundColor;
                  const names = { [colour('var(--color-accent)')]: 'orange', [colour('var(--lf-step-done)')]: 'green' };
                  const steps = [...panel.querySelectorAll('.wasla-focus-step')], now = steps.findIndex(s => s.classList.contains('wasla-focus-step--current'));
                  const dots = steps.map(s => { const d = getComputedStyle(s, '::before'); return names[d.backgroundColor] || (names[d.borderTopColor] ? 'other' : 'empty'); });
                  const note = steps[now]?.querySelector('.wasla-focus-step__note'), ink = note ? getComputedStyle(note).color : null;
                  return { dots: dots.join(','), count: steps.length, now, ink, orangeText: colour('var(--lf-step-now)'), text: ink ? contrast(ink, behind) : null };
                })()
                """, ct);
            var described = $"{theme} {id}: {panel}";
            Assert.True(panel.GetProperty("now").GetInt32() == current, described);
            Assert.True(panel.GetProperty("dots").GetString() == string.Join(",", Enumerable.Range(0, panel.GetProperty("count").GetInt32()).Select(n => n < current ? "green" : n == current ? "orange" : "empty")), described);
            if (panel.GetProperty("ink").GetString() is { } ink)
                Assert.True(ink == panel.GetProperty("orangeText").GetString() && panel.GetProperty("text").GetDouble() >= 4.5, described);
        }
        Assert.Null(_host.ServerErrors);
    }

    private static async Task CheckActionAsync(List<string> wrong, HeadlessChromium browser, string selector, string theme, string what, CancellationToken ct)
    {
        var button = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{Contrast}}
              const e = document.querySelector('{{selector}}');
              if (!e || !e.getClientRects().length) return { shown: false };
              const probe = document.createElement('span'); probe.style.backgroundColor = 'var(--wasla-action)'; document.body.appendChild(probe);
              const night = getComputedStyle(probe).backgroundColor; probe.remove();
              const s = getComputedStyle(e);
              return { shown: true, background: s.backgroundColor, border: s.borderTopColor, ink: s.color, contrast: contrast(s.color, s.backgroundColor), night };
            })()
            """, ct);
        var expected = theme == "light" ? Graphite : button.TryGetProperty("night", out var night) ? night.GetString() : null;
        if (!button.GetProperty("shown").GetBoolean() || button.GetProperty("background").GetString() != expected || button.GetProperty("border").GetString() != expected
            || button.GetProperty("ink").GetString() != "rgb(255, 255, 255)" || button.GetProperty("contrast").GetDouble() < 4.5)
            wrong.Add($"{what}: {button}, expected white on {expected}");
    }

    private static async Task SelectAsync(HeadlessChromium browser, Guid id, CancellationToken ct)
    {
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('[data-focus-select][data-order-id=\"{id}\"]').click(); document.activeElement?.blur(); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('#ordersLiveFocusDetail .wasla-focus-order[data-order-id=\"{id}\"]')", Wait, ct), $"The order {id} did not open.");
        await Task.Delay(250, ct);
    }

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, int height, string theme, string view, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync(culture, width, height, mobile: width < 768, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the Live Screen colour checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>(
                $"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); localStorage.setItem('Wasla.liveScreen.viewMode', '{view}'); return true; }})()", ct);
        });
    }

    private async Task LoadAsync(HeadlessChromium browser, string view, CancellationToken ct)
    {
        var page = new Uri(_host.BaseAddress, "/orders/live-display");
        try { await browser.NavigateAsync(page, ct); }
        catch (TimeoutException) { await browser.NavigateAsync(page, ct); }
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be measured.");
        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('#ordersLiveScreenHost.wasla-live-screen-host--{view} [data-order-id=\"{LiveScreenFocusSeed.PickupId}\"], .wasla-live-screen-host--{view} [data-order-id=\"{LiveScreenFocusSeed.PickupId}\"]')", Wait, ct),
            $"The {view} view did not show the seeded orders. {_host.ServerErrors}");
        await browser.EvaluateAsync<bool>("document.fonts.ready.then(() => Promise.all([...document.images].map(i => i.complete || i.loading === 'lazy' ? null : new Promise(d => { i.onload = i.onerror = d; })))).then(() => true)", ct);
        await Task.Delay(300, ct);
    }

    /// <summary>Saves the viewport as a PNG when WASLA_TEST_SCREENSHOTS names a folder; otherwise does nothing.</summary>
    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"live-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }
}
