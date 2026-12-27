using System.Text.Json;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-352 in a real headless browser, served by <see cref="TenantVisualWebHost"/> with a fictional order: an ingredient
/// the customer removed reads "- Soğan (çıkarıldı)" on a line of its own under what was added, on the order details page,
/// a Board card and the Live Screen detail. Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrderRemovedIngredientBrowserTests : IAsyncLifetime
{
    private static readonly Guid OrderId = Guid.Parse("83520000-0000-4000-8000-0000000000e1");
    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: Seed);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    /// <summary>The texts of the shown elements, and whether each removed one starts below the one before it and ends above the next.</summary>
    private static string Lines(string selector) => $$"""
        (() => {
          const all = [...document.querySelectorAll('{{selector}}')].filter(e => e.getClientRects().length);
          const box = el => el.getBoundingClientRect();
          return {
            texts: all.map(e => e.textContent.replace(/\s+/g, ' ').trim()),
            ownLine: all.every((e, i) => i === 0 || !(e.textContent.trim().startsWith('-') || all[i - 1].textContent.trim().startsWith('-'))
              || box(e).top >= box(all[i - 1]).bottom - 1),
            visible: all.every(e => box(e).height > 0 && e.scrollHeight <= e.clientHeight + 1 || getComputedStyle(e).display === 'inline'),
            sideways: document.documentElement.scrollWidth - window.innerWidth
          };
        })()
        """;

    /// <summary>For a failure message: tells an answer still awaited, a failed load and a window that never opened apart.</summary>
    private const string DetailModalState = """
        (() => {
          const modal = document.getElementById('ordersLiveDetailModal'), body = document.getElementById('ordersLiveDetailModalBody');
          return (modal?.classList.contains('show') ? 'open' : 'not open') + (window.bootstrap ? '' : ', Bootstrap script missing')
            + ', text "' + (body?.innerText ?? '').replace(/\s+/g, ' ').trim().slice(0, 300) + '"';
        })()
        """;

    [Theory]
    [InlineData("tr-TR", 1440, 900)]
    [InlineData("ar-SA", 1440, 900)]
    [InlineData("tr-TR", 390, 844)]
    public async Task ARemovedIngredient_HasItsOwnLineWithAMinus_OnEveryScreen(string culture, int width, int height)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await _host.BrowserAsync(culture, width, height, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the removed ingredient checks.");

        await browser.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
        await browser.EvaluateAsync<bool>("(() => { localStorage.clear(); localStorage.setItem('Wasla.liveScreen.viewMode', 'board'); return true; })()", ct);

        await browser.NavigateAsync(new Uri(_host.BaseAddress, $"/orders/details/{OrderId}"), ct);
        await RequireBootstrapAsync(browser, ct);
        var details = await browser.EvaluateAsync<JsonElement>(Lines(".wasla-od-item__options > li"), ct);
        var texts = Texts(details);
        Assert.Equal(4, texts.Length);
        Assert.StartsWith("+ Cheddar (+", texts[0], StringComparison.Ordinal);
        Assert.Equal(["- Soğan (çıkarıldı)", "- Turşu (çıkarıldı)", "+ Kola"], texts[1..]);
        AssertLayout(details, $"details {culture} {width}px");
        await AssertRedAsync(browser, ".wasla-od-item__options > li", [false, true, true, false], ct);
        await SaveScreenshotAsync(browser, $"removed-details-{width}-{culture}", ct);

        await browser.NavigateAsync(new Uri(_host.BaseAddress, "/orders/live-display"), ct);
        await RequireBootstrapAsync(browser, ct);
        Assert.True(await browser.WaitForAsync(
            $"!!(window.WaslaOrders && window.WaslaOrders.liveDetailModal) && !!document.querySelector('#ordersLiveScreenHost [data-order-id=\"{OrderId}\"] .wasla-live-screen-card__options')",
            TimeSpan.FromSeconds(15), ct), (_host.ServerErrors ?? "") + " The Board did not render the seeded order.");
        var card = await browser.EvaluateAsync<JsonElement>(Lines($"#ordersLiveScreenHost [data-order-id=\"{OrderId}\"] .wasla-live-screen-card__options"), ct);
        Assert.Equal(["Cheddar", "- Soğan (çıkarıldı)", "- Turşu (çıkarıldı)", "Kola"], Texts(card));
        AssertLayout(card, $"board {culture} {width}px");
        await AssertRedAsync(browser, $"#ordersLiveScreenHost [data-order-id=\"{OrderId}\"] .wasla-live-screen-card__options", [false, true, true, false], ct);
        await SaveScreenshotAsync(browser, $"removed-board-{width}-{culture}", ct);

        await browser.EvaluateAsync<bool>($"(() => {{ window.WaslaOrders.liveDetailModal.open('{OrderId}', null); return true; }})()", ct);
        // As long as the driver gives a page to load: in one slow CI run the options were not there after 10 seconds.
        var opened = await browser.WaitForAsync(
            "!!document.querySelector('#ordersLiveDetailModal.show .wasla-live-detail__options > li')", HeadlessChromium.NavigationTimeout, ct);
        Assert.True(opened, $"{_host.ServerErrors} The detail modal did not show the order's options: {await browser.EvaluateAsync<string>(DetailModalState, ct)}");
        var panel = await browser.EvaluateAsync<JsonElement>(Lines("#ordersLiveDetailModal .wasla-live-detail__options > li"), ct);
        Assert.Equal(["- Soğan (çıkarıldı)", "- Turşu (çıkarıldı)", "Kola"], Texts(panel)[1..]);
        AssertLayout(panel, $"panel {culture} {width}px");
        await AssertRedAsync(browser, "#ordersLiveDetailModal .wasla-live-detail__options > li", [false, true, true, false], ct);
        await SaveScreenshotAsync(browser, $"removed-panel-{width}-{culture}", ct);

        await browser.EvaluateAsync<bool>("(() => { localStorage.setItem('Wasla.liveScreen.viewMode', 'focus'); return true; })()", ct);
        await browser.NavigateAsync(new Uri(_host.BaseAddress, "/orders/live-display"), ct);
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('[data-focus-select][data-order-id=\"{OrderId}\"]')", TimeSpan.FromSeconds(15), ct), "Focus did not list the order.");
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('[data-focus-select][data-order-id=\"{OrderId}\"]').click(); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#ordersLiveFocusDetail .wasla-focus-item__options--removed > li')", HeadlessChromium.NavigationTimeout, ct), "The Focus panel did not show the removed ingredients.");
        await AssertRedAsync(browser, "#ordersLiveFocusDetail .wasla-focus-item__options > li", [false, false, true, true], ct);
        await SaveScreenshotAsync(browser, $"removed-focus-{width}-{culture}", ct);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// What was removed, and only that, is red in both themes (owner, 2026-12-27), readable on what is behind it: the
    /// nearest ground, or the tint of a New order's Board card.
    /// </summary>
    private static async Task AssertRedAsync(HeadlessChromium browser, string selector, bool[] removed, CancellationToken ct)
    {
        foreach (var theme in new[] { "light", "dark" })
        {
            var state = await browser.EvaluateAsync<JsonElement>($$"""
                (async () => {
                  document.documentElement.setAttribute('data-bs-theme', '{{theme}}');
                  document.documentElement.getAnimations({ subtree: true }).forEach(a => { try { a.finish(); } catch { a.cancel(); } });
                  await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));
                  const context = Object.assign(document.createElement('canvas'), { width: 1, height: 1 }).getContext('2d', { willReadFrequently: true });
                  const rgba = c => { context.clearRect(0, 0, 1, 1); context.fillStyle = c; context.fillRect(0, 0, 1, 1); return [...context.getImageData(0, 0, 1, 1).data]; };
                  const probe = document.body.appendChild(document.createElement('i'));
                  probe.style.color = '{{theme}}' === 'dark' ? 'var(--color-danger)' : '#a3302b';
                  const red = getComputedStyle(probe).color;
                  probe.remove();
                  const ground = el => {
                    for (let at = el; at; at = at.parentElement) {
                      const tint = getComputedStyle(at, '::before');
                      const layers = tint.content !== 'none' && tint.position === 'absolute' && tint.zIndex === '-1' ? [tint, getComputedStyle(at)] : [getComputedStyle(at)];
                      const colour = layers.map(l => rgba(l.backgroundColor)).find(c => c[3] === 255);
                      if (colour) return colour;
                    }
                    return [255, 255, 255, 255];
                  };
                  const lum = c => c.slice(0, 3).map(v => v / 255).map(v => v <= .03928 ? v / 12.92 : ((v + .055) / 1.055) ** 2.4).reduce((s, v, i) => s + v * [.2126, .7152, .0722][i], 0);
                  const contrast = el => { const [a, b] = [lum(rgba(getComputedStyle(el).color)), lum(ground(el))].sort((x, y) => y - x); return (a + .05) / (b + .05); };
                  const all = [...document.querySelectorAll('{{selector}}')].filter(e => e.getClientRects().length);
                  return { red: all.map(e => getComputedStyle(e).color === red), contrast: all.filter(e => getComputedStyle(e).color === red).map(contrast), grounds: all.map(e => ground(e).join()) };
                })()
                """, ct);
            Assert.Equal(removed, state.GetProperty("red").EnumerateArray().Select(r => r.GetBoolean()));
            Assert.All(state.GetProperty("contrast").EnumerateArray(), c => Assert.True(c.GetDouble() >= 4.5, $"{selector} {theme}: {state}"));
            await SaveScreenshotAsync(browser, $"red-{theme}-{(selector.Contains("Host", StringComparison.Ordinal) ? "board" : selector.Contains("Modal", StringComparison.Ordinal) ? "dialog" : selector.Contains("Focus", StringComparison.Ordinal) ? "focus" : "details")}-{await browser.EvaluateAsync<int>("window.innerWidth", ct)}-{await browser.EvaluateAsync<string>("document.documentElement.dir || 'ltr'", ct)}", ct);
            TestContext.Current.SendDiagnosticMessage($"{selector} {theme}: {state}");
        }

        await browser.EvaluateAsync<bool>("(document.documentElement.setAttribute('data-bs-theme', 'light'), true)", ct);
    }

    private static string[] Texts(JsonElement state) => [.. state.GetProperty("texts").EnumerateArray().Select(t => t.GetString()!)];

    private static void AssertLayout(JsonElement state, string where)
    {
        Assert.True(state.GetProperty("ownLine").GetBoolean(), $"{where}: a removed ingredient shares a line: {state}");
        Assert.True(state.GetProperty("visible").GetBoolean(), $"{where}: an option is cut: {state}");
        Assert.True(state.GetProperty("sideways").GetDouble() <= 0, $"{where}: the page scrolls sideways: {state}");
    }

    /// <summary>Saves the viewport as a PNG when WASLA_TEST_SCREENSHOTS names a folder; otherwise does nothing.</summary>
    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }

    private static async Task RequireBootstrapAsync(HeadlessChromium browser, CancellationToken ct)
    {
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", TimeSpan.FromSeconds(15), ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
    }

    private static void Seed(TenantDbContext db, DateTime now) => db.Orders.Add(new Order
    {
        Id = OrderId,
        Platform = FoodPlatform.TrendyolYemek,
        ExternalOrderId = "TY-35201",
        ExternalOrderCode = "TY-35201",
        IdempotencyKey = $"{FoodPlatform.TrendyolYemek}:TY-35201",
        StoreId = TenantVisualWebHost.StoreIdOf(FoodPlatform.TrendyolYemek),
        SupplierId = TenantVisualWebHost.SupplierIdOf(FoodPlatform.TrendyolYemek),
        InternalStatus = OrderStatus.New,
        PlatformStatus = "Created",
        CustomerName = "Kurgu Müşteri",
        CustomerPhone = "0850 000 00 00",
        CustomerAddress = "Kurgu Sokak 3, Moda, Kadıköy / İstanbul",
        TotalAmount = 275m,
        PaymentMethod = PaymentMethod.OnlinePayment,
        PaymentStatus = PaymentStatus.Paid,
        CreatedAtPlatform = now.AddMinutes(-3),
        ReceivedAt = now.AddMinutes(-3),
        ChangeVersion = 1,
        RawPayloadJson = "{}",
        Items =
        [
            new OrderItem
            {
                ProductName = "Kurgu Burger", Quantity = 1, UnitPrice = 275m, TotalPrice = 275m,
                Options =
                [
                    new OrderItemOption { Name = "Cheddar", Price = 25m, Sequence = 0 },
                    new OrderItemOption { Name = "Soğan (çıkarıldı)", Price = 0m, Sequence = 1 },
                    new OrderItemOption { Name = "Turşu (çıkarıldı)", Price = 0m, Sequence = 2 },
                    new OrderItemOption { Name = "Kola", Price = 0m, Sequence = 3 }
                ]
            }
        ]
    });
}
