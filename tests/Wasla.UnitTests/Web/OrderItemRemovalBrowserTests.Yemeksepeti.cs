using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Infrastructure.Sync;
using Wasla.Integrations.Platform.Yemeksepeti;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Web;

// Yemeksepeti (WAS-375): the customer's choice in the dialog, and an order that waits for the platform's notice. The web host
// talks to FakeYemeksepetiMiddleware through the real client; the test brings the notices and the Worker's follow-up itself.
public sealed partial class OrderItemRemovalBrowserTests
{
    private static readonly YsProduct[] Basket =
    [
        new("y1", "Ayran", 2, 35m), new("y2", "Adana Kebap", 1, 320m), new("y3", "Çıtır Tavuk", 3, 95m, "REDUCE_QUANTITY"),
        new("y4", "Künefe", 1, 120m, "CALL_CUSTOMER_AND_REPLACE"), new("y5", "Mercimek Çorbası", 1, 110m, "CANCEL_ORDER"),
        new("y6", "Baklava", 1, 150m, HasCode: false)
    ];

    private readonly FakeYemeksepetiMiddleware _middleware = new();

    /// <summary>The host's switches; read by every request's own service, so a test sets them before it opens a page.</summary>
    private readonly IOptions<YemeksepetiOptions> _switches = Options.Create(new YemeksepetiOptions());

