using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Admin;
using Xunit;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The order's own page in a real headless browser against <see cref="TenantVisualWebHost"/> in Mock provider mode with
/// fictional orders: each state's path with its times and only its next action, an action through the shared lifecycle
/// endpoint, a late answer, the total that stays in view, the history panel, the phone's one-column screen, right to left,
/// the colours, and a user who may act but not print. The side window of the Orders list is in
/// <see cref="OrderWindowBrowserTests"/>. Same browser and CDN prerequisites as the other headless-browser tests.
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
    public async Task EachState_ShowsItsPath_WithStoredTimesOnly_AndItsNextAction(string state)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadAsync(browser, OrderDetailsPageSeed.IdOf(state), ct);

        var page = await browser.EvaluateAsync<JsonElement>(PageProbe, ct);
        var steps = page.GetProperty("steps").EnumerateArray()
            .Select(s => (Kind: s.GetProperty("kind").GetString()!, State: s.GetProperty("state").GetString()!, Time: s.GetProperty("time").GetString())).ToList();
        var actions = page.GetProperty("actions").EnumerateArray().Select(a => a.GetString()).ToList();
        var kinds = steps.Select(s => s.Kind).ToList();
        var main = steps.Single(s => s.Kind == page.GetProperty("main").GetString());

        Assert.True(page.GetProperty("twoColumns").GetBoolean(), $"The path and the contents are not side by side at 1440: {page}");
        Assert.False(page.GetProperty("overflow").GetBoolean(), "The page scrolls sideways.");
        Assert.False(page.GetProperty("phoneShown").GetBoolean(), "The phone layout shows at 1440.");
        Assert.Equal("Placed", kinds[0]);
        Assert.Matches(StepTime, steps[0].Time!);
        // Only the arrival, the acceptance, the delivery and the cancellation have a stored time.
        Assert.All(steps.Where(s => s.Kind is "Preparing" or "Ready" or "HandedToCourier" or "HandedToCustomer"), s => Assert.Null(s.Time));

        switch (state)
        {
            case "new":
                Assert.Equal(["approve", "reject"], actions);
                Assert.Equal(["Placed", "Approval", "Preparing", "Ready", "HandedToCourier"], kinds);
                Assert.Equal(("Approval", "current"), (main.Kind, main.State));
                Assert.Equal("Onay bekleniyor", page.GetProperty("mainLabel").GetString());
                Assert.Matches(@"^\d+ dk$", page.GetProperty("elapsed").GetString()!);
                Assert.Equal("Soğansız olsun; ekstra ketçap ve peçete lütfen.", page.GetProperty("note").GetString());
                Assert.Equal("Fiş yazıcıya gönderildi", page.GetProperty("outcome").GetString());
                break;
            case "preparing":
                Assert.Equal(["mark-ready"], actions);
                Assert.Equal(("Preparing", "current"), (main.Kind, main.State));
                Assert.Matches(StepTime, steps.Single(s => s.Kind == "Approval").Time!);
                Assert.Equal("upcoming", steps.Single(s => s.Kind == "Ready").State);
                break;
            case "pickup-ready":
                Assert.Equal(["mark-delivered"], actions);
                Assert.Equal(["Placed", "Approval", "Preparing", "Ready", "HandedToCustomer"], kinds);
                Assert.Equal(("Ready", "current"), (main.Kind, main.State));
                // The code stands beside the action that needs it, and nowhere else.
                Assert.Equal("Q-7314", page.GetProperty("pickupCode").GetString());
                Assert.True(page.GetProperty("pickupInMainStep").GetBoolean(), "The pickup code is not in the Ready step.");
                Assert.False(page.GetProperty("hasAddress").GetBoolean(), "A pickup shows a delivery address.");
                break;
            case "on-the-way":
                Assert.Empty(actions);
                Assert.Equal("İşletmenin işlemi yok · kurye adımlarını platform bildirir", page.GetProperty("idle").GetString());
                Assert.Equal(["Placed", "Approval", "Preparing", "Ready", "HandedToCourier", "Delivered"], kinds);
                Assert.Equal(("HandedToCourier", "current"), (main.Kind, main.State));
                Assert.Equal("Yolda", page.GetProperty("mainLabel").GetString());
                break;
            case "cancelled":
                Assert.Empty(actions);
                Assert.Equal("İşlem yok · sipariş iptal edildi", page.GetProperty("idle").GetString());
                Assert.Equal(["Placed", "Approval", "Cancelled"], kinds);
                Assert.Equal("ended", main.State);
                Assert.Matches(StepTime, main.Time!);
                Assert.Equal("İptal edildi", page.GetProperty("mainLabel").GetString());
                Assert.Null(page.GetProperty("elapsed").GetString());
                // The owner's wording of 2026-12-24, the same as the receipt history's (WAS-341).
                Assert.Equal("Basılmadı (sipariş iptal)", page.GetProperty("outcome").GetString());
                break;
        }

        Assert.Null(_host.ServerErrors);
    }

    [Fact]
    public async Task Approve_GoesThroughTheSharedAction_ThePageShowsTheNewState_AndALateAnswerDoesNotUndoIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadAsync(browser, OrderDetailsPageSeed.NewOrderId, ct);

        // A read of the still new order whose answer arrives only after the approval's own read.
        await browser.EvaluateAsync<bool>("(() => { window.__holdRead = true; window.__late = window.WaslaOrders.detailPage.refresh(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync("window.__heldReads.length === 1", TimeSpan.FromSeconds(10), ct), "The earlier read got no answer to hold.");

        await browser.EvaluateAsync<bool>("(() => { document.querySelector('.wasla-od-page__wide [data-order-action=\"approve\"]').focus(); document.activeElement.click(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#waslaConfirmDialog.show')", TimeSpan.FromSeconds(5), ct), "Approve did not ask first.");
        await AcceptAsync(browser, ct);

        await WaitStatusAsync(OrderDetailsPageSeed.NewOrderId, OrderStatus.Preparing, ct);
        const string preparing = """
            (() => {
              const root = document.querySelector('[data-order-details-root]');
              return root.getAttribute('data-order-status') === 'Preparing' && !!root.querySelector('.wasla-od-page__wide [data-order-action="mark-ready"]')
                && root.querySelector('.wasla-od-page__wide [aria-current="step"]').getAttribute('data-od-step') === 'Preparing';
            })()
            """;
        Assert.True(await browser.WaitForAsync(preparing, TimeSpan.FromSeconds(10), ct), "The page did not show the new state after Approve.");
        Assert.Equal("/orders/" + OrderDetailsPageSeed.NewOrderId + "/approve", await browser.EvaluateAsync<string>("new URL(window.__posts[0]).pathname", ct));
        Assert.Equal(1, await browser.EvaluateAsync<int>("window.__posts.length", ct));
        // Focus moves to the next action, not to the page.
        Assert.True(await browser.WaitForAsync("document.activeElement && document.activeElement.getAttribute('data-order-action') === 'mark-ready'", TimeSpan.FromSeconds(5), ct),
            "Focus did not move to Mark ready.");

        await browser.EvaluateAsync<bool>("(async () => { window.__heldReads.shift()(); await window.__late; return true; })()", ct);
        Assert.True(await browser.EvaluateAsync<bool>(preparing, ct), "The late answer put the page back.");
        Assert.Null(_host.ServerErrors);
    }

    [Fact]
    public async Task TheTotal_StaysAtTheBottomOfTheWindow_WhileTheContentsScroll()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1366, 700, ct);
        await LoadAsync(browser, OrderDetailsPageSeed.LongOrderId, ct);
        await AssertStaysAtTheBottomAsync(browser, ".wasla-od-order__foot", ".wasla-od-page__wide .wasla-od-item", ct);
    }

    [Fact]
    public async Task OnAPhone_TheOrderIsOneScreen_WithItsButtonsAtTheBottom()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 390, 844, ct);
        await LoadAsync(browser, OrderDetailsPageSeed.NewOrderId, ct);

        var state = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const phone = document.querySelector('.wasla-od-page__phone');
              const shown = el => !!el && el.getClientRects().length > 0;
              const text = el => el ? el.textContent.replace(/\s+/g, ' ').trim() : null;
              const bar = phone.querySelector('[data-order-details-actions]');
              return {
                wideShown: shown(document.querySelector('.wasla-od-page__wide')),
                navShown: shown(document.querySelector('.wasla-tenant-nav-bar')),
                headings: [...document.querySelectorAll('h1')].filter(shown).length,
                back: shown(phone.querySelector('[data-order-details-back]')),
                now: text(phone.querySelector('.wasla-od-track__now')),
                next: text(phone.querySelector('.wasla-od-track__next')),
                currentStep: phone.querySelector('[aria-current="step"]').getAttribute('data-od-step'),
                actions: [...bar.querySelectorAll('button')].filter(shown).map(text),
                heights: [...bar.querySelectorAll('button')].filter(shown).map(b => b.getBoundingClientRect().height),
                callCode: text(phone.querySelector('[data-order-call-code]')),
                directions: shown(phone.querySelector('[data-order-address-directions]')),
                overflow: document.documentElement.scrollWidth > window.innerWidth + 1
              };
            })()
            """, ct);
        Assert.False(state.GetProperty("wideShown").GetBoolean());
        Assert.False(state.GetProperty("navShown").GetBoolean(), "The menu bar takes the phone's first line.");
        Assert.Equal(1, state.GetProperty("headings").GetInt32());
        Assert.True(state.GetProperty("back").GetBoolean());
        Assert.Equal("Onay bekleniyor", state.GetProperty("now").GetString());
        Assert.Equal("Sonra: Hazırlanıyor", state.GetProperty("next").GetString());
        Assert.Equal("Approval", state.GetProperty("currentStep").GetString());
        // The seeded order has a printed receipt, so the print action is Reprint.
        Assert.Equal(["Onayla", "Reddet", "Tekrar yazdır"], state.GetProperty("actions").EnumerateArray().Select(a => a.GetString()));
        Assert.All(state.GetProperty("heights").EnumerateArray(), h => Assert.True(h.GetDouble() >= 44, $"A button is under 44 px: {state}"));
        Assert.Equal("900000557", state.GetProperty("callCode").GetString());
        Assert.True(state.GetProperty("directions").GetBoolean());
        Assert.False(state.GetProperty("overflow").GetBoolean(), "The page scrolls sideways at 390 px.");

        await LoadAsync(browser, OrderDetailsPageSeed.LongOrderId, ct);
        await AssertStaysAtTheBottomAsync(browser, ".wasla-od-page__phone [data-order-details-actions]", ".wasla-od-page__phone .wasla-od-fact", ct);
        Assert.Null(_host.ServerErrors);
    }

    [Fact]
    public async Task HistoryPanel_ListsStepsAndReceiptsNewestFirst_Filters_AndGivesFocusBack()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadAsync(browser, OrderDetailsPageSeed.PreparingOrderId, ct);

        await browser.EvaluateAsync<bool>("(() => { const b = document.querySelector('.wasla-od-page__wide .wasla-od-receipt__open'); b.focus(); b.click(); return true; })()", ct);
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

        await browser.EvaluateAsync<bool>("(() => { document.querySelector('#orderHistoryPanel [data-od-history-filter=\"receipt\"]').click(); return true; })()", ct);
        Assert.Equal(0, await browser.EvaluateAsync<int>("[...document.querySelectorAll('#orderHistoryPanel [data-od-history-kind=\"order\"]')].filter(e => !e.hidden).length", ct));
        Assert.Equal("true", await browser.EvaluateAsync<string>("document.querySelector('#orderHistoryPanel [data-od-history-filter=\"receipt\"]').getAttribute('aria-pressed')", ct));

        // A new receipt appears in the open panel, which keeps the chosen kind.
        Assert.True(await browser.WaitForAsync("window.WaslaRealtime?.get()?.state() === 'connected'", TimeSpan.FromSeconds(10), ct), "The page did not connect.");
        using (var scope = _host.Services.CreateScope())
        {
            var receipts = scope.ServiceProvider.GetRequiredService<IReceiptPrintJobService>();
            Assert.True(await receipts.TryCreateReceiptJobAsync(TenantVisualWebHost.TenantId, OrderDetailsPageSeed.PreparingOrderId, 1, "Visual Test Restaurant", ct));
        }
        Assert.True(await browser.WaitForAsync(
            "[...document.querySelectorAll('#orderHistoryPanel [data-od-history-kind=\"receipt\"]')].filter(e => !e.hidden).length === 3 && [...document.querySelectorAll('#orderHistoryPanel [data-od-history-kind=\"order\"]')].every(e => e.hidden)",
            TimeSpan.FromSeconds(10), ct), "The open panel does not list the new receipt.");

        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.True(await browser.WaitForAsync("!document.querySelector('#orderHistoryPanel.show') && document.activeElement === document.querySelector('.wasla-od-page__wide .wasla-od-receipt__open')", TimeSpan.FromSeconds(5), ct),
            "Focus did not return to the opener.");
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
        Assert.Equal("before", await browser.EvaluateAsync<string>(OrderDetailModalSeed.QuantitySign, ct));
        if (width >= 1200)
        {
            Assert.True(await browser.EvaluateAsync<bool>(
                "document.querySelector('.wasla-od-path').getBoundingClientRect().left > document.querySelector('.wasla-od-order').getBoundingClientRect().left",
                ct), "The path is not on the right, the reading start, in Arabic.");
        }

        await browser.EvaluateAsync<bool>("(() => { [...document.querySelectorAll('.wasla-od-receipt__open')].find(b => b.getClientRects().length).click(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync(
            "(() => { const p = document.querySelector('#orderHistoryPanel.show:not(.showing)'); return !!p && Math.round(p.getBoundingClientRect().left) === 0; })()",
            TimeSpan.FromSeconds(5), ct), "The history panel did not open from the left in Arabic.");
    }

    /// <summary>
    /// The owner's colours of 2026-12-26: Mark ready is black, at night orange; the page keeps the status colour for the
    /// current step (Preparing is blue).
    /// </summary>
    [Theory]
    [InlineData("light", "rgb(42, 42, 40)")]
    [InlineData("dark", "rgb(194, 83, 43)")]
    public async Task MarkReady_IsBlack_AtNightOrange_AndTheCurrentStepKeepsTheStatusColour(string theme, string ready)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await browser.EvaluateAsync<bool>($"(() => {{ localStorage.setItem('Wasla.tenant.theme', '{theme}'); return true; }})()", ct);
        await LoadAsync(browser, OrderDetailsPageSeed.PreparingOrderId, ct);

        var colours = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const page = document.querySelector('.wasla-od-page__wide');
              const rgb = getComputedStyle(page.querySelector('.is-main .wasla-od-step__dot')).backgroundColor.match(/\d+/g).map(Number);
              return {
                theme: document.documentElement.getAttribute('data-bs-theme'),
                button: getComputedStyle(page.querySelector('[data-order-action="mark-ready"]')).backgroundColor,
                blue: rgb[2] > rgb[0] && rgb[2] > rgb[1], dot: rgb.join(',')
              };
            })()
            """, ct);
        Assert.Equal(theme, colours.GetProperty("theme").GetString());
        Assert.Equal("after", await browser.EvaluateAsync<string>(OrderDetailModalSeed.QuantitySign, ct));
        Assert.Equal(ready, colours.GetProperty("button").GetString());
        Assert.True(colours.GetProperty("blue").GetBoolean(), $"The Preparing step is not blue: {colours}");
    }

    [Fact]
    public async Task AUserWhoMayActButNotPrint_KeepsTheAction_AndSeesNoReceipts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct, signInAs: "kitchen");
        await LoadAsync(browser, OrderDetailsPageSeed.PreparingOrderId, ct);

        var page = await browser.EvaluateAsync<JsonElement>("""
            (() => ({
              actions: [...document.querySelectorAll('.wasla-od-page__wide [data-order-action]')].map(b => b.dataset.orderAction).sort().join(' '),
              print: document.querySelectorAll('[data-order-print], [data-print-outcome]').length,
              receipts: document.querySelectorAll('#orderHistoryPanel [data-od-history-kind="receipt"]').length,
              orderEntries: document.querySelectorAll('#orderHistoryPanel [data-od-history-kind="order"]').length,
              opener: document.querySelector('.wasla-od-page__wide .wasla-od-receipt__open').textContent.trim()
            }))()
            """, ct);
        // Kitchen: CanManageOrders without CanManualPrint.
        Assert.Equal("cancel mark-ready", page.GetProperty("actions").GetString());
        Assert.Equal(0, page.GetProperty("print").GetInt32());
        Assert.Equal(0, page.GetProperty("receipts").GetInt32());
        Assert.True(page.GetProperty("orderEntries").GetInt32() >= 3);
        Assert.Equal("Geçmişi aç", page.GetProperty("opener").GetString());
    }

    private static async Task AssertStaysAtTheBottomAsync(HeadlessChromium browser, string bar, string content, CancellationToken ct)
    {
        var probe = $$"""
            (() => {
              const bar = document.querySelector('{{bar}}').getBoundingClientRect();
              const content = document.querySelectorAll('{{content}}');
              return { gap: Math.round(window.innerHeight - bar.bottom), scrollable: document.documentElement.scrollHeight > window.innerHeight + 100,
                       covered: content[content.length - 1].getBoundingClientRect().bottom > bar.top + 1 };
            })()
            """;
        var first = await browser.EvaluateAsync<JsonElement>(probe, ct);
        Assert.True(first.GetProperty("scrollable").GetBoolean(), $"The long order does not scroll: {first}");
        Assert.InRange(first.GetProperty("gap").GetInt32(), -1, 1);

        await browser.EvaluateAsync<bool>("(() => { window.scrollTo({ top: 60, behavior: 'instant' }); return true; })()", ct);
        await Task.Delay(100, ct);
        Assert.InRange((await browser.EvaluateAsync<JsonElement>(probe, ct)).GetProperty("gap").GetInt32(), -1, 1);

        // At the end the last content is above the bar, not under it.
        await browser.EvaluateAsync<bool>("(() => { window.scrollTo({ top: document.documentElement.scrollHeight, behavior: 'instant' }); return true; })()", ct);
        await Task.Delay(100, ct);
        Assert.False((await browser.EvaluateAsync<JsonElement>(probe, ct)).GetProperty("covered").GetBoolean(), "The bar covers the end of the page.");
    }

    private const string PageProbe = """
        (() => {
          const root = document.querySelector('[data-order-details-root]');
          const page = root.querySelector('.wasla-od-page__wide');
          const path = page.querySelector('.wasla-od-path').getBoundingClientRect();
          const order = page.querySelector('.wasla-od-order').getBoundingClientRect();
          const text = (sel, scope = page) => { const el = scope.querySelector(sel); return el ? el.textContent.replace(/\s+/g, ' ').trim() : null; };
          const main = page.querySelector('.wasla-od-step.is-main');
          const state = el => ['done', 'current', 'upcoming', 'ended'].find(s => el.classList.contains('is-' + s));
          const codes = [...page.querySelectorAll('[data-pickup-code] .wasla-od-pickup__value')];
          return {
            twoColumns: path.right <= order.left + 1 && path.top < order.bottom && order.top < path.bottom,
            phoneShown: root.querySelector('.wasla-od-page__phone').getClientRects().length > 0,
            overflow: document.documentElement.scrollWidth > window.innerWidth + 1,
            steps: [...page.querySelectorAll('[data-od-step]')].map(s => ({ kind: s.getAttribute('data-od-step'), state: state(s), time: text('.wasla-od-step__time', s) })),
            main: main.getAttribute('data-od-step'),
            mainLabel: text('.wasla-od-step__name', main),
            elapsed: text('[data-od-elapsed]', main),
            actions: [...page.querySelectorAll('[data-order-details-actions] [data-order-action]')].map(b => b.getAttribute('data-order-action')),
            idle: text('[data-od-idle]'),
            note: text('.wasla-od-info__note'),
            outcome: text('.wasla-od-receipt [data-print-outcome]'),
            pickupCode: codes.length === 1 ? codes[0].textContent.trim() : null,
            pickupInMainStep: codes.length === 1 && main.contains(codes[0]),
            hasAddress: !!page.querySelector('[data-order-address]')
          };
        })()
        """;

    /// <summary>Records the posts, and can keep back the answer of the next read of the page (window.__holdRead).</summary>
    private const string Recorder = """
        window.__posts = [];
        window.__heldReads = [];
        const realFetch = window.fetch.bind(window);
        window.fetch = async (url, options) => {
          const text = String((url && url.url) || url);
          if (options && options.method === 'POST' && !text.includes('/hubs/')) window.__posts.push(new URL(text, location.href).toString());
          const hold = window.__holdRead && text.includes('/orders/details/');
          if (hold) window.__holdRead = false;
          const response = await realFetch(url, options);
          if (!hold) return response;
          const body = await response.text();
          await new Promise(resolve => window.__heldReads.push(resolve));
          return new Response(body, { status: response.status, headers: response.headers });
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

/// <summary>Fictional orders in the states of the order page and the side window.</summary>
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
        CustomerCallCode = "900000557",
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
