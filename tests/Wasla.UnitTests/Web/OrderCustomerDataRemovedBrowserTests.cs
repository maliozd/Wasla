using System.Text.Json;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-369: the short text in place of a removed customer in a real headless browser, whole, readable and inside its area
/// at desktop and phone widths, in Arabic and in the night theme (its words are checked in
/// <see cref="OrderCustomerDataRemovedWebTests"/>). With <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the pages are saved as
/// PNG. Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrderCustomerDataRemovedBrowserTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: CustomerDataRemovedSeed.Orders);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("tr-TR", 390, "light")]
    [InlineData("ar-SA", 1440, "dark")]
    [InlineData("ru-RU", 390, "dark")]
    public async Task TheText_IsWholeAndReadable(string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, theme, ct);

        await LoadAsync(browser, $"/orders/details/{CustomerDataRemovedSeed.Removed}", "[data-order-customer-removed]", ct);
        await AssertReadableAsync(browser, "[data-order-customer-removed]", ct);
        await SaveAsync(browser, $"siparis-sayfasi-{culture}-{width}-{theme}", ct);

        // The side window of the Orders list.
        await LoadAsync(browser, "/orders?startDate=2020-01-01", $".wasla-orders-table a[href*='{CustomerDataRemovedSeed.Removed}']", ct);
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector(\".wasla-orders-table a[href*='{CustomerDataRemovedSeed.Removed}']\").click(); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync(Settled("[data-od-sheet] [data-order-customer-removed]"), Wait, ct), _host.ServerErrors);
        await AssertReadableAsync(browser, "[data-od-sheet] [data-order-customer-removed]", ct);
        await SaveAsync(browser, $"yan-pencere-{culture}-{width}-{theme}", ct);

        // On a phone the Panel's latest orders show no customer.
        if (width < 640)
        {
            Assert.Null(_host.ServerErrors);
            return;
        }

        await LoadAsync(browser, "/dashboard", "[data-customer-removed]", ct);
        await browser.EvaluateAsync<bool>("(() => { document.querySelector('[data-customer-removed]').scrollIntoView({ block: 'center' }); return true; })()", ct);
        await AssertReadableAsync(browser, "[data-customer-removed]", ct);
        await SaveAsync(browser, $"panel-{culture}-{width}-{theme}", ct);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The element is shown and has stopped moving: the same place in two frames.</summary>
    private static string Settled(string selector) => $$"""
        (() => {
          const e = document.querySelector("{{selector}}");
          if (!e || !e.getClientRects().length) return false;
          const at = JSON.stringify(e.getBoundingClientRect()), same = window.__was369At === at;
          window.__was369At = at;
          return same;
        })()
        """;

    /// <summary>Shown inside the window, whole, and in a colour that stands out from its background.</summary>
    private static async Task AssertReadableAsync(HeadlessChromium browser, string selector, CancellationToken ct)
    {
        var state = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              // The order page holds its phone layout beside the desktop one; only one of them is shown.
              const shown = [...document.querySelectorAll("{{selector}}")].filter(x => x.getClientRects().length);
              if (shown.length !== 1) return { shown: shown.length, inside: false, whole: false, contrast: 0, page: true };
              const e = shown[0], box = e.getBoundingClientRect();
              const rgb = c => (c.match(/[\d.]+/g) || []).map(Number);
              const light = ([r, g, b]) => { const f = v => (v /= 255) <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; return 0.2126 * f(r) + 0.7152 * f(g) + 0.0722 * f(b); };
              let ground = e; while (ground && (rgb(getComputedStyle(ground).backgroundColor)[3] ?? 1) === 0) ground = ground.parentElement;
              const [a, b] = [light(rgb(getComputedStyle(e).color)), light(rgb(getComputedStyle(ground || document.body).backgroundColor))].sort((x, y) => y - x);
              return { inside: box.width > 0 && box.left >= 0 && box.right <= innerWidth + 0.5, whole: e.scrollWidth <= e.clientWidth || getComputedStyle(e).display === 'inline',
                contrast: (a + 0.05) / (b + 0.05), page: document.documentElement.scrollWidth <= document.documentElement.clientWidth };
            })()
            """, ct);
        Assert.True(state.GetProperty("page").GetBoolean(), $"The page scrolls sideways. {state}");
        Assert.True(state.GetProperty("contrast").GetDouble() >= 4.5, $"Low contrast. {state}");
        Assert.True(state.GetProperty("inside").GetBoolean(), $"The text is not inside the window. {state}");
        Assert.True(state.GetProperty("whole").GetBoolean(), $"The text is cut. {state}");
    }

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, string theme, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync(culture, width, width < 992 ? 844 : 900, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the removed customer checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); return true; }})()", ct);
        });
    }

    private async Task LoadAsync(HeadlessChromium browser, string path, string selector, CancellationToken ct)
    {
        await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct);
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be measured.");
        Assert.True(await browser.WaitForAsync($"!!document.querySelector(\"{selector}\")", Wait, ct), $"{path} did not show the order. {_host.ServerErrors}");
    }

    private static async Task SaveAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS") is not { Length: > 0 } folder)
            return;
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }
}
