using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-319: the steps after Ready on the Orders list, in a real headless browser against <see cref="TenantVisualWebHost"/>
/// with the mock platforms and fictional orders. "On its way" is offered for the restaurant's own courier only, and
/// "Delivered" for that courier and for a Yemeksepeti delivery, whose confirmation says that nothing is sent. The side
/// window and the order page offer the same steps; the Live Screen does not yet. With <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the screens are
/// saved as PNG. Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrderCourierStepsBrowserTests : IAsyncLifetime
{
    private static readonly Guid YemeksepetiReady = Id(1);
    private static readonly Guid YemeksepetiOnTheWay = Id(2);
    private static readonly Guid RiderReady = Id(3);
    private static readonly Guid RiderOnTheWay = Id(4);
    private static readonly Guid TrendyolReady = Id(5);
    private static readonly Guid TrendyolOnTheWay = Id(6);
    private static readonly Guid TrendyolCourierReady = Id(7);
    private static readonly Guid TrendyolCourierOnTheWay = Id(8);
    private static readonly Guid Preparing = Id(9);

    private TenantVisualWebHost _host = null!;

    private static Guid Id(int n) => Guid.Parse($"83190000-0000-4000-8000-{n:D12}");

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: Seed);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    /// <summary>
    /// Which order offers which step, in every culture, both themes and both layouts. The new buttons look like Mark ready,
    /// keep their text on one line inside the row, and the page does not scroll sideways.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1440, 900, "light")]
    [InlineData("tr-TR", 1440, 900, "dark")]
    [InlineData("en-US", 1024, 768, "light")]
    [InlineData("ar-SA", 1440, 900, "light")]
    [InlineData("ru-RU", 1024, 768, "dark")]
    [InlineData("tr-TR", 390, 844, "light")]
    [InlineData("tr-TR", 390, 844, "dark")]
    [InlineData("ar-SA", 390, 844, "light")]
    [InlineData("ru-RU", 360, 780, "light")]
    public async Task OnlyTheOrdersTheRestaurantReports_OfferAStep(string culture, int width, int height, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, height, theme, ct);
        await OpenListAsync(browser, ct);

        Assert.Equal(["hand-to-courier"], await ActionsAsync(browser, YemeksepetiReady, ct));
        Assert.Equal(["mark-delivered:delivery-in-wasla"], await ActionsAsync(browser, YemeksepetiOnTheWay, ct));
        Assert.Empty(await ActionsAsync(browser, RiderReady, ct));
        Assert.Equal(["mark-delivered:delivery-in-wasla"], await ActionsAsync(browser, RiderOnTheWay, ct));
        Assert.Equal(["hand-to-courier"], await ActionsAsync(browser, TrendyolReady, ct));
        Assert.Equal(["mark-delivered:delivery"], await ActionsAsync(browser, TrendyolOnTheWay, ct));
        Assert.Empty(await ActionsAsync(browser, TrendyolCourierReady, ct));
        Assert.Empty(await ActionsAsync(browser, TrendyolCourierOnTheWay, ct));

        var look = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const button = (id, action) => document.querySelector(`#ordersTableHost [data-order-action="${action}"][data-order-id="${id}"]`);
              const fill = b => { const s = getComputedStyle(b); return s.backgroundColor + ' ' + s.color; };
              const ready = button('{{Preparing}}', 'mark-ready');
              const added = [button('{{YemeksepetiReady}}', 'hand-to-courier'), button('{{YemeksepetiOnTheWay}}', 'mark-delivered'), button('{{TrendyolOnTheWay}}', 'mark-delivered')];
              return {
                ready: fill(ready),
                added: added.map(fill),
                heights: added.concat(ready).map(b => Math.round(b.getBoundingClientRect().height)),
                insideRow: added.every(b => { const r = b.closest('tr').getBoundingClientRect(), x = b.getBoundingClientRect(); return x.left >= r.left - 0.5 && x.right <= r.right + 0.5; }),
                sideways: document.documentElement.scrollWidth - window.innerWidth
              };
            })()
            """, ct);
        var where = $"{culture} {width}px {theme}: {look}";
        Assert.All(look.GetProperty("added").EnumerateArray(), a => Assert.Equal(look.GetProperty("ready").GetString(), a.GetString()));
        Assert.True(look.GetProperty("heights").EnumerateArray().Select(h => h.GetInt32()).Distinct().Count() == 1, where);
        Assert.True(look.GetProperty("insideRow").GetBoolean(), where);
        Assert.True(look.GetProperty("sideways").GetDouble() <= 0, where);
        await SaveScreenshotAsync(browser, $"liste-{culture}-{theme}-{width}", ct);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// A whole order from the list: "Yola çıktı" asks and moves the order on, its row then offers "Teslim edildi", and that
    /// ends it. Each step is one request. The second question says whether the platform is told.
    /// </summary>
    [Theory]
    [InlineData(1440, 900, true)]
    [InlineData(1440, 900, false)]
    [InlineData(390, 844, true)]
    public async Task AnOwnCourierOrder_GoesFromReadyToDelivered_FromTheList(int width, int height, bool yemeksepeti)
    {
        var ct = TestContext.Current.CancellationToken;
        var orderId = yemeksepeti ? YemeksepetiReady : TrendyolReady;
        var name = yemeksepeti ? "yemeksepeti" : "trendyol";
        await using var browser = await BrowserAsync("tr-TR", width, height, "light", ct);
        await OpenListAsync(browser, ct);

        await PressAsync(browser, "hand-to-courier", orderId, ct);
        var leaving = await DialogAsync(browser, ct);
        Assert.Equal("Kurye siparişle yola çıktı mı?", leaving.GetProperty("title").GetString());
        Assert.Contains("platforma yola çıktığı bildirilir", leaving.GetProperty("text").GetString());
        Assert.Equal("Yola çıktı", leaving.GetProperty("confirm").GetString());
        await SaveScreenshotAsync(browser, $"soru-yola-cikti-{name}-{width}", ct);
        Assert.Equal(OrderStatus.ReadyForPickup, (await ReadAsync(orderId, ct)).InternalStatus);
        await AcceptAsync(browser, ct);
        await WaitStatusAsync(orderId, OrderStatus.OnTheWay, ct);
        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('#ordersTableHost [data-order-action=\"mark-delivered\"][data-order-id=\"{orderId}\"]')", TimeSpan.FromSeconds(10), ct),
            "The row did not offer Delivered after the courier left.");
        await SaveScreenshotAsync(browser, $"yolda-{name}-{width}", ct);

        await PressAsync(browser, "mark-delivered", orderId, ct);
        var delivering = await DialogAsync(browser, ct);
        Assert.Equal("Sipariş müşteriye teslim edildi mi?", delivering.GetProperty("title").GetString());
        Assert.Contains(
            yemeksepeti ? "yalnızca Wasla'da tamamlanır. Platforma bir şey gönderilmez" : "platforma teslim edildiği bildirilir",
            delivering.GetProperty("text").GetString());
        await SaveScreenshotAsync(browser, $"soru-teslim-edildi-{name}-{width}", ct);
        await AcceptAsync(browser, ct);
        await WaitStatusAsync(orderId, OrderStatus.Delivered, ct);
        Assert.True(await browser.WaitForAsync(
            $"!document.querySelector('#ordersTableHost [data-order-action][data-order-id=\"{orderId}\"]')", TimeSpan.FromSeconds(10), ct),
            "The delivered order still offers a step.");
        await SaveScreenshotAsync(browser, $"teslim-edildi-{name}-{width}", ct);

        Assert.Equal(
            [$"/orders/{orderId}/hand-to-courier", $"/orders/{orderId}/mark-delivered"],
            await browser.EvaluateAsync<string[]>("window.__posts", ct));
        Assert.NotNull((await ReadAsync(orderId, ct)).DeliveredAt);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// The order moved on after the list was read (here it was cancelled): the step is refused, says so, and changes
    /// nothing.
    /// </summary>
    [Fact]
    public async Task AStepOnAnOrderThatMovedOn_IsRefusedAndChangesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", ct);
        await OpenListAsync(browser, ct);
        await PressAsync(browser, "mark-delivered", YemeksepetiOnTheWay, ct);
        await DialogAsync(browser, ct);
        await using (var db = await TenantDbAsync(ct))
        {
            await db.Orders.Where(o => o.Id == YemeksepetiOnTheWay)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.Cancelled), ct);
        }

        await AcceptAsync(browser, ct);

        Assert.True(await browser.WaitForAsync("window.__posts.length === 1 && !!document.querySelector('.wasla-toast, .wasla-alert')", TimeSpan.FromSeconds(10), ct),
            "The refusal was not shown.");
        var order = await ReadAsync(YemeksepetiOnTheWay, ct);
        Assert.Equal(OrderStatus.Cancelled, order.InternalStatus);
        Assert.Null(order.DeliveredAt);
    }

    /// <summary>
    /// The side window and the order page offer the steps the list offers, in the colour of Mark ready, and say who reports
    /// the rest where they offer none.
    /// </summary>
    [Theory]
    [InlineData(1440, 900, "light")]
    [InlineData(1440, 900, "dark")]
    [InlineData(390, 844, "light")]
    public async Task TheOrderDetails_OfferTheStepsOfTheList(int width, int height, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", width, height, theme, ct);
        var cases = new (Guid Id, string Expected)[]
        {
            (Preparing, "mark-ready"), (YemeksepetiReady, "hand-to-courier"), (YemeksepetiOnTheWay, "mark-delivered:delivery-in-wasla"),
            (RiderReady, "idle"), (RiderOnTheWay, "mark-delivered:delivery-in-wasla"), (TrendyolReady, "hand-to-courier"),
            (TrendyolOnTheWay, "mark-delivered:delivery"), (TrendyolCourierReady, "idle"), (TrendyolCourierOnTheWay, "idle")
        };
        string Offered(string scope) => $$"""
            (() => {
              const bar = [...document.querySelectorAll('{{scope}} [data-order-details-actions]')].find(e => e.getClientRects().length > 0);
              if (!bar) return null;
              const what = [...bar.querySelectorAll('[data-order-action]')]
                .map(b => b.getAttribute('data-order-action') + (b.hasAttribute('data-order-variant') ? ':' + b.getAttribute('data-order-variant') : ''))
                .concat(bar.querySelector('[data-od-idle]') ? ['idle'] : []).join(',');
              const button = bar.querySelector('[data-order-action]');
              return { what, fill: button ? getComputedStyle(button).backgroundColor : null };
            })()
            """;

        foreach (var page in new[] { true, false })
        {
            var fills = new HashSet<string>();
            foreach (var (id, expected) in cases)
            {
                await browser.NavigateAsync(new Uri(_host.BaseAddress, page ? $"/orders/details/{id:D}" : "/orders"), ct);
                if (!page)
                {
                    await browser.WaitForAsync("!!window.WaslaOrders && !!WaslaOrders.table", TimeSpan.FromSeconds(10), ct);
                    await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('#ordersTableHost a[href*=\"{id:D}\"]').click(); return true; }})()", ct);
                }

                var scope = page ? "main" : "[data-order-window]";
                Assert.True(await browser.WaitForAsync($"{Offered(scope)}?.what === '{expected}'", TimeSpan.FromSeconds(10), ct),
                    $"{(page ? "page" : "window")} {id}: {await browser.EvaluateAsync<JsonElement?>(Offered(scope), ct)} is not {expected}. {_host.ServerErrors}");
                if (expected != "idle")
                    fills.Add((await browser.EvaluateAsync<JsonElement>(Offered(scope), ct)).GetProperty("fill").GetString()!);
                if (id == YemeksepetiReady || id == YemeksepetiOnTheWay)
                {
                    await Task.Delay(400, ct);
                    await SaveScreenshotAsync(browser, $"{(page ? "sayfa" : "pencere")}-{(id == YemeksepetiReady ? "yola-cikti" : "teslim-edildi")}-{theme}-{width}", ct);
                }
            }

            Assert.Equal([theme == "light" ? "rgb(42, 42, 40)" : "rgb(194, 83, 43)"], fills);
        }

        Assert.Null(_host.ServerErrors);
    }

    /// <summary>"Yola çıktı" and "Teslim edildi" pressed in the side window: the window and the list row both move on.</summary>
    [Fact]
    public async Task AnOwnCourierOrder_GoesFromReadyToDelivered_InTheSideWindow()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", ct);
        await OpenListAsync(browser, ct);
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('#ordersTableHost a[href*=\"{YemeksepetiReady:D}\"]').click(); return true; }})()", ct);
        string Button(string host, string action) => $"document.querySelector('{host} [data-order-action=\"{action}\"][data-order-id=\"{YemeksepetiReady}\"]')";

        Assert.True(await browser.WaitForAsync($"!!{Button("[data-order-window].show", "hand-to-courier")}", TimeSpan.FromSeconds(10), ct), "The window does not offer the step.");
        await browser.EvaluateAsync<bool>($"({Button("[data-order-window]", "hand-to-courier")}.click(), true)", ct);
        Assert.Equal("Yola çıktı", (await DialogAsync(browser, ct)).GetProperty("confirm").GetString());
        await AcceptAsync(browser, ct);
        await WaitStatusAsync(YemeksepetiReady, OrderStatus.OnTheWay, ct);
        Assert.True(await browser.WaitForAsync(
            $"!!{Button("[data-order-window].show", "mark-delivered")} && !!{Button("#ordersTableHost", "mark-delivered")}", TimeSpan.FromSeconds(10), ct),
            "The window and the row do not both offer Delivered.");

        await browser.EvaluateAsync<bool>($"({Button("[data-order-window]", "mark-delivered")}.click(), true)", ct);
        Assert.Contains("yalnızca Wasla'da tamamlanır", (await DialogAsync(browser, ct)).GetProperty("text").GetString());
        await AcceptAsync(browser, ct);
        await WaitStatusAsync(YemeksepetiReady, OrderStatus.Delivered, ct);
        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('[data-order-window].show [data-od-idle]') && !document.querySelector('[data-order-action][data-order-id=\"{YemeksepetiReady}\"]')",
            TimeSpan.FromSeconds(10), ct), "The delivered order still offers a step.");
        Assert.Equal(
            [$"/orders/{YemeksepetiReady}/hand-to-courier", $"/orders/{YemeksepetiReady}/mark-delivered"],
            await browser.EvaluateAsync<string[]>("window.__posts", ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The Live Screen and its detail window keep their buttons: these steps come to them later.</summary>
    [Fact]
    public async Task TheLiveScreen_DoesNotOfferTheStepsYet()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", ct);
        await browser.NavigateAsync(new Uri(_host.BaseAddress, "/orders/live-display"), ct);
        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('#ordersLiveScreenHost [data-order-action=\"mark-ready\"][data-order-id=\"{Preparing}\"]') && !!document.querySelector('#ordersLiveScreenHost [data-order-id=\"{YemeksepetiReady}\"]')",
            TimeSpan.FromSeconds(15), ct), (_host.ServerErrors ?? "") + " The Live Screen did not render the seeded orders.");
        const string steps = "document.querySelectorAll('[data-order-action=\"hand-to-courier\"], [data-order-action=\"mark-delivered\"]').length";
        Assert.Equal(0, await browser.EvaluateAsync<int>(steps, ct));

        foreach (var id in new[] { YemeksepetiReady, YemeksepetiOnTheWay, TrendyolOnTheWay })
        {
            await browser.NavigateAsync(new Uri(_host.BaseAddress, $"/orders/{id:D}/detail-panel"), ct);
            Assert.Equal(0, await browser.EvaluateAsync<int>(steps, ct));
        }

        Assert.Null(_host.ServerErrors);
    }

    private const string Recorder = """
        window.__posts = [];
        const realFetch = window.fetch.bind(window);
        window.fetch = (url, options) => {
          const text = String((url && url.url) || url);
          if (options && options.method === 'POST' && !text.includes('/hubs/')) window.__posts.push(new URL(text, location.href).pathname);
          return realFetch(url, options);
        };
        """;

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, int height, string theme, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync(culture, width, height, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the courier step checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, ct);
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>(
                $"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); localStorage.setItem('Wasla.liveScreen.viewMode', 'board'); return true; }})()", ct);
            await started.AddScriptBeforePageScriptsAsync(Recorder, ct);
        });
    }

    private async Task OpenListAsync(HeadlessChromium browser, CancellationToken ct)
    {
        await browser.NavigateAsync(new Uri(_host.BaseAddress, "/orders"), ct);
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", TimeSpan.FromSeconds(15), ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
        Assert.True(await browser.WaitForAsync(
            $"!!window.WaslaOrders && !!document.querySelector('#ordersTableHost [data-order-action=\"mark-ready\"][data-order-id=\"{Preparing}\"]')", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + " The Orders list did not render the seeded orders.");
    }

    /// <summary>The steps an order's row offers, each with its variant.</summary>
    private static Task<string[]> ActionsAsync(HeadlessChromium browser, Guid orderId, CancellationToken ct) =>
        browser.EvaluateAsync<string[]>($$"""
            [...document.querySelectorAll('#ordersTableHost [data-order-action][data-order-id="{{orderId}}"]')]
              .map(b => b.getAttribute('data-order-action') + (b.hasAttribute('data-order-variant') ? ':' + b.getAttribute('data-order-variant') : ''))
            """, ct);

    private static async Task PressAsync(HeadlessChromium browser, string action, Guid orderId, CancellationToken ct) =>
        Assert.True(await browser.EvaluateAsync<bool>($$"""
            (() => { const b = document.querySelector('#ordersTableHost [data-order-action="{{action}}"][data-order-id="{{orderId}}"]'); if (!b) return false; b.scrollIntoView({ block: 'center' }); b.click(); return true; })()
            """, ct), $"No {action} for {orderId}.");

    private static async Task<JsonElement> DialogAsync(HeadlessChromium browser, CancellationToken ct)
    {
        Assert.True(await browser.WaitForAsync(
            "!!document.querySelector('#waslaConfirmDialog.show') && document.activeElement === document.querySelector('[data-wasla-confirm-accept]')",
            TimeSpan.FromSeconds(5), ct), "The confirmation dialog did not open.");
        await Task.Delay(350, ct);
        return await browser.EvaluateAsync<JsonElement>("""
            (() => ({
              title: document.querySelector('[data-wasla-confirm-title]').textContent,
              text: document.querySelector('#waslaConfirmDialog').textContent,
              confirm: document.querySelector('[data-wasla-confirm-accept]').textContent.trim()
            }))()
            """, ct);
    }

    /// <summary>Presses the confirm button until the dialog takes it (it ignores activation for a moment after opening).</summary>
    private static async Task AcceptAsync(HeadlessChromium browser, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var taken = await browser.EvaluateAsync<bool>("""
                (() => {
                  const a = document.querySelector('[data-wasla-confirm-accept]');
                  if (!document.querySelector('#waslaConfirmDialog.show') || a.hidden || a.disabled) return true;
                  a.click();
                  return !document.querySelector('#waslaConfirmDialog.show') || a.disabled;
                })()
                """, ct);
            if (taken) break;
            await Task.Delay(50, ct);
        }

        Assert.True(await browser.WaitForAsync("!document.querySelector('.modal.show, .modal-backdrop')", TimeSpan.FromSeconds(5), ct), "The dialog did not close.");
    }

    private async Task WaitStatusAsync(Guid orderId, OrderStatus expected, CancellationToken ct)
    {
        var status = OrderStatus.New;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            status = (await ReadAsync(orderId, ct)).InternalStatus;
            if (status == expected)
                return;
            await Task.Delay(100, ct);
        }

        Assert.Fail($"The order is {status}, not {expected}. {_host.ServerErrors}");
    }

    private async Task<Order> ReadAsync(Guid orderId, CancellationToken ct)
    {
        await using var db = await TenantDbAsync(ct);
        return await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, ct);
    }

    private Task<TenantDbContext> TenantDbAsync(CancellationToken ct) =>
        _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);

    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS") is not { Length: > 0 } folder)
            return;
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"was-319-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }

    private static void Seed(TenantDbContext db, DateTime now) => db.Orders.AddRange(
        Order(Preparing, FoodPlatform.Yemeksepeti, "YS-31909", OrderStatus.Preparing, OrderFulfillmentMode.RestaurantCourier, now.AddSeconds(-10)),
        Order(YemeksepetiReady, FoodPlatform.Yemeksepeti, "YS-31901", OrderStatus.ReadyForPickup, OrderFulfillmentMode.RestaurantCourier, now.AddSeconds(-20)),
        Order(YemeksepetiOnTheWay, FoodPlatform.Yemeksepeti, "YS-31902", OrderStatus.OnTheWay, OrderFulfillmentMode.RestaurantCourier, now.AddSeconds(-30)),
        Order(TrendyolReady, FoodPlatform.TrendyolYemek, "TY-31905", OrderStatus.ReadyForPickup, OrderFulfillmentMode.RestaurantCourier, now.AddSeconds(-40)),
        Order(TrendyolOnTheWay, FoodPlatform.TrendyolYemek, "TY-31906", OrderStatus.OnTheWay, OrderFulfillmentMode.RestaurantCourier, now.AddSeconds(-50)),
        Order(RiderReady, FoodPlatform.Yemeksepeti, "YS-31903", OrderStatus.ReadyForPickup, OrderFulfillmentMode.PlatformCourier, now.AddSeconds(-60)),
        Order(RiderOnTheWay, FoodPlatform.Yemeksepeti, "YS-31904", OrderStatus.OnTheWay, OrderFulfillmentMode.PlatformCourier, now.AddSeconds(-70)),
        Order(TrendyolCourierReady, FoodPlatform.TrendyolYemek, "TY-31907", OrderStatus.ReadyForPickup, OrderFulfillmentMode.PlatformCourier, now.AddSeconds(-80)),
        Order(TrendyolCourierOnTheWay, FoodPlatform.TrendyolYemek, "TY-31908", OrderStatus.OnTheWay, OrderFulfillmentMode.PlatformCourier, now.AddSeconds(-90)));

    private static Order Order(Guid id, FoodPlatform platform, string code, OrderStatus status, OrderFulfillmentMode mode, DateTime placedAt) => new()
    {
        Id = id,
        Platform = platform,
        ExternalOrderId = code,
        ExternalOrderCode = code,
        IdempotencyKey = $"{platform}:{code}",
        StoreId = TenantVisualWebHost.StoreIdOf(platform),
        SupplierId = TenantVisualWebHost.SupplierIdOf(platform),
        InternalStatus = status,
        PlatformStatus = "Created",
        FulfillmentMode = mode,
        CustomerName = "Kurgu Müşteri",
        CustomerPhone = "0850 000 00 00",
        CustomerAddress = "Kurgu Sokak 3, Moda, Kadıköy / İstanbul",
        TotalAmount = 210m,
        PaymentMethod = PaymentMethod.OnlinePayment,
        PaymentStatus = PaymentStatus.Paid,
        CreatedAtPlatform = placedAt,
        ReceivedAt = placedAt,
        AcceptedAt = placedAt,
        ChangeVersion = 1,
        RawPayloadJson = "{}",
        Items = [new OrderItem { ProductName = "Kurgu Menü", Quantity = 1, UnitPrice = 210m, TotalPrice = 210m }]
    };
}
