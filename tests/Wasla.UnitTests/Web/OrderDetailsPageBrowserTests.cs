using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;
using Xunit;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The order's details page of WAS-348 (F2-a from xl up, F below it) in a real headless browser against
/// <see cref="TenantVisualWebHost"/> in Mock provider mode with fictional orders: each state's steps and next action
/// (New, Preparing, a ready Gel Al, a platform-driven delivery, Cancelled), an action from the bar through the shared
/// lifecycle endpoint, the sticky action bar, the history panel, the collapsible sections at 390 px, right to left, and a
/// user who may act but not print. Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrderDetailsPageBrowserTests : IAsyncLifetime
{
    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: OrderDetailsPageSeed.Add);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    /// <summary>
    /// A step's time as the page writes it: "HH:mm" for a time of Türkiye's today, the short date before it for an
    /// earlier day. The seed is minutes before now, so a run just after Türkiye midnight sees yesterday's date.
    /// </summary>
    private const string StepTime = @"^(\d{1,2}\.\d{2}\.\d{4} )?\d{2}:\d{2}$";

    public static TheoryData<string> States => new() { "new", "preparing", "pickup-ready", "on-the-way", "cancelled" };

    [Theory]
    [MemberData(nameof(States))]
    public async Task EachState_ShowsItsStepsAndOnlyItsNextAction_TwoColumnsAt1440(string state)
    {
        var ct = TestContext.Current.CancellationToken;
        var orderId = OrderDetailsPageSeed.IdOf(state);
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadAsync(browser, orderId, ct);

        var page = await browser.EvaluateAsync<JsonElement>(PageProbe, ct);
        var steps = page.GetProperty("steps").EnumerateArray().Select(s => (Kind: s.GetProperty("kind").GetString(), State: s.GetProperty("state").GetString(), Note: s.GetProperty("note").GetString())).ToList();
        var actions = page.GetProperty("actions").EnumerateArray().Select(a => a.GetString()).ToList();
        var idle = page.GetProperty("idle").GetString();

        // F2-a: the ticket on the reading start side, the side cards beside it.
        Assert.True(page.GetProperty("twoColumns").GetBoolean(), $"Not two columns at 1440: {page}");
        Assert.True(page.GetProperty("printInBar").GetBoolean(), "Print is not in the action bar.");
        Assert.False(page.GetProperty("overflow").GetBoolean(), "The page scrolls sideways.");
        Assert.Equal("Placed", steps[0].Kind);
        Assert.Equal("Received", steps[1].Kind);

        switch (state)
        {
            case "new":
                Assert.Equal(["approve", "reject"], actions);
                Assert.Null(idle);
                Assert.Contains(("Approval", "current", "Şu an"), steps);
                Assert.Contains(("HandedToCourier", "upcoming", "Platform bildirir"), steps);
                Assert.DoesNotContain(steps, s => s.Kind == "Delivered");
                Assert.Equal("Onay bekleniyor", page.GetProperty("currentLabel").GetString());
                Assert.Equal("Soğansız olsun; ekstra ketçap ve peçete lütfen.", page.GetProperty("note").GetString());
                Assert.Equal("Fiş yazıcıya gönderildi", page.GetProperty("outcome").GetString());
                break;
            case "preparing":
                Assert.Equal(["mark-ready"], actions);
                Assert.Contains(("Preparing", "current", "Şu an"), steps);
                Assert.Contains(("Ready", "upcoming", "Siz işaretlersiniz"), steps);
                // Option A: Accepted has its stored time; Preparing has none of its own.
                Assert.Matches(StepTime, steps.Single(s => s.Kind == "Approval").Note);
                break;
            case "pickup-ready":
                Assert.Equal(["mark-delivered"], actions);
                Assert.Contains(("Ready", "current", "Müşteri bekleniyor"), steps);
                Assert.Contains(("HandedToCustomer", "upcoming", "Siz işaretlersiniz"), steps);
                Assert.DoesNotContain(steps, s => s.Kind == "HandedToCourier");
                Assert.Equal("Q-7314", page.GetProperty("pickupCode").GetString());
                Assert.False(page.GetProperty("hasAddress").GetBoolean(), "A pickup shows a delivery address.");
                Assert.True(page.GetProperty("pickupAboveSteps").GetBoolean(), "The pickup code is not the first side card.");
                break;
            case "on-the-way":
                Assert.Empty(actions);
                Assert.Equal("PlatformReportsCourier", idle);
                Assert.Contains(("HandedToCourier", "current", "Platform bildirdi"), steps);
                Assert.Contains(("Delivered", "upcoming", "Platform bildirir"), steps);
                Assert.Contains(("Ready", "done", ""), steps);
                break;
            case "cancelled":
                Assert.Empty(actions);
                Assert.Equal("Cancelled", idle);
                Assert.Equal("Cancelled", steps[^1].Kind);
                Assert.Equal("ended", steps[^1].State);
                Assert.Matches(StepTime, steps[^1].Note);
                Assert.DoesNotContain(steps, s => s.Kind is "Preparing" or "Ready");
                Assert.StartsWith("Sipariş iptal edildi · ", page.GetProperty("banner").GetString());
                // The owner's wording of 2026-12-24, the same as the receipt history's (WAS-341).
                Assert.Equal("Basılmadı (sipariş iptal)", page.GetProperty("outcome").GetString());
                break;
        }

        Assert.Null(_host.ServerErrors);
    }

    [Fact]
    public async Task Approve_FromTheBar_GoesThroughTheSharedAction_AndThePageShowsTheNewState()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadAsync(browser, OrderDetailsPageSeed.NewOrderId, ct);

        await browser.EvaluateAsync<bool>("(() => { document.querySelector('[data-order-details-actions] [data-order-action=\"approve\"]').focus(); document.activeElement.click(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#waslaConfirmDialog.show')", TimeSpan.FromSeconds(5), ct), "Approve did not ask first.");
        await AcceptAsync(browser, ct);

        await WaitStatusAsync(OrderDetailsPageSeed.NewOrderId, OrderStatus.Preparing, ct);
        Assert.True(await browser.WaitForAsync(
            "document.querySelector('[data-order-details-root]').getAttribute('data-order-status') === 'Preparing' && !!document.querySelector('[data-order-details-actions] [data-order-action=\"mark-ready\"]')",
            TimeSpan.FromSeconds(10), ct), "The page did not show the new state after Approve.");
        Assert.Equal("/orders/" + OrderDetailsPageSeed.NewOrderId + "/approve", await browser.EvaluateAsync<string>("new URL(window.__posts[0]).pathname", ct));
        Assert.Equal(1, await browser.EvaluateAsync<int>("window.__posts.length", ct));
        // Focus moves to the next action, not to the page.
        Assert.True(await browser.WaitForAsync("document.activeElement && document.activeElement.getAttribute('data-order-action') === 'mark-ready'", TimeSpan.FromSeconds(5), ct),
            "Focus did not move to Mark ready.");
        Assert.Equal("current", await browser.EvaluateAsync<string>("document.querySelector('[data-od-step=\"Preparing\"]').getAttribute('data-od-step-state')", ct));
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData(1366, 700)]
    [InlineData(390, 844)]
    public async Task TheActionBar_StaysAtTheBottomOfTheWindow_WhileTheTicketScrolls(int width, int height)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", width, height, ct);
        await LoadAsync(browser, OrderDetailsPageSeed.LongOrderId, ct);

        const string probe = """
            (() => {
              const bar = document.querySelector('[data-order-details-actions]').getBoundingClientRect();
              return { bottom: Math.round(bar.bottom), top: Math.round(bar.top), height: window.innerHeight, scrollable: document.documentElement.scrollHeight > window.innerHeight + 100 };
            })()
            """;
        var before = await browser.EvaluateAsync<JsonElement>(probe, ct);
        Assert.True(before.GetProperty("scrollable").GetBoolean(), $"The long order does not scroll: {before}");
        Assert.InRange(before.GetProperty("height").GetInt32() - before.GetProperty("bottom").GetInt32(), -1, 1);

        await browser.EvaluateAsync<bool>("(() => { window.scrollTo(0, 400); return true; })()", ct);
        await Task.Delay(100, ct);
        var middle = await browser.EvaluateAsync<JsonElement>(probe, ct);
        Assert.InRange(middle.GetProperty("height").GetInt32() - middle.GetProperty("bottom").GetInt32(), -1, 1);

        // At the end the last item is above the bar, not under it.
        await browser.EvaluateAsync<bool>("(() => { window.scrollTo(0, document.documentElement.scrollHeight); return true; })()", ct);
        await Task.Delay(100, ct);
        Assert.True(await browser.EvaluateAsync<bool>("""
            (() => {
              const bar = document.querySelector('[data-order-details-actions]').getBoundingClientRect();
              const items = document.querySelectorAll('.wasla-od-item');
              return items[items.length - 1].getBoundingClientRect().bottom <= bar.top;
            })()
            """, ct), "The bar covers the end of the page.");
    }

    [Fact]
    public async Task HistoryPanel_ListsStepsAndReceiptsNewestFirst_Filters_AndGivesFocusBack()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadAsync(browser, OrderDetailsPageSeed.PreparingOrderId, ct);

        await browser.EvaluateAsync<bool>("(() => { const b = document.querySelector('.wasla-od-receipt__open'); b.focus(); b.click(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#orderHistoryPanel.show') && document.querySelector('#orderHistoryPanel').contains(document.activeElement)", TimeSpan.FromSeconds(5), ct),
            "The history panel did not open with focus in it.");

        var entries = await browser.EvaluateAsync<JsonElement>("""
            [...document.querySelectorAll('#orderHistoryPanel [data-od-history-kind]')].map(e => ({ kind: e.getAttribute('data-od-history-kind'), at: e.querySelector('time').getAttribute('datetime'), what: e.querySelector('.wasla-od-history__what').textContent.trim() }))
            """, ct);
        var list = entries.EnumerateArray().ToList();
        Assert.Contains(list, e => e.GetProperty("kind").GetString() == "receipt" && e.GetProperty("what").GetString() == "Fiş yazıcıya gönderildi");
        Assert.Contains(list, e => e.GetProperty("kind").GetString() == "receipt" && e.GetProperty("what").GetString() == "Fiş yazdırılamadı");
        Assert.Contains(list, e => e.GetProperty("kind").GetString() == "order" && e.GetProperty("what").GetString() == "Onaylandı");
        var times = list.Select(e => DateTime.Parse(e.GetProperty("at").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)).ToList();
        Assert.Equal(times.OrderByDescending(t => t).ToList(), times);

        await browser.EvaluateAsync<bool>("(() => { document.querySelector('[data-od-history-filter=\"receipt\"]').click(); return true; })()", ct);
        Assert.Equal(0, await browser.EvaluateAsync<int>("[...document.querySelectorAll('#orderHistoryPanel [data-od-history-kind=\"order\"]')].filter(e => !e.hidden).length", ct));
        Assert.Equal("true", await browser.EvaluateAsync<string>("document.querySelector('[data-od-history-filter=\"receipt\"]').getAttribute('aria-pressed')", ct));

        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.True(await browser.WaitForAsync("!document.querySelector('#orderHistoryPanel.show') && document.activeElement === document.querySelector('.wasla-od-receipt__open')", TimeSpan.FromSeconds(5), ct),
            "Focus did not return to the opener.");
    }

    [Fact]
    public async Task At390_TheSectionsCollapse_TheHeaderSticks_AndPrintIsAnIconWithItsName()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 390, 844, ct);
        await LoadAsync(browser, OrderDetailsPageSeed.NewOrderId, ct);

        var state = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const section = name => document.querySelector(`[data-od-section="${name}"]`);
              const visible = el => !!el && el.getClientRects().length > 0;
              return {
                stepsOpen: visible(section('steps').querySelector('.wasla-od-section__body')),
                customerOpen: visible(section('customer').querySelector('.wasla-od-section__body')),
                customerExpanded: section('customer').querySelector('[data-od-section-toggle]').getAttribute('aria-expanded'),
                customerSummary: section('customer').querySelector('.wasla-od-section__summary').textContent.trim(),
                headPosition: getComputedStyle(document.querySelector('.wasla-od-head')).position,
                printLabelWidth: document.querySelector('[data-order-details-actions] [data-print-label]').getBoundingClientRect().width,
                printLabel: document.querySelector('[data-order-details-actions] [data-print-label]').textContent.trim(),
                overflow: document.documentElement.scrollWidth > window.innerWidth + 1
              };
            })()
            """, ct);
        Assert.True(state.GetProperty("stepsOpen").GetBoolean());
        Assert.False(state.GetProperty("customerOpen").GetBoolean());
        Assert.Equal("false", state.GetProperty("customerExpanded").GetString());
        Assert.Equal("Selin Okur", state.GetProperty("customerSummary").GetString());
        Assert.Equal("sticky", state.GetProperty("headPosition").GetString());
        // The seeded order has a printed receipt, so the action is Reprint; only its icon shows.
        Assert.True(state.GetProperty("printLabelWidth").GetDouble() <= 1, $"The print label is visible at 390 px: {state}");
        Assert.Equal("Tekrar yazdır", state.GetProperty("printLabel").GetString());
        Assert.False(state.GetProperty("overflow").GetBoolean(), "The page scrolls sideways at 390 px.");

        var name = (await browser.AccessibleNodesAsync("[data-order-details-actions] [data-order-print]", ct)).Single().Name;
        Assert.Equal("Tekrar yazdır", name);

        await browser.EvaluateAsync<bool>("(() => { document.querySelector('[data-od-section=\"customer\"] [data-od-section-toggle]').click(); return true; })()", ct);
        Assert.True(await browser.EvaluateAsync<bool>("""
            (() => {
              const s = document.querySelector('[data-od-section="customer"]');
              return s.querySelector('[data-od-section-toggle]').getAttribute('aria-expanded') === 'true'
                && s.querySelector('.wasla-od-section__body').getClientRects().length > 0
                && s.querySelector('[data-order-call-code]').textContent.trim() === '673985557'
                && s.querySelector('[data-order-address-directions]') !== null;
            })()
            """, ct), "The customer section did not open with the call code and the directions.");

        // The header stays on screen while the page scrolls.
        await browser.EvaluateAsync<bool>("(() => { window.scrollTo(0, 600); return true; })()", ct);
        await Task.Delay(100, ct);
        Assert.InRange(await browser.EvaluateAsync<double>("document.querySelector('.wasla-od-head').getBoundingClientRect().top", ct), -1, 1);
    }

    [Theory]
    [InlineData(1440, 900)]
    [InlineData(390, 844)]
    public async Task Arabic_MirrorsThePage_AndThePanelOpensFromTheLeft(int width, int height)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("ar-SA", width, height, ct);
        await LoadAsync(browser, OrderDetailsPageSeed.PickupReadyOrderId, ct);

        Assert.False(await browser.EvaluateAsync<bool>("document.documentElement.scrollWidth > window.innerWidth + 1", ct), "The page scrolls sideways right to left.");
        if (width >= 1200)
        {
            Assert.True(await browser.EvaluateAsync<bool>(
                "document.querySelector('.wasla-od-ticket').getBoundingClientRect().left > document.querySelector('.wasla-od__side').getBoundingClientRect().left",
                ct), "The ticket is not on the right, the reading start, in Arabic.");
        }

        await browser.EvaluateAsync<bool>("(() => { document.querySelector('.wasla-od-receipt__open').click(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync(
            "(() => { const p = document.querySelector('#orderHistoryPanel.show:not(.showing)'); return !!p && Math.round(p.getBoundingClientRect().left) === 0; })()",
            TimeSpan.FromSeconds(5), ct), "The history panel did not open from the left in Arabic.");
    }

    [Fact]
    public async Task AUserWhoMayActButNotPrint_KeepsTheAction_AndSeesNoReceipts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct, signInAs: "kitchen");
        await LoadAsync(browser, OrderDetailsPageSeed.PreparingOrderId, ct);

        var page = await browser.EvaluateAsync<JsonElement>("""
            (() => ({
              actions: document.querySelectorAll('[data-order-details-actions] [data-order-action]').length,
              print: document.querySelectorAll('[data-order-print], [data-print-outcome]').length,
              receipts: document.querySelectorAll('#orderHistoryPanel [data-od-history-kind="receipt"]').length,
              orderEntries: document.querySelectorAll('#orderHistoryPanel [data-od-history-kind="order"]').length,
              opener: document.querySelector('.wasla-od-receipt__open').textContent.trim()
            }))()
            """, ct);
        // Kitchen: CanManageOrders without CanManualPrint.
        Assert.Equal(1, page.GetProperty("actions").GetInt32());
        Assert.Equal(0, page.GetProperty("print").GetInt32());
        Assert.Equal(0, page.GetProperty("receipts").GetInt32());
        Assert.True(page.GetProperty("orderEntries").GetInt32() >= 3);
        Assert.Equal("Geçmişi aç", page.GetProperty("opener").GetString());
    }

    private const string PageProbe = """
        (() => {
          const root = document.querySelector('[data-order-details-root]');
          const ticket = document.querySelector('.wasla-od-ticket').getBoundingClientRect();
          const side = document.querySelector('.wasla-od__side').getBoundingClientRect();
          const current = document.querySelector('.wasla-od-step[aria-current="step"] .wasla-od-step__label');
          const text = sel => { const el = document.querySelector(sel); return el ? el.textContent.trim() : null; };
          const pickup = document.querySelector('[data-pickup]');
          const steps = document.querySelector('[data-od-section="steps"]');
          return {
            twoColumns: ticket.right <= side.left + 1 && Math.abs(ticket.top - side.top) < 2,
            printInBar: !!document.querySelector('[data-order-details-actions] [data-order-print]'),
            overflow: document.documentElement.scrollWidth > window.innerWidth + 1,
            steps: [...document.querySelectorAll('[data-od-step]')].map(s => ({ kind: s.getAttribute('data-od-step'), state: s.getAttribute('data-od-step-state'), note: (s.querySelector('.wasla-od-step__note') || { textContent: '' }).textContent.trim() })),
            actions: [...document.querySelectorAll('[data-order-details-actions] [data-order-action]')].map(b => b.getAttribute('data-order-action')),
            idle: (document.querySelector('[data-od-idle]') || { getAttribute: () => null }).getAttribute('data-od-idle'),
            currentLabel: current ? current.firstChild.textContent.trim() : null,
            note: text('.wasla-od-note__text'),
            banner: text('[data-order-cancelled]'),
            outcome: text('.wasla-od-receipt [data-print-outcome]'),
            pickupCode: text('[data-pickup-code]'),
            hasAddress: !!document.querySelector('[data-order-address]'),
            pickupAboveSteps: !!pickup && pickup.getBoundingClientRect().bottom <= steps.getBoundingClientRect().top,
            status: root.getAttribute('data-order-status')
          };
        })()
        """;

    private const string Recorder = """
        window.__posts = [];
        const realFetch = window.fetch.bind(window);
        window.fetch = (url, options) => {
          const text = String((url && url.url) || url);
          if (options && options.method === 'POST' && !text.includes('/hubs/')) window.__posts.push(new URL(text, location.href).toString());
          return realFetch(url, options);
        };
        """;

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, int height, CancellationToken ct, string? signInAs = null)
    {
        var browser = await _host.BrowserAsync(culture, width, height, mobile: width < 992, ct, signInAs);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the order details checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>("(() => { localStorage.clear(); return true; })()", ct);
            await started.AddScriptBeforePageScriptsAsync(Recorder, ct);
        });
    }

    private async Task LoadAsync(HeadlessChromium browser, Guid orderId, CancellationToken ct)
    {
        await browser.NavigateAsync(new Uri(_host.BaseAddress, $"/orders/details/{orderId}"), ct);
        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('[data-order-details-root][data-order-id=\"{orderId}\"]') && document.readyState === 'complete' && !!window.bootstrap",
            TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + $" The details of {orderId} did not load.");
    }

    /// <summary>Clicks the confirm button until the dialog takes it (it ignores activation for a moment after opening).</summary>
    private static async Task AcceptAsync(HeadlessChromium browser, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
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
    }

    private async Task WaitStatusAsync(Guid orderId, OrderStatus expected, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        OrderStatus status;
        do
        {
            await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
            status = await db.Orders.AsNoTracking().Where(o => o.Id == orderId).Select(o => o.InternalStatus).SingleAsync(ct);
            if (status == expected) return;
            await Task.Delay(100, ct);
        } while (DateTime.UtcNow < deadline);
        Assert.Equal(expected, status);
    }
}

/// <summary>Fictional orders in the states of the WAS-348 design, close to the Figma frames' content.</summary>
internal static class OrderDetailsPageSeed
{
    public static readonly Guid NewOrderId = Guid.Parse("83480000-0000-4000-8000-000000000001");
    public static readonly Guid PreparingOrderId = Guid.Parse("83480000-0000-4000-8000-000000000002");
    public static readonly Guid PickupReadyOrderId = Guid.Parse("83480000-0000-4000-8000-000000000003");
    public static readonly Guid OnTheWayOrderId = Guid.Parse("83480000-0000-4000-8000-000000000004");
    public static readonly Guid CancelledOrderId = Guid.Parse("83480000-0000-4000-8000-000000000005");
    public static readonly Guid LongOrderId = Guid.Parse("83480000-0000-4000-8000-000000000006");

    public static Guid IdOf(string state) => state switch
    {
        "new" => NewOrderId,
        "preparing" => PreparingOrderId,
        "pickup-ready" => PickupReadyOrderId,
        "on-the-way" => OnTheWayOrderId,
        "cancelled" => CancelledOrderId,
        "long" => LongOrderId,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null)
    };

    public static void Add(TenantDbContext db, DateTime now)
    {
        var ordered = now.AddMinutes(-2);
        db.Orders.Add(Delivery(NewOrderId, "TY-48213921", OrderStatus.New, ordered));
        db.Orders.Add(Delivery(PreparingOrderId, "TY-48213922", OrderStatus.Preparing, now.AddMinutes(-8)));
        db.Orders.Add(Delivery(OnTheWayOrderId, "TY-48213923", OrderStatus.OnTheWay, now.AddMinutes(-21)));

        var pickup = Delivery(PickupReadyOrderId, "TY-48213790", OrderStatus.ReadyForPickup, now.AddMinutes(-12));
        pickup.FulfillmentMode = OrderFulfillmentMode.CustomerPickup;
        pickup.PickupCode = "Q-7314";
        pickup.PickupAt = now.AddMinutes(16);
        pickup.CustomerName = "Kurgu Müşteri";
        pickup.CustomerAddress = string.Empty;
        pickup.CustomerAddressDirections = null;
        pickup.CustomerCallCode = null;
        pickup.CustomerNote = null;
        pickup.DeliveryFee = 0m;
        pickup.TotalAmount = 214m;
        pickup.Items = [Item(0, "Tavuk Dürüm", 2, 85m, ["Acısız"]), Item(1, "Ayran", 1, 44m, [])];
        db.Orders.Add(pickup);

        var cancelled = Delivery(CancelledOrderId, "TY-48213498", OrderStatus.Cancelled, now.AddMinutes(-60));
        cancelled.CustomerName = "Kerem Uslu";
        cancelled.CustomerNote = null;
        cancelled.CustomerAddress = "Bahariye Cd. No: 40, Kadıköy / İstanbul";
        cancelled.CustomerAddressDirections = "Kırmızı kapı, zil 2";
        cancelled.CancelledAt = now.AddMinutes(-52);
        cancelled.TotalAmount = 342.50m;
        cancelled.Items = [Item(0, "Adana Kebap", 1, 278.60m, ["Acılı"]), Item(1, "Ayran", 1, 44m, [])];
        db.Orders.Add(cancelled);

        var longOrder = Delivery(LongOrderId, "TY-48213999", OrderStatus.Preparing, now.AddMinutes(-5));
        longOrder.Items = Enumerable.Range(0, 14).Select(i => Item(i, $"Ürün {i + 1}", 1, 20m, i % 3 == 0 ? ["Ekstra sos", "Büyük boy"] : [])).ToList();
        longOrder.TotalAmount = 299.90m;
        db.Orders.Add(longOrder);

        db.PrintJobs.Add(Receipt(NewOrderId, PrintJobStatus.Printed, ordered.AddSeconds(20)));
        db.PrintJobs.Add(Receipt(PreparingOrderId, PrintJobStatus.Failed, now.AddMinutes(-7)));
        db.PrintJobs.Add(Receipt(PreparingOrderId, PrintJobStatus.Printed, now.AddMinutes(-6)));
        db.PrintJobs.Add(Receipt(PickupReadyOrderId, PrintJobStatus.Printed, now.AddMinutes(-11)));
        db.PrintJobs.Add(Receipt(OnTheWayOrderId, PrintJobStatus.Printed, now.AddMinutes(-20)));
        db.PrintJobs.Add(Receipt(CancelledOrderId, PrintJobStatus.Cancelled, now.AddMinutes(-52)));
    }

    private static Order Delivery(Guid id, string code, OrderStatus status, DateTime ordered) => new()
    {
        Id = id,
        Platform = FoodPlatform.TrendyolYemek,
        ExternalOrderId = code,
        ExternalOrderCode = code,
        IdempotencyKey = $"{FoodPlatform.TrendyolYemek}:{code}",
        StoreId = TenantVisualWebHost.StoreIdOf(FoodPlatform.TrendyolYemek),
        SupplierId = TenantVisualWebHost.SupplierIdOf(FoodPlatform.TrendyolYemek),
        InternalStatus = status,
        PlatformStatus = "Created",
        FulfillmentMode = OrderFulfillmentMode.PlatformCourier,
        CustomerName = "Selin Okur",
        CustomerPhone = "0850 000 00 00",
        CustomerCallCode = "673985557",
        CustomerAddress = "Kontrat Sokak 1, Moda, Kadıköy / İstanbul",
        CustomerAddressDirections = "Arka kapı, 3. kat",
        CustomerNote = "Soğansız olsun; ekstra ketçap ve peçete lütfen.",
        DeliveryFee = 19.90m,
        TotalAmount = 316.40m,
        PaymentMethod = PaymentMethod.OnlinePayment,
        PaymentStatus = PaymentStatus.Paid,
        CreatedAtPlatform = ordered,
        ReceivedAt = ordered.AddSeconds(15),
        AcceptedAt = status == OrderStatus.New ? null : ordered.AddMinutes(1),
        DeliveredAt = status == OrderStatus.Delivered ? ordered.AddMinutes(30) : null,
        RawPayloadJson = "{}",
        Items = [Item(0, "Tavuk Dürüm", 2, 85m, ["Acılı", "Lavaş"]), Item(1, "Ayran", 1, 44m, []), Item(2, "Künefe", 1, 82.50m, [])]
    };

    private static OrderItem Item(int sequence, string name, int quantity, decimal unit, string[] options) => new()
    {
        Sequence = sequence,
        ProductName = name,
        Quantity = quantity,
        UnitPrice = unit,
        TotalPrice = unit * quantity,
        Options = options.Select((o, i) => new OrderItemOption { Name = o, Price = 0m, Sequence = i }).ToList()
    };

    private static PrintJob Receipt(Guid orderId, PrintJobStatus status, DateTime at) => new()
    {
        OrderId = orderId,
        Type = PrintJobType.Receipt,
        Status = status,
        CopyCount = 1,
        PayloadJson = "{}",
        AttemptCount = 1,
        CreatedAt = at.AddSeconds(-5),
        UpdatedAt = at,
        PrintedAt = status == PrintJobStatus.Printed ? at : null
    };
}
