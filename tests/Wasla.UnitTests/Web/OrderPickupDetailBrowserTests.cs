using System.Text.Json;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The Live Screen detail modal's side panel in a real headless browser, served by <see cref="TenantVisualWebHost"/>
/// with fictional orders: a "Gel Al" pickup shows one row with its pickup code and time beside a drawn bag icon, in place
/// of the address row (no address, no empty icon box); Trendyol GO's "Call: … · Code: …" keeps each label on the line
/// of its value. Checked in both reading directions, on a phone and in the dark theme. Same browser and CDN
/// prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrderPickupDetailBrowserTests : IAsyncLifetime
{
    private static readonly Guid PickupId = Guid.Parse("83400000-0000-4000-8000-0000000000e1");
    private static readonly Guid DeliveryId = Guid.Parse("83400000-0000-4000-8000-0000000000e2");
    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: Seed);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private const string PanelState = """
        (() => {
          const panel = document.querySelector('#ordersLiveDetailModal.show .wasla-live-detail__facts');
          const row = panel.querySelector('.wasla-live-detail__fact--pickup');
          const icon = row ? getComputedStyle(row, '::before') : null;
          const mask = icon ? (icon.maskImage || icon.webkitMaskImage || '') : '';
          const box = el => el ? el.getBoundingClientRect() : null;
          // A left-to-right value inside the label's span is laid out as its own fragment: one line means one top.
          const oneLine = el => [...el.getClientRects()].every((r, i, all) => Math.abs(r.top - all[0].top) <= 2);
          const parts = row ? [...row.querySelectorAll('.wasla-order-pickup__part')] : [];
          const label = row ? row.querySelector('dt') : null;
          const p = box(panel);
          return {
            rows: panel.querySelectorAll('.wasla-live-detail__fact--pickup').length,
            addressRows: panel.querySelectorAll('.wasla-live-detail__fact--address').length,
            iconDrawn: mask.indexOf('url(') >= 0,
            iconWidth: icon ? parseFloat(icon.width) : 0,
            code: row && row.querySelector('[data-pickup-code] bdi') ? row.querySelector('[data-pickup-code] bdi').textContent : null,
            hasTime: !!(row && row.querySelector('[data-pickup-time]')),
            labelHidden: !!label && box(label).width <= 1,
            partsKeepTheirLine: parts.length > 0 && parts.every(oneLine),
            insidePanel: !row || (box(row).left >= p.left - 0.5 && box(row).right <= p.right + 0.5),
            sideways: document.documentElement.scrollWidth - window.innerWidth
          };
        })()
        """;

    private const string CallState = """
        (() => {
          const line = document.querySelector('#ordersLiveDetailModal.show [data-order-call-line]');
          const parts = [...line.querySelectorAll('.wasla-order-call__part')];
          const oneLine = el => [...el.getClientRects()].every((r, i, all) => Math.abs(r.top - all[0].top) <= 2);
          return {
            parts: parts.length,
            singleLineParts: parts.every(oneLine),
            codeWithItsLabel: (() => {
              const code = line.querySelector('[data-order-call-code]');
              const label = code.parentElement.querySelector('.wasla-order-call__label');
              return Math.abs(code.getBoundingClientRect().top - label.getBoundingClientRect().top) <= 4;
            })()
          };
        })()
        """;

    [Theory]
    [InlineData("tr-TR", 1440, 900, "light")]
    [InlineData("tr-TR", 1440, 900, "dark")]
    [InlineData("ar-SA", 1440, 900, "light")]
    [InlineData("ru-RU", 1024, 768, "dark")]
    [InlineData("tr-TR", 390, 844, "light")]
    [InlineData("ar-SA", 390, 844, "dark")]
    public async Task APickup_ShowsOnePickupRowWithItsIcon_AndNoAddressRow(string culture, int width, int height, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, height, theme, ct);
        await OpenAsync(browser, PickupId, ct);

        var state = await browser.EvaluateAsync<JsonElement>(PanelState, ct);
        Assert.True(state.GetProperty("rows").GetInt32() == 1, $"{culture} {width}px {theme}: {state}");
        Assert.Equal(0, state.GetProperty("addressRows").GetInt32());
        Assert.True(state.GetProperty("iconDrawn").GetBoolean(), $"{culture} {width}px {theme}: the pickup row has no icon, an empty box is painted: {state}");
        Assert.True(state.GetProperty("iconWidth").GetDouble() > 0, $"{culture} {width}px {theme}: {state}");
        Assert.Equal("Q-7314", state.GetProperty("code").GetString());
        Assert.True(state.GetProperty("hasTime").GetBoolean(), $"{culture} {width}px {theme}: {state}");
        Assert.True(state.GetProperty("labelHidden").GetBoolean(), $"{culture} {width}px {theme}: the row's term is visible: {state}");
        Assert.True(state.GetProperty("partsKeepTheirLine").GetBoolean(), $"{culture} {width}px {theme}: a pickup label left its value: {state}");
        Assert.True(state.GetProperty("insidePanel").GetBoolean(), $"{culture} {width}px {theme}: the row leaves the panel: {state}");
        Assert.True(state.GetProperty("sideways").GetDouble() <= 0, $"{culture} {width}px {theme}: the page scrolls sideways: {state}");
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("tr-TR", 1440, 900)]
    [InlineData("ar-SA", 1440, 900)]
    [InlineData("ru-RU", 1024, 768)]
    [InlineData("tr-TR", 390, 844)]
    public async Task ADeliveryCallLine_KeepsTheCodeWithItsLabel(string culture, int width, int height)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, height, "light", ct);
        await OpenAsync(browser, DeliveryId, ct);

        var panel = await browser.EvaluateAsync<JsonElement>(PanelState, ct);
        Assert.Equal(0, panel.GetProperty("rows").GetInt32());
        Assert.Equal(1, panel.GetProperty("addressRows").GetInt32());

        var call = await browser.EvaluateAsync<JsonElement>(CallState, ct);
        Assert.Equal(2, call.GetProperty("parts").GetInt32());
        Assert.True(call.GetProperty("singleLineParts").GetBoolean(), $"{culture} {width}px: a call label and its value broke apart: {call}");
        Assert.True(call.GetProperty("codeWithItsLabel").GetBoolean(), $"{culture} {width}px: the code is not on the line of its label: {call}");
        Assert.Null(_host.ServerErrors);
    }

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, int height, string theme, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync(culture, width, height, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the order detail checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, ct);
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>(
                $"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); localStorage.setItem('Wasla.liveScreen.viewMode', 'board'); return true; }})()", ct);
        });
    }

    private async Task OpenAsync(HeadlessChromium browser, Guid orderId, CancellationToken ct)
    {
        var url = new Uri(_host.BaseAddress, "/orders/live-display");
        try { await browser.NavigateAsync(url, ct); }
        catch (TimeoutException) { await browser.NavigateAsync(url, ct); }
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", TimeSpan.FromSeconds(15), ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
        Assert.True(await browser.WaitForAsync(
            $"!!(window.WaslaOrders && window.WaslaOrders.liveDetailModal) && !!document.querySelector('#ordersLiveScreenHost [data-order-id=\"{orderId}\"]')",
            TimeSpan.FromSeconds(15), ct), (_host.ServerErrors ?? "") + " The Live Screen did not render the seeded orders.");
        await browser.EvaluateAsync<bool>($"(() => {{ window.WaslaOrders.liveDetailModal.open('{orderId}', null); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('#ordersLiveDetailModal.show .wasla-live-detail[data-order-id=\"{orderId}\"]') && !document.querySelector('#ordersLiveDetailModal.fade:not(.show)')",
            TimeSpan.FromSeconds(10), ct), (_host.ServerErrors ?? "") + $" The detail modal did not open for {orderId}.");
        await Task.Delay(350, ct);
    }

    private static void Seed(TenantDbContext db, DateTime now)
    {
        var pickup = Order(PickupId, "TY-34001", now.AddMinutes(-12), OrderStatus.ReadyForPickup, "Invoiced", string.Empty, null);
        pickup.FulfillmentMode = OrderFulfillmentMode.CustomerPickup;
        pickup.PickupCode = "Q-7314";
        pickup.PickupAt = now.AddMinutes(10);
        var delivery = Order(DeliveryId, "TY-34002", now.AddMinutes(-6), OrderStatus.Preparing, "Picking",
            "Kurgu Sokak 3, Moda, Kadıköy / İstanbul", "12345678901");
        delivery.FulfillmentMode = OrderFulfillmentMode.PlatformCourier;
        db.Orders.AddRange(pickup, delivery);
    }

    private static Order Order(Guid id, string code, DateTime receivedAt, OrderStatus status, string platformStatus, string address, string? callCode) => new()
    {
        Id = id,
        Platform = FoodPlatform.TrendyolYemek,
        ExternalOrderId = code,
        ExternalOrderCode = code,
        IdempotencyKey = $"{FoodPlatform.TrendyolYemek}:{code}",
        StoreId = TenantVisualWebHost.StoreIdOf(FoodPlatform.TrendyolYemek),
        SupplierId = TenantVisualWebHost.SupplierIdOf(FoodPlatform.TrendyolYemek),
        InternalStatus = status,
        PlatformStatus = platformStatus,
        CustomerName = "Kurgu Müşteri",
        CustomerPhone = "0850 000 00 00",
        CustomerAddress = address,
        CustomerCallCode = callCode,
        TotalAmount = 120m,
        PaymentMethod = PaymentMethod.OnlinePayment,
        PaymentStatus = PaymentStatus.Paid,
        CreatedAtPlatform = receivedAt,
        ReceivedAt = receivedAt,
        AcceptedAt = receivedAt.AddMinutes(1),
        ChangeVersion = 1,
        RawPayloadJson = "{}",
        Items = [new OrderItem { ProductName = "Kurgu Menü", Quantity = 1, UnitPrice = 120m, TotalPrice = 120m }]
    };
}
