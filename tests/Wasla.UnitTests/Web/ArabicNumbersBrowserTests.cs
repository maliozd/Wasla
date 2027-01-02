using System.Text.Json;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The panel in Arabic in a real headless browser against <see cref="TenantVisualWebHost"/>: no page shows an Arabic-Indic
/// digit or an Arabic separator, whether the server or a script wrote the number (owner's decision). The Deliveries page is in
/// <see cref="Wasla.UnitTests.Deliveries.DeliveryPageBrowserTests"/>. Same browser and CDN prerequisites as the other
/// headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class ArabicNumbersBrowserTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: (db, _) =>
        // An amount with a thousands separator on every screen that shows the order.
        db.Orders.Single(o => o.Id == TenantVisualWebHost.DetailOrderId).TotalAmount = 1080m);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private static readonly string[] Pages =
    [
        "/dashboard",
        "/orders",
        $"/orders/details/{TenantVisualWebHost.DetailOrderId}",
        "/reports",
        "/reports?section=platforms",
        "/reports?section=hours",
        "/reports?section=products",
        "/reports?section=durations",
        "/reports?section=opentime",
        "/reports?section=cancellations",
        "/settings/orders",
        "/settings/receipt-printer",
        "/settings/users",
        "/print-bridge/devices",
        "/print-bridge/setup"
    ];

    [Fact]
    public async Task NoPanelPage_ShowsArabicDigitsOrSeparators()
    {
        await using var browser = await BrowserAsync();
        foreach (var path in Pages)
        {
            await LoadAsync(browser, path, "document.readyState === 'complete'");
            await AssertLatinAsync(browser, path);
            if (path is "/dashboard" or "/orders" || path.StartsWith("/orders/details/", StringComparison.Ordinal))
                Assert.True(await browser.EvaluateAsync<bool>("document.body.textContent.includes('1,080.00')", Ct), $"{path}: no 1,080.00.");
        }
    }

    [Theory]
    [InlineData("board")]
    [InlineData("focus")]
    [InlineData("list")]
    public async Task TheLiveScreen_ShowsNoArabicDigitsOrSeparators(string view)
    {
        await using var browser = await BrowserAsync();
        await browser.AddScriptBeforePageScriptsAsync($"try {{ localStorage.setItem('Wasla.liveScreen.viewMode', '{view}'); }} catch (e) {{ }}", Ct);
        await LoadAsync(browser, "/orders/live-display",
            $"document.querySelectorAll('#ordersLiveScreenHost [data-order-id]').length >= 5 && document.querySelector('[data-live-screen-view=\"{view}\"]').getAttribute('aria-pressed') === 'true'");

        await AssertLatinAsync(browser, view);
        // The header's own clock: "8:23:05 م".
        Assert.Matches("^[0-9]{1,2}:[0-9]{2}:[0-9]{2} [صم]$", await browser.EvaluateAsync<string>("document.getElementById('ordersLiveDisplayLastUpdated').textContent.trim()", Ct));
    }

    /// <summary>No number of the page, its labels and its fields is written with Arabic digits, separators or percent signs.</summary>
    internal static async Task AssertLatinAsync(HeadlessChromium browser, string context)
    {
        var found = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const arabic = /[\u0660-\u066C\u06F0-\u06F9]/, found = [];
              const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
              for (let n = walker.nextNode(); n; n = walker.nextNode())
                if (!n.parentElement.closest('script, style, template') && arabic.test(n.data)) found.push(n.parentElement.className + ': ' + n.data.trim());
              for (const e of document.querySelectorAll('[title], [aria-label], [placeholder], [alt], input, textarea'))
                for (const text of [e.title, e.getAttribute('aria-label'), e.placeholder, e.alt, e.value])
                  if (typeof text === 'string' && arabic.test(text)) found.push(e.tagName + ' ' + e.className + ': ' + text);
              return found;
            })()
            """, TestContext.Current.CancellationToken);
        Assert.True(found.GetArrayLength() == 0, $"{context}: {found}");
    }

    private async Task<HeadlessChromium> BrowserAsync()
    {
        var browser = await _host.BrowserAsync("ar-SA", 1440, 900, mobile: false, Ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the Arabic number checks.");
        return browser;
    }

    private async Task LoadAsync(HeadlessChromium browser, string path, string ready)
    {
        await browser.NavigateAsync(new Uri(_host.BaseAddress, path), Ct);
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, Ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
        Assert.True(await browser.WaitForAsync(ready, Wait, Ct), $"{path} did not render. {_host.ServerErrors}");
        Assert.Equal("rtl", await browser.EvaluateAsync<string>("document.documentElement.dir", Ct));
    }
}
