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
        // Red in both themes, and only what was removed (owner, 2026-12-26).
        foreach (var (theme, red) in new[] { ("light", "rgb(163, 48, 43)"), ("dark", await DangerInkAsync(browser, ct)) })
        {
            var colours = await browser.EvaluateAsync<string[]>($$"""
                (() => {
                  document.documentElement.setAttribute('data-bs-theme', '{{theme}}');
                  return [...document.querySelectorAll('.wasla-od-item__options > li')].filter(e => e.getClientRects().length).map(e => getComputedStyle(e).color);
                })()
                """, ct);
            Assert.Equal([false, true, true, false], colours.Select(c => c == red));
        }

        await browser.EvaluateAsync<bool>("(document.documentElement.setAttribute('data-bs-theme', 'light'), true)", ct);
        await SaveScreenshotAsync(browser, $"removed-details-{width}-{culture}", ct);

        await browser.NavigateAsync(new Uri(_host.BaseAddress, "/orders/live-display"), ct);
        await RequireBootstrapAsync(browser, ct);
        Assert.True(await browser.WaitForAsync(
            $"!!(window.WaslaOrders && window.WaslaOrders.liveDetailModal) && !!document.querySelector('#ordersLiveScreenHost [data-order-id=\"{OrderId}\"] .wasla-live-screen-card__options')",
            TimeSpan.FromSeconds(15), ct), (_host.ServerErrors ?? "") + " The Board did not render the seeded order.");
        var card = await browser.EvaluateAsync<JsonElement>(Lines($"#ordersLiveScreenHost [data-order-id=\"{OrderId}\"] .wasla-live-screen-card__options"), ct);
        Assert.Equal(["Cheddar", "- Soğan (çıkarıldı)", "- Turşu (çıkarıldı)", "Kola"], Texts(card));
        AssertLayout(card, $"board {culture} {width}px");
        await SaveScreenshotAsync(browser, $"removed-board-{width}-{culture}", ct);

        await browser.EvaluateAsync<bool>($"(() => {{ window.WaslaOrders.liveDetailModal.open('{OrderId}', null); return true; }})()", ct);
        // As long as the driver gives a page to load: in one slow CI run the options were not there after 10 seconds.
        var opened = await browser.WaitForAsync(
            "!!document.querySelector('#ordersLiveDetailModal.show .wasla-live-detail__options > li')", HeadlessChromium.NavigationTimeout, ct);
        Assert.True(opened, $"{_host.ServerErrors} The detail modal did not show the order's options: {await browser.EvaluateAsync<string>(DetailModalState, ct)}");
        var panel = await browser.EvaluateAsync<JsonElement>(Lines("#ordersLiveDetailModal .wasla-live-detail__options > li"), ct);
        Assert.Equal(["- Soğan (çıkarıldı)", "- Turşu (çıkarıldı)", "Kola"], Texts(panel)[1..]);
        AssertLayout(panel, $"panel {culture} {width}px");
        await SaveScreenshotAsync(browser, $"removed-panel-{width}-{culture}", ct);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The night palette's danger colour, as the browser reports it.</summary>
    private static Task<string> DangerInkAsync(HeadlessChromium browser, CancellationToken ct) => browser.EvaluateAsync<string>("""
        (() => {
          document.documentElement.setAttribute('data-bs-theme', 'dark');
          const probe = document.body.appendChild(document.createElement('i'));
          probe.style.color = 'var(--color-danger)';
          const colour = getComputedStyle(probe).color;
          probe.remove();
          return colour;
        })()
        """, ct)!;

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
