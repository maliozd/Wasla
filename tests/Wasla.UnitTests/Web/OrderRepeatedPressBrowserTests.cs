using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// Repeated presses on one spot, mostly with "Onayla ve Hazır için önce sor" off, in a real headless browser with real mouse and
/// keyboard input, the mock platforms and fictional orders. After an action another button can take the pressed one's
/// place: the same order's next step, or the next order moving up. A press that only repeats the last one must not start
/// it; a press somewhere else, or after a pause, must. Also what an action says when the session ended or the permission
/// is gone, and that a refused action on the Orders list and the order page reads the order again. Same browser and CDN prerequisites as the
/// other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrderRepeatedPressBrowserTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private static readonly Guid[] New = [Id(263), Id(262), Id(261)];

    private const string Recorder = """
        window.__posts = [];
        window.__times = [];
        window.__heldActions = [];
        new MutationObserver(changes => changes.forEach(c => {
          if (c.target.hasAttribute('data-order-press-pause')) window.__heldActions.push(c.target.getAttribute('data-order-action'));
        })).observe(document, { subtree: true, attributes: true, attributeFilter: ['data-order-press-pause'] });
        document.addEventListener('click', () => window.__times.push('press ' + Math.round(performance.now())), true);
        document.addEventListener('pointerdown', ev => { window.__pausedAtPress = !!ev.target.closest('[data-order-press-pause]'); }, true);
        window.__toasts = [];
        new MutationObserver(changes => changes.forEach(c => c.addedNodes.forEach(n => {
          if (n.classList && n.classList.contains('wasla-toast')) window.__toasts.push(n.textContent.trim());
        }))).observe(document, { childList: true, subtree: true });
        const realFetch = window.fetch.bind(window);
        window.fetch = (url, options) => {
          const text = String((url && url.url) || url);
          if (options && options.method === 'POST' && !text.includes('/hubs/')) {
            window.__posts.push(new URL(text, location.href).pathname);
            window.__times.push('post ' + Math.round(performance.now()));
            window.__slowReads = window.__slowNext || 0;
            if (window.__answerWith) return Promise.resolve(new Response('', { status: window.__answerWith }));
            if (window.__gate) return window.__gate.then(() => realFetch(url, options));
          }
          if (window.__slowReads && text.includes('/orders/live-data'))
            return realFetch(url, options).then(r => new Promise(done => setTimeout(() => done(r), window.__slowReads)));
          return realFetch(url, options);
        };
        """;

    private TenantVisualWebHost _host = null!;

    private static Guid Id(int number) => Guid.Parse($"83190000-0000-4000-8000-{number:D12}");

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: Seed);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("focus", 1440, 900, 500)]
    [InlineData("focus", 390, 844, 500)]
    [InlineData("list", 1440, 900, 250)]
    [InlineData("list", 1440, 900, 900)]
    [InlineData("list", 390, 844, 500)]
    [InlineData("board", 1440, 900, 500)]
    [InlineData("orders", 1440, 900, 500)]
    [InlineData("orders", 390, 844, 500)]
    [InlineData("window", 1440, 900, 500)]
    [InlineData("window", 390, 844, 500)]
    [InlineData("details", 1440, 900, 500)]
    [InlineData("details", 390, 844, 500)]
    public async Task RepeatedPressesOnOneSpot_StartOneAction_AndAPressAfterAPauseWorks(string view, int width, int height, int interval)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(view, width, height, ct);
        await OpenAsync(browser, view, ct);
        // The first of the New orders on the screen: when it moves on, the next one takes its place.
        var pressed = IsOneOrder(view) ? New[0] : Guid.Parse(await browser.EvaluateAsync<string>("[...document.querySelectorAll('[data-order-action=\"approve\"]')].filter(b => b.getClientRects().length).sort((a, b) => a.getBoundingClientRect().top - b.getBoundingClientRect().top)[0].getAttribute('data-order-id')", ct));
        var (x, y) = await PlaceOfAsync(browser, view, pressed, ct);

        // On the Orders list the row's own link takes the place, which has no shape of its own to dim; on the wide order page
        // the next button is further down the path.
        var dims = interval == 500 && view != "orders" && !(view == "details" && width >= 768);
        var control = "document.querySelector('[data-order-press-pause]')";
        // Noted in the page as it happens: on a slow computer the pause can be over before the test looks.
        await browser.EvaluateAsync<bool>($$"""
            (() => {
              window.__held = null;
              new MutationObserver(() => {
                const c = {{control}};
                if (!c || (window.__held && window.__held.c === c)) return;
                const r = c.getBoundingClientRect();
                window.__held = { c, w: r.width, h: r.height, aria: c.getAttribute('aria-disabled'), looks: !c.disabled && getComputedStyle(c).opacity === '0.45' };
              }).observe(document.documentElement, { subtree: true, attributes: true, attributeFilter: ['data-order-press-pause'] });
              return true;
            })()
            """, ct);

        // Every press begins within two seconds of the first, so it stays inside the 3 seconds. Later ones count as repeats
        // only up to 1.2 seconds apart, which a busy computer does not keep.
        var pressing = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 6 && pressing.ElapsedMilliseconds < 2000; i++)
        {
            await browser.ClickAtAsync(x, y, ct);
            await Task.Delay(interval, ct);
        }

        // Held back, and looks like it, for 3 seconds in all; then ready by itself, without a change of size.
        if (dims)
        {
            Assert.True(await browser.WaitForAsync("!!window.__held", Wait, ct), "Nothing was dimmed.");
            Assert.Equal("true", await browser.EvaluateAsync<string>("window.__held.aria", ct));
            Assert.True(await browser.EvaluateAsync<bool>("window.__held.looks", ct), "The new control does not look unavailable.");
        }

        Assert.True(await browser.WaitForAsync(NothingHeld, Wait, ct), "The control stayed unavailable.");
        if (dims)
            Assert.True(await browser.EvaluateAsync<bool>("(() => { const h = window.__held, r = h.c.getBoundingClientRect(); return !h.c.isConnected || (!h.c.hasAttribute('aria-disabled') && Math.abs(r.width - h.w) < 0.5 && Math.abs(r.height - h.h) < 0.5); })()", ct), "The control changed its size or stayed unavailable.");
        Assert.StartsWith(view switch { "orders" => "/orders?", "window" or "details" => $"/orders/details/{New[0]}", _ => "/orders/live-display" }, await browser.EvaluateAsync<string>("location.pathname + location.search", ct));
        var posts = await PostsAsync(browser, ct);
        Assert.True(posts.SequenceEqual([$"/orders/{pressed}/approve"]), $"Sent [{string.Join(", ", posts)}]: {await browser.EvaluateAsync<string>("window.__times.join(', ')", ct)}");
        Assert.Equal(OrderStatus.Preparing, await StatusAsync(pressed, ct));

        // The order's next step where it is now, after the pause.
        var ready = Inside(view);
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{ready}[data-order-action=\"mark-ready\"][data-order-id=\"{pressed}\"]')", Wait, ct), "Mark ready did not appear.");
        await WaitUntilItStandsStillAsync(browser, view, pressed, "mark-ready", ct);
        (x, y) = await PlaceOfAsync(browser, view, pressed, ct, "mark-ready");
        await browser.ClickAtAsync(x, y, ct);
        Assert.True(await browser.WaitForAsync("window.__posts.length === 2", Wait, ct), "The press after a pause did nothing.");
        Assert.Equal($"/orders/{pressed}/mark-ready", (await PostsAsync(browser, ct))[1]);
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("board")]
    [InlineData("list")]
    [InlineData("orders")]
    public async Task TwoOrders_PressedOneAfterTheOtherInDifferentPlaces_BothGo(string view)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(view, 1440, 900, ct);
        await OpenAsync(browser, view, ct);
        var first = await PlaceOfAsync(browser, view, New[2], ct);
        var second = await PlaceOfAsync(browser, view, New[0], ct);
        // The first action leaves only after both presses: once its order has moved on, the second one moves up on the Live
        // Screen, and on a slow computer that came before the second press, which then hit an empty place.
        await browser.EvaluateAsync<bool>("(() => { window.__gate = new Promise(open => window.__openGate = open); return true; })()", ct);

        await browser.ClickAtAsync(first.X, first.Y, ct);
        await browser.ClickAtAsync(second.X, second.Y, ct);

        Assert.True(await browser.WaitForAsync("window.__posts.length === 2", Wait, ct), $"The second order's press was ignored: {string.Join(", ", await PostsAsync(browser, ct))} ({await browser.EvaluateAsync<string>("window.__times.join(', ')", ct)})");
        Assert.Equal([$"/orders/{New[2]}/approve", $"/orders/{New[0]}/approve"], await PostsAsync(browser, ct));

        // Both go through.
        await browser.EvaluateAsync<bool>("(() => { window.__openGate(); return true; })()", ct);
        foreach (var id in new[] { New[2], New[0] })
        {
            Assert.True(await browser.WaitForAsync($"!!document.querySelector('[data-order-action=\"mark-ready\"][data-order-id=\"{id}\"]')", Wait, ct), $"{id} did not move on.");
            Assert.Equal(OrderStatus.Preparing, await StatusAsync(id, ct));
        }

        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// WAS-383: the Orders list is read again after an action while the mouse is down on another order's button. The list
    /// stays until the button is let go, so that press counts, and is replaced right after. Let go elsewhere, it is no
    /// press, and the list is replaced as well.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APressDuringTheOrdersListsRefresh_IsNotLost_AndTheListFollows(bool letGoOnTheButton)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("orders", 1440, 900, ct);
        await OpenAsync(browser, "orders", ct);
        var first = await PlaceOfAsync(browser, "orders", New[2], ct);
        var second = await PlaceOfAsync(browser, "orders", New[0], ct);
        // The list's answer waits until the mouse is down.
        await browser.EvaluateAsync<bool>("""
            (() => {
              const send = window.fetch;
              const gate = new Promise(open => window.__openList = open);
              window.fetch = (url, options) => {
                const answer = send(url, options);
                if (!String(url).includes('/orders/table')) return answer;
                return Promise.all([answer, gate]).then(both => { window.__listAnswered = true; return both[0]; });
              };
              return true;
            })()
            """, ct);
        await browser.ClickAtAsync(first.X, first.Y, ct);
        Assert.True(await browser.WaitForAsync("window.__posts.length === 1", Wait, ct), "The first order's press did nothing.");

        await browser.PressMouseAsync(second.X, second.Y, ct);
        await browser.EvaluateAsync<bool>("(() => { window.__openList(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync("window.__listAnswered === true", Wait, ct), "The list was not read again.");
        await Task.Delay(500, ct);
        Assert.True(await browser.EvaluateAsync<bool>($"!!document.querySelector('[data-order-action=\"approve\"][data-order-id=\"{New[2]}\"]')", ct), "The list was replaced under the press.");
        await browser.ReleaseMouseAsync(letGoOnTheButton ? second.X : 5, letGoOnTheButton ? second.Y : 5, ct);

        foreach (var id in letGoOnTheButton ? new[] { New[2], New[0] } : [New[2]])
            Assert.True(await browser.WaitForAsync($"!!document.querySelector('[data-order-action=\"mark-ready\"][data-order-id=\"{id}\"]')", TimeSpan.FromSeconds(4), ct), $"{id} did not move on: {string.Join(", ", await PostsAsync(browser, ct))}");
        Assert.Equal(letGoOnTheButton ? [$"/orders/{New[2]}/approve", $"/orders/{New[0]}/approve"] : [$"/orders/{New[2]}/approve"], await PostsAsync(browser, ct));
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("details")]
    [InlineData("window")]
    public async Task EnterHeldDown_StartsOneAction_AndANewPressStartsTheNext(string view)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(view, 1440, 900, ct);
        await OpenAsync(browser, view, ct);
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('[data-order-details-actions] [data-order-action=\"approve\"]').focus(); return true; }})()", ct);

        await browser.HoldEnterAsync(40, TimeSpan.FromMilliseconds(100), ct);

        Assert.Equal([$"/orders/{New[0]}/approve"], await PostsAsync(browser, ct));
        await WaitForThePauseToEndAsync(browser, "mark-ready", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync("window.__posts.length === 2", Wait, ct), "A new Enter did nothing.");
    }

    /// <summary>
    /// The same key again and again: it opens the question, answers it, and the focus moves to the order's next step. That
    /// step must not start: not in the routine steps while they ask, nor in the steps that always ask.
    /// </summary>
    [Theory]
    [InlineData("list", "Enter", 500, true, "approve", "mark-ready")]
    [InlineData("list", " ", 1000, true, "approve", "mark-ready")]
    [InlineData("list", "Enter", 1000, false, "hand-to-courier", "mark-delivered")]
    [InlineData("list", " ", 500, false, "hand-to-courier", "mark-delivered")]
    [InlineData("details", "Enter", 500, true, "approve", "mark-ready")]
    [InlineData("details", "Enter", 1000, true, "approve", "mark-ready")]
    [InlineData("details", " ", 500, true, "approve", "mark-ready")]
    [InlineData("details", " ", 1000, false, "approve", "mark-ready")]
    public async Task TheSameKeyRepeated_AfterAQuestionToo_StartsOneAction(string view, string key, int interval, bool asks, string action, string next)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await OpenForKeysAsync(view, asks, action, ct);

        // Every press begins inside the 3 seconds, as above. They count from the action, which a question puts off by one press.
        var last = (asks || action != "approve" ? interval : 0) + 2100;
        var pressing = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 8 && pressing.ElapsedMilliseconds < last; i++)
        {
            await browser.PressKeyAsync(key, shift: false, ct);
            await Task.Delay(interval, ct);
        }

        await WaitForThePauseToEndAsync(browser, next, ct);
        var posts = await PostsAsync(browser, ct);
        Assert.True(posts.SequenceEqual([$"/orders/{New[0]}/{action}"]), $"Sent [{string.Join(", ", posts)}]: {await browser.EvaluateAsync<string>("window.__times.join(', ')", ct)}");
        Assert.False(await browser.EvaluateAsync<bool>(QuestionOpen, ct), "The next step asked its question.");

        // After the pause the key works again on the next step, which has the focus.
        await browser.PressKeyAsync(key, shift: false, ct);
        Assert.True(await browser.WaitForAsync($"window.__posts.length === 2 || {QuestionOpen}", Wait, ct), "The key did nothing after the pause.");
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("details")]
    public async Task AfterAQuestionAnsweredByKey_TabEndsThePause(string view)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await OpenForKeysAsync(view, asks: true, "approve", ct);
        await AnswerByKeyAsync(browser, ct);
        Assert.True(await browser.WaitForAsync($"{FocusedAction} === 'mark-ready' && document.activeElement.hasAttribute('data-order-press-pause') && document.activeElement.getAttribute('aria-disabled') === 'true'", Wait, ct), "The next step is not shown as held.");

        // Tab and back: a new choice of the same control.
        await browser.PressKeyAsync("Tab", shift: false, ct);
        await browser.PressKeyAsync("Tab", shift: true, ct);
        Assert.True(await browser.EvaluateAsync<bool>($"{FocusedAction} === 'mark-ready' && !document.querySelector('[data-order-press-pause]')", ct), "Tab did not end the pause.");
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync(QuestionOpen, Wait, ct), "Enter did nothing after Tab.");
        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.True(await browser.WaitForAsync($"!document.querySelector('#waslaConfirmDialog.show') && {FocusedAction} === 'mark-ready'", Wait, ct), "The question did not close.");
    }

    [Theory]
    [InlineData("list")]
    [InlineData("details")]
    public async Task AKeysPause_DoesNotHoldTheMouse_AndTheMouseLeavesNoneForTheKeys(string view)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await OpenForKeysAsync(view, asks: true, "approve", ct);
        await AnswerByKeyAsync(browser, ct);
        Assert.True(await browser.WaitForAsync($"{FocusedAction} === 'mark-ready' && document.activeElement.hasAttribute('data-order-press-pause')", Wait, ct), "The next step is not held for the keyboard.");
        await WaitUntilItStandsStillAsync(browser, view, New[0], "mark-ready", ct);
        var (x, y) = await PlaceOfAsync(browser, view, New[0], ct, "mark-ready");
        await browser.ClickAtAsync(x, y, ct);
        Assert.True(await browser.EvaluateAsync<bool>("window.__pausedAtPress", ct), "The keyboard's pause was over before the mouse press, so this run shows nothing.");
        Assert.True(await browser.WaitForAsync(QuestionOpen, TimeSpan.FromSeconds(2), ct), "The keyboard's pause held a mouse press.");

        // Answered with the mouse once the first pause is over: the keyboard's place is not held.
        await Task.Delay(3500, ct);
        var accept = await browser.EvaluateAsync<double[]>("(() => { const r = document.querySelector('[data-wasla-confirm-accept]').getBoundingClientRect(); return [r.left + r.width / 2, r.top + r.height / 2]; })()", ct);
        await browser.ClickAtAsync(accept[0], accept[1], ct);
        Assert.True(await browser.WaitForAsync($"window.__posts.length === 2 && !document.querySelector('[data-order-action=\"mark-ready\"][data-order-id=\"{New[0]}\"]')", Wait, ct), "Mark ready was not sent.");
        await Task.Delay(300, ct);
        Assert.False(await browser.EvaluateAsync<bool>("!!document.querySelector('[data-order-press-pause]')", ct), "A mouse answer held the keyboard's place.");
    }

    /// <summary>The pause lasts 3 seconds after one press too: a press after 2 seconds is held back.</summary>
    [Fact]
    public async Task ASinglePress_HoldsTheSpotForThreeSeconds()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("focus", 1440, 900, ct);
        await OpenAsync(browser, "focus", ct);
        var (x, y) = await PlaceOfAsync(browser, "focus", New[0], ct);
        await browser.ClickAtAsync(x, y, ct);
        await Task.Delay(2000, ct);
        await browser.ClickAtAsync(x, y, ct);
        await Task.Delay(500, ct);
        Assert.Single(await PostsAsync(browser, ct));
    }

    /// <summary>
    /// On a slow connection the screen changes well after the answer. Until then the pressed button sends nothing twice, and
    /// the 3 seconds count from the change.
    /// </summary>
    [Theory]
    [InlineData("list")]
    [InlineData("focus")]
    public async Task WhenTheScreenChangesLate_TheSpotStaysHeldUntilThreeSecondsAfterThat(string view)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(view, 1440, 900, ct);
        await OpenAsync(browser, view, ct);
        await browser.EvaluateAsync<bool>("(() => { window.__slowNext = 4000; return true; })()", ct);
        var pressed = view == "focus" ? New[0] : New[2];
        var (x, y) = await PlaceOfAsync(browser, view, pressed, ct);
        await browser.ClickAtAsync(x, y, ct);
        await Task.Delay(1500, ct);
        await browser.ClickAtAsync(x, y, ct);
        Assert.True(await browser.WaitForAsync($"!document.querySelector('#ordersLiveScreenHost [data-order-action=\"approve\"][data-order-id=\"{pressed}\"]')", Wait, ct), "The order did not move on.");
        await Task.Delay(500, ct);
        await browser.ClickAtAsync(x, y, ct);
        await Task.Delay(500, ct);
        Assert.Equal([$"/orders/{pressed}/approve"], await PostsAsync(browser, ct));
    }

    /// <summary>With the question off, the steps after Ready still ask, do not point to the setting, and start on the confirm button.</summary>
    [Theory]
    [InlineData("board", "hand-to-courier", OrderFulfillmentMode.RestaurantCourier, OrderStatus.ReadyForPickup)]
    [InlineData("orders", "hand-to-courier", OrderFulfillmentMode.RestaurantCourier, OrderStatus.ReadyForPickup)]
    [InlineData("list", "mark-delivered", OrderFulfillmentMode.RestaurantCourier, OrderStatus.OnTheWay)]
    [InlineData("focus", "mark-delivered", OrderFulfillmentMode.RestaurantCourier, OrderStatus.OnTheWay)]
    [InlineData("list", "mark-delivered", OrderFulfillmentMode.CustomerPickup, OrderStatus.ReadyForPickup)]
    [InlineData("window", "hand-to-courier", OrderFulfillmentMode.RestaurantCourier, OrderStatus.ReadyForPickup)]
    [InlineData("details", "mark-delivered", OrderFulfillmentMode.RestaurantCourier, OrderStatus.OnTheWay)]
    public async Task TheStepsAfterReady_AlwaysAsk(string view, string action, OrderFulfillmentMode mode, OrderStatus status)
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var db = await DbAsync(ct))
            await db.Orders.Where(o => o.Id == New[0]).ExecuteUpdateAsync(s => s.SetProperty(o => o.InternalStatus, status).SetProperty(o => o.FulfillmentMode, mode), ct);
        await using var browser = await BrowserAsync(view, 1440, 900, ct);
        await OpenAsync(browser, view, ct, action);
        var (x, y) = await PlaceOfAsync(browser, view, New[0], ct, action);
        await browser.ClickAtAsync(x, y, ct);

        Assert.True(await browser.WaitForAsync("!!document.querySelector('#waslaConfirmDialog.show') && document.activeElement === document.querySelector('[data-wasla-confirm-accept]')", Wait, ct), "The step did not ask, or the focus is not on the confirm button.");
        Assert.DoesNotContain("Bu onayı", await browser.EvaluateAsync<string>("document.querySelector('#waslaConfirmDialog').innerText", ct));
        Assert.Empty(await PostsAsync(browser, ct));
        Assert.Equal(status, await StatusAsync(New[0], ct));
    }

    [Theory]
    [InlineData("board", 401, "Oturum süresi doldu. Devam etmek için sayfayı yenileyin.")]
    [InlineData("orders", 401, "Oturum süresi doldu. Devam etmek için sayfayı yenileyin.")]
    [InlineData("board", 403, "Bu işlem için yetkiniz yok.")]
    [InlineData("details", 403, "Bu işlem için yetkiniz yok.")]
    public async Task AnEndedSessionOrAMissingPermission_IsNamed(string view, int status, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(view, 1440, 900, ct);
        await OpenAsync(browser, view, ct);
        await browser.EvaluateAsync<bool>($"(() => {{ window.__answerWith = {status}; return true; }})()", ct);
        var (x, y) = await PlaceOfAsync(browser, view, New[0], ct);
        await browser.ClickAtAsync(x, y, ct);
        Assert.True(await browser.WaitForAsync("window.__toasts.length > 0", Wait, ct), "Nothing was said.");
        await Task.Delay(300, ct);
        var toasts = await browser.EvaluateAsync<string[]>("window.__toasts", ct);
        Assert.Contains(expected, Assert.Single(toasts));
    }

    [Theory]
    [InlineData("orders")]
    [InlineData("details")]
    [InlineData("window")]
    public async Task ARefusedAction_ShowsTheOrdersPresentStatus(string view)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(view, 1440, 900, ct);
        await OpenAsync(browser, view, ct);
        await using (var db = await DbAsync(ct))
            await db.Orders.Where(o => o.Id == New[0]).ExecuteUpdateAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.Cancelled), ct);

        var (x, y) = await PlaceOfAsync(browser, view, New[0], ct);
        await browser.ClickAtAsync(x, y, ct);

        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('[data-order-status=\"Cancelled\"][data-order-id=\"{New[0]}\"]') && !document.querySelector('[data-order-action][data-order-id=\"{New[0]}\"]')", Wait, ct),
            "The screen kept the order's old status and buttons.");
        if (view == "window")
            Assert.True(await browser.WaitForAsync("document.querySelector('[data-order-window].show [data-od-sheet]')?.getAttribute('data-order-status') === 'Cancelled' && !!document.querySelector('.wasla-orders-row[data-order-status=\"Cancelled\"]')", Wait, ct),
                "The window and its row do not both show the cancellation.");
        Assert.NotEmpty(await browser.EvaluateAsync<string[]>("window.__toasts", ct));
    }

    /// <summary>For a second: when the Live Screen draws a held button anew, it is unmarked until the next check marks it again.</summary>
    private const string NothingHeld = "(() => { const now = performance.now(); if (document.querySelector('[data-order-press-pause]')) window.__freeSince = null; else window.__freeSince ??= now; return window.__freeSince !== null && now - window.__freeSince >= 1000; })()";
    private const string QuestionOpen = "(!!document.querySelector('#waslaConfirmDialog.show') && document.activeElement === document.querySelector('[data-wasla-confirm-accept]'))";
    private const string FocusedAction = "(document.activeElement?.getAttribute('data-order-action') ?? document.activeElement?.outerHTML.slice(0, 200))";

    /// <summary>The first order's own button for the action has the focus; "ask first" for the routine steps is as given.</summary>
    private async Task<HeadlessChromium> OpenForKeysAsync(string view, bool asks, string action, CancellationToken ct)
    {
        await using (var db = await DbAsync(ct))
        {
            await db.UserOrderActionPreferences.ExecuteUpdateAsync(s => s.SetProperty(p => p.ConfirmRoutineActions, asks), ct);
            if (action == "hand-to-courier")
                await db.Orders.Where(o => o.Id == New[0]).ExecuteUpdateAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.ReadyForPickup), ct);
        }

        var browser = await BrowserAsync(view, 1440, 900, ct);
        return await browser.SetUpAsync(async started =>
        {
            await OpenAsync(started, view, ct, action, asks);
            Assert.True(await started.EvaluateAsync<bool>($"(() => {{ const b = [...document.querySelectorAll('[data-order-action=\"{action}\"][data-order-id=\"{New[0]}\"]')].find(e => e.getClientRects().length); b?.focus(); return !!b && document.activeElement === b; }})()", ct), $"No {action} to focus on {view}.");
        });
    }

    /// <summary>
    /// The next step was held back and is free again, with the focus on it. Before the screen has read the order again nothing
    /// is held either, so "nothing is held" alone would be true too early on a slow computer.
    /// </summary>
    private static async Task WaitForThePauseToEndAsync(HeadlessChromium browser, string next, CancellationToken ct)
    {
        Assert.True(await browser.WaitForAsync($"window.__heldActions.includes('{next}')", Wait, ct), $"{next} was never held back. The focus is on: {await browser.EvaluateAsync<string>(FocusedAction, ct)}");
        Assert.True(await browser.WaitForAsync(NothingHeld, Wait, ct), $"{next} stayed unavailable.");
        Assert.Equal(next, await browser.EvaluateAsync<string>(FocusedAction, ct));
    }

    /// <summary>
    /// Board and List hold back a press on an order that moved in the last 0.7 seconds (orders-live-press-guard.js). Where a
    /// press looks at something else, the order's button first stands still for longer than that.
    /// </summary>
    private static async Task WaitUntilItStandsStillAsync(HeadlessChromium browser, string view, Guid id, string action, CancellationToken ct)
    {
        if (view is not ("board" or "list"))
            return;
        Assert.True(await browser.WaitForAsync($$"""
            (() => {
              const r = document.querySelector('#ordersLiveScreenHost [data-order-action="{{action}}"][data-order-id="{{id}}"]')?.getBoundingClientRect();
              const place = r ? r.left + ' ' + r.top : null, now = performance.now();
              if (!window.__stands || window.__stands.place !== place) window.__stands = { place, since: now };
              return !!r && now - window.__stands.since >= 750;
            })()
            """, Wait, ct), $"{action} of {id} did not come to rest.");
    }

    private static async Task AnswerByKeyAsync(HeadlessChromium browser, CancellationToken ct)
    {
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync(QuestionOpen, Wait, ct), "The question did not open.");
        await Task.Delay(300, ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
    }

    private async Task<HeadlessChromium> BrowserAsync(string view, int width, int height, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync("tr-TR", width, height, mobile: width < 768, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the repeated press checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.liveScreen.viewMode', '{(view is "list" or "focus" ? view : "board")}'); return true; }})()", ct);
            await started.AddScriptBeforePageScriptsAsync(Recorder, ct);
        });
    }

    private async Task OpenAsync(HeadlessChromium browser, string view, CancellationToken ct, string action = "approve", bool asks = false)
    {
        var path = view switch
        {
            "orders" or "window" => TenantVisualWebHost.RecentOrdersPath,
            "details" => $"/orders/details/{New[0]}",
            _ => "/orders/live-display"
        };
        await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct);
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('[data-order-id=\"{New[0]}\"]')", Wait, ct), (_host.ServerErrors ?? "") + $" {path} did not show the seeded orders.");
        Assert.True(await browser.WaitForAsync($"window.WaslaOrders.actionPreference.confirmsRoutineActions() === {(asks ? "true" : "false")}", Wait, ct), "The page did not read the stored preference.");
        if (view == "focus")
        {
            await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('[data-focus-select][data-order-id=\"{New[0]}\"]').click(); return true; }})()", ct);
            Assert.True(await browser.WaitForAsync($"!!document.querySelector('#ordersLiveFocusDetail [data-order-action=\"{action}\"][data-order-id=\"{New[0]}\"]')", Wait, ct), "The order did not open.");
        }

        if (view == "window")
        {
            await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('#order-{New[0]} a.wasla-orders-row__link').click(); return true; }})()", ct);
            Assert.True(await browser.WaitForAsync($"!!document.querySelector('[data-order-window].show:not(.showing) [data-order-action=\"{action}\"][data-order-id=\"{New[0]}\"]')", Wait, ct), "The window did not open.");
        }

        await Task.Delay(400, ct);
    }

    private static bool IsOneOrder(string view) => view is "focus" or "window" or "details";

    private static string Inside(string view) => view switch { "focus" => "#ordersLiveFocusDetail ", "window" => "[data-order-window] ", _ => "" };

    /// <summary>The middle of the order's visible button, scrolled into view when it is not.</summary>
    private static async Task<(double X, double Y)> PlaceOfAsync(HeadlessChromium browser, string view, Guid id, CancellationToken ct, string action = "approve")
    {
        var inside = Inside(view);
        var place = await browser.EvaluateAsync<double[]>($$"""
            (() => {
              const b = [...document.querySelectorAll('{{inside}}[data-order-action="{{action}}"][data-order-id="{{id}}"]')].find(e => e.getClientRects().length);
              if (!b) return [];
              let r = b.getBoundingClientRect();
              if (r.top < 0 || r.bottom > innerHeight || !b.contains(document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2))) {
                b.scrollIntoView({ block: 'center', behavior: 'instant' });
                r = b.getBoundingClientRect();
              }
              return [r.left + r.width / 2, r.top + r.height / 2];
            })()
            """, ct);
        Assert.True(place.Length == 2, $"No {action} for {id} on {view}.");
        return (place[0], place[1]);
    }

    private static Task<string[]> PostsAsync(HeadlessChromium browser, CancellationToken ct) => browser.EvaluateAsync<string[]>("window.__posts", ct);

    private Task<TenantDbContext> DbAsync(CancellationToken ct) =>
        _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);

    private async Task<OrderStatus> StatusAsync(Guid id, CancellationToken ct)
    {
        await using var db = await DbAsync(ct);
        return await db.Orders.AsNoTracking().Where(o => o.Id == id).Select(o => o.InternalStatus).SingleAsync(ct);
    }

    private static void Seed(TenantDbContext db, DateTime now)
    {
        db.PrintJobs.RemoveRange(db.PrintJobs);
        db.Orders.RemoveRange(db.Orders);
        db.SaveChanges();
        db.UserOrderActionPreferences.Add(new UserOrderActionPreference { UserId = TenantVisualWebHost.OwnerId, ConfirmRoutineActions = false });
        // The oldest order is the first of the New ones on the Live Screen; the same size, so the next one lands on its place.
        for (var i = 0; i < New.Length; i++)
        {
            var number = 263 - i;
            var order = LiveScreenFocusSeed.Order(New[i], number, FoodPlatform.Yemeksepeti, $"a319-2652-n{number}", $"{number}", OrderStatus.New, now.AddMinutes(-4 + i), 120m, LiveScreenFocusSeed.Item("Lahmacun", 1, 120m));
            order.FulfillmentMode = OrderFulfillmentMode.RestaurantCourier;
            order.CustomerName = "Kurgu Müşteri";
            order.CustomerPhone = "0850 000 00 00";
            order.ChangeVersion = 1;
            db.Orders.Add(order);
        }
    }
}