    [Theory]
    [InlineData("dialog", "tr-TR", 1440, 900, "light")]
    [InlineData("dialog", "tr-TR", 390, 844, "light")]
    [InlineData("dialog", "ar-SA", 1440, 900, "dark")]
    [InlineData("page", "ru-RU", 390, 844, "light")]
    [InlineData("focus", "en-US", 1440, 900, "light")]
    public async Task OnYemeksepeti_TheCustomersChoiceDecides_AndTheNoticeChangesTheOrder(string place, string culture, int width, int height, string theme)
    {
        var id = await YemeksepetiOrderAsync("tok-choice", OrderStatus.Preparing, Basket);
        await PrintedReceiptAsync(id);
        var name = $"ys-{place}-{culture[..2]}-{width}-{theme}";
        await using var browser = await BrowserAsync(culture, width, height, theme, place == "focus" ? "focus" : "board");
        await OpenAsync(browser, place, id);
        await PressAsync(browser, $"{Scope(place)} [data-order-remove-items=\"{id}\"]");
        await DialogIsOpenAsync(browser);

        // Two products can go, as a whole; the others say what Yemeksepeti reports, or that it sent no code.
        Assert.Equal("true,true,false,false,false,false", await browser.EvaluateAsync<string>(
            "[...document.querySelectorAll('[data-removal-pick]')].map(p => !p.disabled).join()", Ct));
        Assert.Equal(4, await VisibleAsync(browser, ".wasla-removal__line.is-blocked small.is-wish"));
        Assert.Equal(0, await CountAsync(browser, "[data-removal-count]"));
        await ClickAsync(browser, "[data-removal-line=\"0\"] [data-removal-pick]");
        await ShootAsync(browser, $"{name}-1-secim");
        Assert.Equal("", await OverflowAsync(browser));

        await ClickAsync(browser, "[data-removal-continue]");
        // The line alone does not say what goes with it, so no amount is said, and no new total.
        Assert.Equal(0, await CountAsync(browser, "[data-removal-out] .wasla-removal__price, [data-removal-new-total]"));
        await ShootAsync(browser, $"{name}-2-onay");
        _store.Pauses.Meanwhile = async () =>
        {
            _store.Pauses.Meanwhile = null;
            Assert.True(await NoticeAsync(id, FakeYemeksepetiMiddleware.Order("tok-choice", Basket[1..])));
        };
        await ClickAsync(browser, "[data-removal-confirm]");

        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{Scope(place)} [data-item-change=\"Changed\"]')", Wait, Ct), $"{name}: the changed order is not marked. {_host.ServerErrors}");
        Assert.Single(_middleware.Modifications);
        await SettledAsync(browser);
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} .is-out"));
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} [data-receipt-outdated-for]"));
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} del"));
        await ShootAsync(browser, $"{name}-3-degisti");
        Assert.Equal("", await OverflowAsync(browser));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// No notice comes: the order and its card say that Yemeksepeti's answer is waited for, also after Wasla has asked once
    /// more, and then that none came, with one button that asks again.
    /// </summary>
    [Theory]
    [InlineData("dialog", "tr-TR", 1440, "light")]
    [InlineData("dialog", "ar-SA", 390, "dark")]
    [InlineData("page", "ru-RU", 390, "light")]
    [InlineData("window", "en-US", 1440, "light")]
    public async Task OnYemeksepeti_WithoutANotice_TheOrderWaits_AndCanThenBeAskedForAgain(string place, string culture, int width, string theme)
    {
        var id = await YemeksepetiOrderAsync("tok-wait", OrderStatus.Preparing, Basket);
        var name = $"ys-{place}-{culture[..2]}-{width}-{theme}";
        await using var browser = await BrowserAsync(culture, width, 900, theme, "board");
        await OpenAsync(browser, place, id);
        await PressAsync(browser, $"{Scope(place)} [data-order-remove-items]");
        await DialogIsOpenAsync(browser);
        await ClickAsync(browser, "[data-removal-line=\"0\"] [data-removal-pick]");
        await ClickAsync(browser, "[data-removal-continue]");
        await ClickAsync(browser, "[data-removal-confirm]");

        var waiting = $"!!document.querySelector('{Scope(place)} [data-item-change=\"Waiting\"]')";
        Assert.True(await browser.WaitForAsync($"!document.querySelector('#orderItemRemovalDialog.show') && {waiting}", Wait, Ct), $"The order does not say that it waits. {_host.ServerErrors}");
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} [data-item-mark=\"wait\"]"));
        Assert.Equal(0, await CountAsync(browser, $"{Scope(place)} [data-order-remove-items], [data-order-item-step], {Scope(place)} .is-out"));
        await ShootAsync(browser, $"{name}-4-bekliyor");
        Assert.Equal("", await OverflowAsync(browser));

        await OverdueAsync(id);
        Assert.Equal(2, _middleware.Modifications.Count);
        await OverdueAsync(id);
        await OpenAsync(browser, place, id);
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} [data-item-change=\"Unknown\"] [data-order-item-step=\"retry\"]"));
        Assert.Equal(0, await CountAsync(browser, $"{Scope(place)} [data-order-remove-items]"));
        await ShootAsync(browser, $"{name}-5-cevap-gelmedi");
        Assert.Equal("", await OverflowAsync(browser));

        await PressAsync(browser, $"{Scope(place)} [data-order-item-step=\"retry\"]");
        Assert.True(await browser.WaitForAsync(waiting, Wait, Ct), $"It was not asked for again. {_host.ServerErrors}");
        Assert.Equal(3, _middleware.Modifications.Count);
        Assert.Single(_middleware.Modifications.Distinct());
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// The platform says that it is done and not what the order costs now: every screen says that the total is not known, and
    /// the kitchen goes on.
    /// </summary>
    [Theory]
    [InlineData("board", "dialog", "tr-TR", 1440, "light")]
    [InlineData("list", "dialog", "ru-RU", 390, "light")]
    [InlineData("list", "page", "ar-SA", 1440, "dark")]
    [InlineData("focus", "focus", "tr-TR", 1440, "light")]
    public async Task OnYemeksepeti_WithoutTheNewAmounts_NoScreenNamesATotal(string view, string place, string culture, int width, string theme)
    {
        var id = await YemeksepetiOrderAsync("tok-amounts", OrderStatus.Preparing, Basket);
        await AskedAsync(id);
        Assert.True(await NoticeAsync(id, null));
        var name = $"ys-{view}-{place}-{culture[..2]}-{width}-{theme}";
        await using var browser = await BrowserAsync(culture, width, 900, theme, view);
        if (view != "focus")
        {
            await GoAsync(browser, "/orders/live-display");
            var card = $"#ordersLiveScreenHost [data-order-id=\"{id}\"]";
            Assert.True(await browser.WaitForAsync($"!!document.querySelector('{card} [data-item-change=\"ChangedWithoutAmounts\"]')", Wait, Ct), "The card does not say it.");
            await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('{card}').scrollIntoView({{ block: 'center' }}); return true; }})()", Ct);
            Assert.DoesNotMatch("[0-9]", await TextAsync(browser, $"{card} [data-total]"));
            Assert.Equal(1, await VisibleAsync(browser, $"{card} .is-out"));
            await ShootAsync(browser, $"{name}-6-kart-tutar-belli-degil");
            Assert.Equal("", await OverflowAsync(browser));
        }

        await OpenAsync(browser, place, id);
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} [data-item-change=\"ChangedWithoutAmounts\"]"));
        Assert.DoesNotMatch("[0-9]", await browser.EvaluateAsync<string>(
            $"[...document.querySelectorAll('{Scope(place)} :is(.wasla-od-total__grand, .wasla-live-detail__grand) dd')].find(e => e.getClientRects().length).textContent", Ct) ?? "0");
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} [data-order-action=\"mark-ready\"]"));
        await ShootAsync(browser, $"{name}-7-tutar-belli-degil");
        Assert.Equal("", await OverflowAsync(browser));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>An order that is still new, and one whose products all have to stay: the dialog says why and sends nothing.</summary>
    [Theory]
    [InlineData("new", "tr-TR", 1440, "light")]
    [InlineData("new", "ru-RU", 390, "dark")]
    [InlineData("none", "tr-TR", 1440, "light")]
    [InlineData("none", "ar-SA", 390, "light")]
    public async Task OnYemeksepeti_WhereNothingCanGo_TheDialogSaysWhy(string why, string culture, int width, string theme)
    {
        var id = why == "new"
            ? await YemeksepetiOrderAsync("tok-new", OrderStatus.New, Basket)
            : await YemeksepetiOrderAsync("tok-none", OrderStatus.Preparing, new("n1", "Künefe", 1, 120m, "CALL_CUSTOMER_AND_REPLACE"), new("n2", "Ayran", 2, 35m, "CALL_CUSTOMER_AND_REPLACE"));
        await using var browser = await BrowserAsync(culture, width, 900, theme, "board");
        await OpenAsync(browser, "dialog", id);
        await PressAsync(browser, $"{Scope("dialog")} [data-order-remove-items]");

        Assert.True(await browser.WaitForAsync("!!document.querySelector('#orderItemRemovalDialog.show') && document.activeElement.id === 'orderItemRemovalTitle'", Wait, Ct), "The dialog did not open.");
        await SettledAsync(browser);
        Assert.Equal(0, await CountAsync(browser, "[data-removal-pick]:not(:disabled), [data-removal-continue]"));
        Assert.Equal(1, await VisibleAsync(browser, why == "new" ? ".wasla-removal__note" : ".wasla-removal__warn--all"));
        await ShootAsync(browser, $"ys-{why}-{culture[..2]}-{width}-{theme}-8-cikarilamaz");
        Assert.Equal("", await OverflowAsync(browser));

        await browser.PressKeyAsync("Escape", shift: false, Ct);
        Assert.True(await browser.WaitForAsync($"!document.querySelector('#orderItemRemovalDialog.show') && !!document.querySelector('{Scope("dialog")}')", Wait, Ct), "The order did not open again.");
        Assert.Empty(_middleware.Modifications);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// With the switch that is off until the owner decides it: a product with another report goes after a call. Continue opens
    /// with the tick, which stands beside the customer's phone.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("tr-TR", 390, "light")]
    [InlineData("ar-SA", 390, "dark")]
    [InlineData("ru-RU", 390, "light")]
    public async Task OnYemeksepeti_AfterACall_AnyProductCanGo(string culture, int width, string theme)
    {
        _switches.Value.RemoveAfterCallEnabled = true;
        var id = await YemeksepetiOrderAsync("tok-call", OrderStatus.Preparing, Basket);
        await using var browser = await BrowserAsync(culture, width, 900, theme, "board");
        await OpenAsync(browser, "dialog", id);
        await PressAsync(browser, $"{Scope("dialog")} [data-order-remove-items]");
        await DialogIsOpenAsync(browser);
        await ClickAsync(browser, "[data-removal-line=\"0\"] [data-removal-pick]");
        Assert.Equal(0, await VisibleAsync(browser, "[data-removal-call]"));

        await ClickAsync(browser, "[data-removal-line=\"3\"] [data-removal-pick]");
        Assert.Equal(1, await VisibleAsync(browser, "[data-removal-call] a[href^=\"tel:\"]"));
        Assert.True(await browser.EvaluateAsync<bool>("document.querySelector('[data-removal-continue]').disabled", Ct));
        await browser.EvaluateAsync<bool>("(() => { document.querySelector('[data-removal-call]').scrollIntoView({ block: 'end' }); return true; })()", Ct);
        await ShootAsync(browser, $"ys-arama-{culture[..2]}-{width}-{theme}-secim");
        Assert.Equal("", await OverflowAsync(browser));

        await ClickAsync(browser, "[data-removal-called]");
        Assert.False(await browser.EvaluateAsync<bool>("document.querySelector('[data-removal-continue]').disabled", Ct));
        await ClickAsync(browser, "[data-removal-continue]");
        await ClickAsync(browser, "[data-removal-confirm]");
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{Scope("dialog")} [data-item-change=\"Waiting\"]')", Wait, Ct), $"The request was not taken. {_host.ServerErrors}");
        Assert.Contains("\"id\":\"y4\"", Assert.Single(_middleware.Modifications), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnYemeksepeti_ARefusal_IsSaid_AndTheProductCanBeChosenAgain()
    {
        var id = await YemeksepetiOrderAsync("tok-refused", OrderStatus.Preparing, Basket);
        await AskedAsync(id);
        Assert.True(await Elsewhere().RefuseItemChangeAsync(TenantVisualWebHost.TenantId, id, Ct));
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", "board");
        await OpenAsync(browser, "dialog", id);
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope("dialog")} [data-item-change=\"Refused\"]"));
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope("dialog")} [data-order-remove-items]"));
        await ShootAsync(browser, "ys-9-kabul-etmedi");
    }

    private async Task<Guid> YemeksepetiOrderAsync(string token, OrderStatus status, params YsProduct[] products)
    {
        var store = TenantVisualWebHost.StoreIdOf(FoodPlatform.Yemeksepeti)!;
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct);
        var connection = await db.PlatformConnections.Where(c => c.Platform == FoodPlatform.Yemeksepeti).Select(c => c.Id).SingleAsync(Ct);
        await Elsewhere().IngestPushedOrderAsync(
            TenantVisualWebHost.TenantId, connection, YemeksepetiDispatchMapper.TryMap(store, FakeYemeksepetiMiddleware.Order(token, products), out _)!, Ct);
        // Placed now: the synthetic order's own time is days away from the screens' day.
        var placed = DateTime.UtcNow.AddMinutes(-4);
        await db.Orders.Where(o => o.ExternalOrderId == token).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.InternalStatus, status).SetProperty(o => o.CreatedAtPlatform, placed).SetProperty(o => o.ReceivedAt, placed), Ct);
        return await OrderIdAsync(token);
    }

    /// <summary>What Wasla.Api and the Worker do, over this host's database.</summary>
    private OrderSyncService Elsewhere() => _middleware.Sync(_host.Services.CreateScope().ServiceProvider);

    private Task<bool> NoticeAsync(Guid orderId, string? updatedOrder) =>
        Elsewhere().ApplyItemChangeAsync(TenantVisualWebHost.TenantId, orderId, updatedOrder, Ct);

    /// <summary>The Ayran has been asked for.</summary>
    private async Task AskedAsync(Guid orderId)
    {
        DateTime? now = DateTime.UtcNow;
        var asked = OrderItemRemovals.Write<OrderItemRemovalLine>([new OrderItemRemovalLine(0, "Ayran", 2, 2)]);
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct);
        await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.ItemRemovalState, OrderItemRemovalState.Calling)
            .SetProperty(o => o.ItemRemovalRequestedAt, now)
            .SetProperty(o => o.ItemRemovalSentAt, now)
            .SetProperty(o => o.ItemRemovalRequestJson, asked), Ct);
    }

    /// <summary>The Worker's pass once the notice is overdue.</summary>
    private async Task OverdueAsync(Guid orderId)
    {
        var overdue = DateTime.UtcNow - OrderItemRemovals.NoticeWaitsFor;
        await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct))
            await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.ItemRemovalSentAt, overdue), Ct);
        await _middleware.WorkerPassAsync(_host.Services, TenantVisualWebHost.TenantId, Ct);
    }
}
