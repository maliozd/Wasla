using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Orders;
using Wasla.Application.Time;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The Live Screen's warning before a platform cancels a new order nobody accepted (WAS-367), in a real headless browser
/// against <see cref="TenantVisualWebHost"/> with fictional orders and a server clock the test moves. The page's own timer
/// is used for the moments themselves: an order then has a few seconds until its warning or its bell. With
/// <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the screens are saved as PNG files. Same browser and CDN prerequisites as
/// the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class LiveScreenAcceptDeadlineBrowserTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Limit = OrderAcceptDeadline.TimeToAccept(FoodPlatform.Yemeksepeti)!.Value;

    /// <summary>The Yemeksepeti order whose time runs out; the tests decide how long it has left.</summary>
    private static readonly Guid Waiting = Id(151);
    private static readonly Guid FreshYemeksepeti = Id(153);
    private static readonly Guid TrendyolGo = Id(152);
    private static readonly Guid Older = Id(149);

    private readonly ShiftedClock _clock = new();
    private readonly TaskCompletionSource _logos = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TenantVisualWebHost _host = null!;

    private static Guid Id(int number) => Guid.Parse($"89000000-0000-4000-8000-{number:D12}");

    public async ValueTask InitializeAsync()
    {
        // The top bar names the last order's time, with its date once the day has changed in Türkiye. A test moves the clock
        // by five minutes, so it starts after a midnight that is near.
        var untilMidnight = TimeSpan.FromDays(1) - TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneHelper.ResolveTurkeyTimeZone()).TimeOfDay;
        if (untilMidnight < TimeSpan.FromMinutes(10))
            _clock.Advance(untilMidnight + TimeSpan.FromSeconds(1));
        _host = await TenantVisualWebHost.StartAsync(seed: (db, _) => Seed(db, _clock.GetUtcNow().UtcDateTime), configureServices: services =>
        {
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
            services.AddSingleton<IStartupFilter>(new HeldLogos(_logos.Task));
        });
        // Print Bridge counts as seen however far a test moves the clock, so the header above the orders stays as it is.
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<CentralDbContext>().PrintBridgeDevices.ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, DateTime.UtcNow.AddHours(1)));
    }

    public async ValueTask DisposeAsync()
    {
        _logos.TrySetResult();
        await _host.DisposeAsync();
    }

    /// <summary>
    /// The order gains its marks at 4 and at 2 minutes left and keeps a calm text once its time is up, and no card, button
    /// or line of the screen moves for it.
    /// </summary>
    [Theory]
    [InlineData("board", "tr-TR", 1440, 900, "light")]
    [InlineData("board", "ru-RU", 1024, 768, "dark")]
    [InlineData("board", "tr-TR", 390, 844, "dark")]
    [InlineData("focus", "tr-TR", 1440, 900, "dark")]
    [InlineData("focus", "ar-SA", 1024, 768, "light")]
    [InlineData("focus", "ru-RU", 390, 844, "light")]
    public async Task TheWarning_ShowsHowLongIsLeft_AndMovesNothing(string view, string culture, int width, int height, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await LeaveAsync(Waiting, TimeSpan.FromSeconds(280), ct);
        await using var browser = await OpenAsync(view, culture, width, height, theme, ct);
        var before = await StateAsync(browser, view, ct);
        Assert.Equal("waiting", before.Phase);
        Assert.Equal("", before.Text);

        var phases = new List<string>();
        foreach (var (move, phase, minutes) in new[] { (60, "warning", "4"), (60, "warning", "3"), (60, "urgent", "2"), (60, "urgent", "1"), (60, "over", "") })
        {
            await MoveClockAsync(browser, TimeSpan.FromSeconds(move), ct);
            var state = await StateAsync(browser, view, ct);
            var where = $"{view} {culture} {width}: {phase} {minutes}: {state}";
            Assert.True(state.Phase == phase, where);
            Assert.True(minutes.Length == 0 ? state.Text.Length > 0 && !state.Text.Any(char.IsDigit) : state.Text.Contains(minutes, StringComparison.Ordinal), where);
            Assert.True(state.Boxes == before.Boxes, $"Something moved: {string.Join(" | ", before.Boxes.Split(' ').Except(state.Boxes.Split(' ')).Take(3))} became {string.Join(" | ", state.Boxes.Split(' ').Except(before.Boxes.Split(' ')).Take(3))}. {where}");
            Assert.True(state.Bar == before.Bar, $"The bar moved: {before.Bar} became {state.Bar}. {where}");
            Assert.True(state.Toast == (minutes.Length == 0 ? "" : $"151 Yemeksepeti | {Sentence(culture, minutes)}"), $"The toast says \"{state.Toast}\". {where}");
            Assert.True(state.ToastFault.Length == 0, $"The toast {state.ToastFault}. {where}");
            Assert.True(state.Contrast >= 4.5, where);
            if (view != "focus")
                Assert.True(state.OwnEdge == (phase is "warning" or "urgent"), $"The card's border {(state.OwnEdge ? "differs from" : "is that of")} another New card's. {where}");
            Assert.True(state.Sideways <= 0 && !state.Cut, where);
            Assert.Equal("none", state.Animation);
            phases.Add(state.Look);
        }

        // Each phase has a look of its own, and it is not the colour alone: the words are there in every one of them.
        Assert.Equal(3, phases.Distinct().Count());
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// A platform's logo that arrives after its order moves nothing: its place is kept from the start.
    /// </summary>
    [Theory]
    [InlineData("ru-RU", 1180, 820)]
    [InlineData("ar-SA", 390, 844)]
    public async Task InTheList_ALogoThatArrivesLate_MovesNothing(string culture, int width, int height)
    {
        var ct = TestContext.Current.CancellationToken;
        await LeaveAsync(Waiting, TimeSpan.FromSeconds(280), ct);
        await using var browser = await OpenAsync("list", culture, width, height, "light", ct);
        const string logos = "[...document.querySelectorAll('#ordersLiveScreenHost .platform-badge__icon')]";
        // The same logos again as new images, whose files the server holds back.
        Assert.True(await browser.EvaluateAsync<bool>($$"""
            (() => {
              WaslaOrders.liveStore.setPollingIntervalMs(600000);
              for (const old of {{logos}}) { const logo = new Image(); logo.className = old.className; logo.alt = ''; logo.src = old.getAttribute('src') + '?held'; old.replaceWith(logo); }
              return {{logos}}.length > 0 && {{logos}}.every(i => !i.complete);
            })()
            """, ct), "The logos were there at once, so the test shows nothing.");
        var before = await StateAsync(browser, "list", ct);
        var places = await browser.EvaluateAsync<string>($"{logos}.map(i => i.getBoundingClientRect().width.toFixed(1)).join()", ct);
        _logos.TrySetResult();
        Assert.True(await browser.WaitForAsync($"{logos}.every(i => i.complete && i.naturalWidth > 0)", Wait, ct), "The logos did not arrive.");
        var after = await StateAsync(browser, "list", ct);
        Assert.True(after.Boxes == before.Boxes, $"Something moved: {string.Join(" | ", before.Boxes.Split(' ').Except(after.Boxes.Split(' ')).Take(3))} became {string.Join(" | ", after.Boxes.Split(' ').Except(before.Boxes.Split(' ')).Take(3))}.");
        Assert.Equal(places, await browser.EvaluateAsync<string>($"{logos}.map(i => i.getBoundingClientRect().width.toFixed(1)).join()", ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// The List: from the warning on, the order goes to the top with the time left in the place of its waiting time, and
    /// from two minutes on its line is red. While it is in sight there is no toast; scrolled away the toast names it, in the
    /// middle, and leads back to it without pressing anything.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1440, 700, "light")]
    [InlineData("ar-SA", 1440, 700, "dark")]
    [InlineData("ru-RU", 390, 700, "light")]
    public async Task InTheList_TheWarnedOrderGoesToTheTop_AndTheToastIsOnlyForOneOutOfSight(string culture, int width, int height, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        const string first = "document.querySelector('#ordersLiveScreenHost .wasla-live-line').dataset.orderId";
        const string hidden = "document.getElementById('ordersLiveAcceptToast').hidden";
        await AddNewerOrdersAsync(14, ct);
        // The platform of this one cancels nothing, however long it waits.
        await LeaveAsync(TrendyolGo, TimeSpan.FromMinutes(-5), ct);
        await LeaveAsync(Waiting, TimeSpan.FromSeconds(280), ct);
        await using var browser = await OpenAsync("list", culture, width, height, theme, ct);
        await browser.EvaluateAsync<bool>("""
            (() => {
              window.__posts = [];
              const real = window.fetch.bind(window);
              window.fetch = (url, options) => { if (options && options.method === 'POST') window.__posts.push(String(url)); return real(url, options); };
              return true;
            })()
            """, ct);
        Assert.Equal(TrendyolGo.ToString(), await browser.EvaluateAsync<string>(first, ct));

        var looks = new List<string>();
        foreach (var (phase, minutes) in new[] { ("warning", "4"), ("warning", "3"), ("urgent", "2"), ("urgent", "1"), ("over", "") })
        {
            await MoveClockAsync(browser, TimeSpan.FromSeconds(60), ct);
            var state = await StateAsync(browser, "list", ct);
            var where = $"{culture} {width}: {phase} {minutes}: {state}";
            Assert.True(state.Phase == phase, where);
            Assert.True(minutes.Length == 0 ? state.Text.Length > 0 && !state.Text.Any(char.IsDigit) : state.Text.Contains(minutes, StringComparison.Ordinal), where);
            // Out of time it waits like the others, and the other one waits longer.
            Assert.True(await browser.EvaluateAsync<string>(first, ct) == (phase == "over" ? TrendyolGo : Waiting).ToString(), where);
            Assert.True(state.Toast.Length == 0 && state.Contrast >= 4.5 && state.Sideways <= 0 && !state.Cut && state.Animation == "none", where);
            looks.Add(state.Look);

            if (minutes is "3" or "1")
            {
                await browser.EvaluateAsync<bool>("(() => { scrollTo({ top: 100000, behavior: 'instant' }); return true; })()", ct);
                Assert.True(await browser.WaitForAsync($"!{hidden}", Wait, ct), $"The order is out of sight and no toast says so. {where}");
                var away = await StateAsync(browser, "list", ct);
                Assert.Equal($"151 Yemeksepeti | {Sentence(culture, minutes)}", away.Toast);
                Assert.Equal("", away.ToastFault);
                Assert.True(width < 768 || await browser.EvaluateAsync<bool>("(() => { const t = document.getElementById('ordersLiveAcceptToast').getBoundingClientRect(); return [...document.querySelectorAll('.wasla-live-line__button')].every(b => { const r = b.getBoundingClientRect(); return r.right <= t.left || r.left >= t.right; }); })()", ct), "The toast stands over the steps.");
                await SaveScreenshotAsync(browser, $"list-{culture[..2]}-{width}-{theme}-uzakta-{minutes}", ct);
                await ClickToastAsync(browser, "go", ct);
                Assert.True(await browser.WaitForAsync($"{OnScreen} && {hidden}", Wait, ct), "The order did not come into view, or the toast stayed.");
                Assert.True(await browser.EvaluateAsync<bool>($"document.activeElement === {Card(Waiting)} && {Card(Waiting)}.classList.contains('is-pointed-out')", ct), "The order has no focus or no ring.");
            }
        }

        Assert.Equal(3, looks.Distinct().Count());
        Assert.False(await browser.EvaluateAsync<bool>("!!document.querySelector('.modal.show')", ct), "A dialog opened.");
        Assert.Empty(await browser.EvaluateAsync<string[]>("window.__posts", ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The page's own timer: the warning and the bell come at their moment, not with the next read.</summary>
    [Fact]
    public async Task TheWarningAndTheTwoBells_ComeByThemselves_AndEachRingsOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        await LeaveAsync(Waiting, OrderAcceptDeadline.WarnBefore + TimeSpan.FromMinutes(2), ct);
        await using var browser = await OpenAsync("board", "tr-TR", 1440, 900, "light", ct);
        Assert.Equal("waiting", (await StateAsync(browser, "board", ct)).Phase);
        // The short time starts now, so a slow start of the browser does not use it up.
        await LeaveAsync(Waiting, OrderAcceptDeadline.WarnBefore + TimeSpan.FromSeconds(4), ct);
        await StopReadingAsync(browser, ct);
        Assert.True(await browser.WaitForAsync($"{Card(Waiting)}.dataset.acceptPhase === 'warning'", Wait, ct), "The warning did not come by itself.");
        Assert.Equal("4 dk içinde onaylanmazsa iptal olur", (await StateAsync(browser, "board", ct)).Text);
        Assert.Equal("Sipariş 151: 4 dk içinde onaylanmazsa iptal olur", await browser.EvaluateAsync<string>("document.getElementById('ordersLiveAcceptDeadline').textContent", ct));
        Assert.True(await browser.WaitForAsync("!document.getElementById('ordersLiveAcceptToast').hidden && window.__rings.length > 0", Wait, ct), "The toast did not open with its sound.");
        await ReadAsync(browser, ct);
        Assert.Equal(1, await RingsAsync(browser, ct));

        // 2 minutes and 4 seconds are left after this, on the server and on the page.
        await LeaveAsync(Waiting, OrderAcceptDeadline.RingBefore + TimeSpan.FromSeconds(4), ct);
        await ReadAsync(browser, ct);
        Assert.True(await browser.WaitForAsync("window.__rings.length > 1", Wait, ct), "The second bell did not ring.");
        Assert.Equal("urgent", (await StateAsync(browser, "board", ct)).Phase);
        Assert.Contains("bell2", await browser.EvaluateAsync<string>("window.__rings[0]", ct));
        await ReadAsync(browser, ct);
        await MoveClockAsync(browser, TimeSpan.FromSeconds(30), ct);
        Assert.Equal(2, await RingsAsync(browser, ct));

        // The same tab again, and another tab: the order's marks are there, and nothing rings a second time.
        await LoadAsync(browser, ct);
        Assert.Equal("urgent", (await StateAsync(browser, "board", ct)).Phase);
        await ReadAsync(browser, ct);
        Assert.Equal(0, await RingsAsync(browser, ct));
        await using var second = await OpenAsync("list", "tr-TR", 1440, 900, "light", ct);
        Assert.Equal("urgent", (await StateAsync(second, "list", ct)).Phase);
        await ReadAsync(second, ct);
        Assert.Equal(0, await RingsAsync(second, ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// An order approved, rejected or cancelled somewhere else since the last read does not ring: the page reads again
    /// before the bell. The marks go with the order.
    /// </summary>
    [Theory]
    [InlineData(OrderStatus.Preparing)]
    [InlineData(OrderStatus.Cancelled)]
    public async Task AnOrderAnsweredInBetween_DoesNotRing(OrderStatus status)
    {
        var ct = TestContext.Current.CancellationToken;
        await LeaveAsync(Waiting, OrderAcceptDeadline.WarnBefore - TimeSpan.FromSeconds(10), ct);
        await using var browser = await OpenAsync("board", "tr-TR", 1440, 900, "light", ct);
        Assert.Equal("warning", (await StateAsync(browser, "board", ct)).Phase);
        await LeaveAsync(Waiting, OrderAcceptDeadline.RingBefore + TimeSpan.FromSeconds(8), ct);
        await StopReadingAsync(browser, ct);
        await using (var db = await DbAsync(ct))
            await db.Orders.Where(o => o.Id == Waiting).ExecuteUpdateAsync(s => s.SetProperty(o => o.InternalStatus, status).SetProperty(o => o.ChangeVersion, o => o.ChangeVersion + 1), ct);

        Assert.True(await browser.WaitForAsync($"({Card(Waiting)}?.dataset.orderStatus ?? 'Cancelled') === '{status}'", Wait, ct), "The page did not read again at the bell's moment.");
        Assert.False(await browser.EvaluateAsync<bool>($"!!{Card(Waiting)}?.dataset.acceptPhase || !!{Card(Waiting)}?.querySelector('[data-accept-deadline]')", ct));
        Assert.Equal(0, await RingsAsync(browser, ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>Approve on the warned card itself: the order moves on and its marks and its bell are gone.</summary>
    [Fact]
    public async Task Approve_EndsTheWarningAndTheBell()
    {
        var ct = TestContext.Current.CancellationToken;
        await LeaveAsync(Waiting, OrderAcceptDeadline.WarnBefore - TimeSpan.FromSeconds(10), ct);
        await using var browser = await OpenAsync("list", "tr-TR", 1440, 900, "light", ct);
        Assert.Equal("warning", (await StateAsync(browser, "list", ct)).Phase);
        await browser.EvaluateAsync<bool>($"(() => {{ {Card(Waiting)}.querySelector('[data-order-action=\"approve\"]').click(); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#waslaConfirmDialog.show [data-wasla-confirm-accept], #waslaConfirmDialog.show .btn-success, #waslaConfirmDialog.show .btn-primary')", Wait, ct), "Approve did not ask.");
        await Task.Delay(500, ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync($"{Card(Waiting)}?.dataset.orderStatus === 'Preparing'", Wait, ct), $"The order was not approved. {_host.ServerErrors}");
        Assert.False(await browser.EvaluateAsync<bool>($"'acceptPhase' in {Card(Waiting)}.dataset || !!{Card(Waiting)}.querySelector('[data-accept-deadline]')", ct));
        await MoveClockAsync(browser, TimeSpan.FromSeconds(30), ct);
        Assert.Equal(0, await RingsAsync(browser, ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// The warned order stands below the fold, because the newest orders come first. The toast leads to it: the order is on
    /// the screen, has the keyboard focus and a calm ring, and nothing was pressed or opened. In Focus it is selected.
    /// </summary>
    [Theory]
    [InlineData("board", "tr-TR", 1440, 700, false)]
    [InlineData("board", "tr-TR", 390, 700, false)]
    [InlineData("board", "tr-TR", 860, 700, true)]
    [InlineData("focus", "tr-TR", 1366, 600, true)]
    [InlineData("focus", "tr-TR", 390, 600, false)]
    public async Task TheToast_LeadsToAnOrderBelowTheFold(string view, string culture, int width, int height, bool byKeyboard)
    {
        var ct = TestContext.Current.CancellationToken;
        await AddNewerOrdersAsync(8, ct);
        await LeaveAsync(Waiting, TimeSpan.FromSeconds(200), ct);
        await using var browser = await OpenAsync(view, culture, width, height, "light", ct, select: false);
        await browser.EvaluateAsync<bool>("""
            (() => {
              window.__posts = [];
              const real = window.fetch.bind(window);
              window.fetch = (url, options) => { if (options && options.method === 'POST') window.__posts.push(String(url)); return real(url, options); };
              return true;
            })()
            """, ct);
        Assert.False(await browser.EvaluateAsync<bool>(OnScreen, ct), "The order is on the screen before the button is pressed, so the test shows nothing.");
        var names = await browser.AccessibleNodesAsync("#ordersLiveAcceptToast, #ordersLiveAcceptToast button", ct);
        Assert.Equal(culture switch
        {
            "ru-RU" => ["group: 151 Yemeksepeti", "button: К заказу", "button: Закрыть"],
            "ar-SA" => ["group: 151 Yemeksepeti", "button: إلى الطلب", "button: إغلاق"],
            _ => (string[])["group: 151 Yemeksepeti", "button: Siparişe git", "button: Kapat"]
        }, names.Select(n => $"{n.Role}: {n.Name}"));
        if (byKeyboard)
        {
            // A key held down on the button presses nothing on the order it leads to.
            await browser.EvaluateAsync<bool>("(() => { document.querySelector('[data-accept-toast-go]').focus(); return true; })()", ct);
            await browser.HoldEnterAsync(6, TimeSpan.FromMilliseconds(40), ct);
        }
        else
        {
            await ClickToastAsync(browser, "go", ct);
        }

        if (view == "focus" && width < 768)
        {
            // The opened order fills the phone and hides the bar; the toast stands under the way back.
            Assert.True(await browser.WaitForAsync($"document.querySelector('.wasla-live-focus--show-detail #ordersLiveFocusDetail .wasla-live-detail')?.dataset.orderId === '{Waiting}'", Wait, ct), "The order did not open on the phone.");
            Assert.True(await browser.EvaluateAsync<bool>("""
                (() => {
                  const t = document.getElementById('ordersLiveAcceptToast').getBoundingClientRect(), back = document.querySelector('[data-focus-back]').getBoundingClientRect();
                  const actions = document.querySelector('.wasla-focus-order__actions').getBoundingClientRect();
                  return t.height > 0 && back.height > 0 && t.top >= back.bottom - 1 && t.top <= back.bottom + 16 && t.bottom < actions.top && t.left >= 0 && t.right <= innerWidth;
                })()
                """, ct), "The toast is not under the way back.");
        }
        else
        {
            Assert.True(await browser.WaitForAsync(OnScreen, Wait, ct), "The order did not come into view, clear of the toast.");
            Assert.True(await browser.EvaluateAsync<bool>($"document.activeElement === {Card(Waiting)} && {Card(Waiting)}.classList.contains('is-pointed-out')", ct), "The order has no focus or no ring.");
            Assert.Equal("none", await browser.EvaluateAsync<string>($"getComputedStyle({Card(Waiting)}).animationName", ct));
            if (view == "focus")
                Assert.True(await browser.WaitForAsync($"{Card(Waiting)}.getAttribute('aria-pressed') === 'true' && document.querySelector('#ordersLiveFocusDetail .wasla-live-detail')?.dataset.orderId === '{Waiting}'", Wait, ct), "Focus did not select the order.");
            // The ring goes by itself; pressing again with the order on the screen moves nothing.
            Assert.True(await browser.WaitForAsync($"!{Card(Waiting)}.classList.contains('is-pointed-out')", Wait, ct), "The ring stays.");
            const string place = "[scrollX, scrollY, document.getElementById('ordersLiveScreenHost').scrollTop, document.querySelector('.wasla-live-focus__queue')?.scrollTop ?? 0].join()";
            await browser.WaitForAsync("new Promise(r => { const y = scrollY; setTimeout(() => r(y === scrollY), 200); })", Wait, ct);
            var before = await browser.EvaluateAsync<string>(place, ct);
            await ClickToastAsync(browser, "go", ct);
            Assert.True(await browser.WaitForAsync($"{Card(Waiting)}.classList.contains('is-pointed-out')", Wait, ct), "The second press points nothing out.");
            Assert.Equal(before, await browser.EvaluateAsync<string>(place, ct));
        }

        Assert.Equal("New", await browser.EvaluateAsync<string>($"{Card(Waiting)}.dataset.orderStatus", ct));
        Assert.False(await browser.EvaluateAsync<bool>("!!document.querySelector('.modal.show')", ct), "A dialog opened.");
        Assert.Empty(await browser.EvaluateAsync<string[]>("window.__posts", ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>Two orders: the one with the least time is named with "+1", and once it is answered the other one.</summary>
    [Fact]
    public async Task WithTwoOrders_TheToastNamesTheMostUrgent_ThenTheNext_ThenIsGone()
    {
        var ct = TestContext.Current.CancellationToken;
        await LeaveAsync(Waiting, TimeSpan.FromSeconds(235), ct);
        await LeaveAsync(FreshYemeksepeti, TimeSpan.FromSeconds(115), ct);
        await using var browser = await OpenAsync("board", "tr-TR", 390, 844, "light", ct);
        var both = await StateAsync(browser, "board", ct);
        Assert.Equal("153 Yemeksepeti +1 | 2 dk içinde onaylanmazsa iptal olur", both.Toast);
        Assert.Equal("", both.ToastFault);
        Assert.Equal("153 Yemeksepeti , 1 sipariş daha", Assert.Single(await browser.AccessibleNodesAsync("#ordersLiveAcceptToast", ct)).Name);
        Assert.Equal(1, await browser.EvaluateAsync<int>("document.querySelectorAll('.wasla-accept-toast:not([hidden])').length", ct));

        await AnswerAsync(FreshYemeksepeti, ct);
        await ReadAsync(browser, ct);
        Assert.Equal("151 Yemeksepeti | 4 dk içinde onaylanmazsa iptal olur", (await StateAsync(browser, "board", ct)).Toast);

        await browser.EvaluateAsync<bool>("(() => { document.querySelector('[data-accept-toast-go]').focus(); return true; })()", ct);
        await AnswerAsync(Waiting, ct);
        await ReadAsync(browser, ct);
        Assert.Equal("true,ordersLiveScreenHost", await browser.EvaluateAsync<string>("[document.getElementById('ordersLiveAcceptToast').hidden, document.activeElement.id].join()", ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>Closed at 4 minutes, the toast stays closed until 2 minutes are left; closed there, it is gone for the order.</summary>
    [Fact]
    public async Task AClosedToast_ComesBackAtTwoMinutes()
    {
        var ct = TestContext.Current.CancellationToken;
        const string shown = "!document.getElementById('ordersLiveAcceptToast').hidden";
        await LeaveAsync(Waiting, TimeSpan.FromSeconds(230), ct);
        await using var browser = await OpenAsync("board", "tr-TR", 1440, 900, "light", ct);
        await ClickToastAsync(browser, "close", ct);
        Assert.False(await browser.EvaluateAsync<bool>(shown, ct));
        Assert.Equal("warning", (await StateAsync(browser, "board", ct)).Phase);
        await MoveClockAsync(browser, TimeSpan.FromSeconds(60), ct);
        Assert.False(await browser.EvaluateAsync<bool>(shown, ct), "A new read opened the closed toast.");
        await MoveClockAsync(browser, TimeSpan.FromSeconds(60), ct);
        Assert.Equal("151 Yemeksepeti | 2 dk içinde onaylanmazsa iptal olur", (await StateAsync(browser, "board", ct)).Toast);
        await ClickToastAsync(browser, "close", ct);
        await MoveClockAsync(browser, TimeSpan.FromSeconds(60), ct);
        Assert.False(await browser.EvaluateAsync<bool>(shown, ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// The toast blinks slowly by its tone, more strongly from 2 minutes on; under reduced motion it stands filled. Its
    /// words are never less than 4.5:1 while it blinks (the check of the first test covers the whole cycle).
    /// </summary>
    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public async Task TheToast_BlinksSlowly_AndNotUnderReducedMotion(string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        const string look = """
            (() => {
              const toast = document.getElementById('ordersLiveAcceptToast'), style = getComputedStyle(toast);
              const blink = toast.getAnimations().find(a => a.animationName === 'waslaAcceptToastBlink');
              toast.getAnimations().filter(a => a.animationName === 'waslaAcceptToastIn').forEach(a => a.finish());
              if (!blink) return { ms: 0, from: style.backgroundColor, to: style.backgroundColor, seen: 1 };
              const { delay, duration, iterations } = blink.effect.getTiming();
              blink.pause();
              blink.currentTime = delay; const from = getComputedStyle(toast).backgroundColor;
              blink.currentTime = delay + duration / 2; const to = getComputedStyle(toast).backgroundColor;
              const seen = Number(getComputedStyle(toast).opacity);
              blink.play();
              return { ms: iterations === Infinity ? duration : -1, from, to, seen };
            })()
            """;
        await LeaveAsync(Waiting, TimeSpan.FromSeconds(200), ct);
        await using var browser = await OpenAsync("board", "tr-TR", 1440, 900, theme, ct);
        var soft = await browser.EvaluateAsync<JsonElement>(look, ct);
        await LeaveAsync(Waiting, TimeSpan.FromSeconds(100), ct);
        await ReadAsync(browser, ct);
        var strong = await browser.EvaluateAsync<JsonElement>(look, ct);
        foreach (var blinking in new[] { soft, strong })
        {
            Assert.InRange(blinking.GetProperty("ms").GetDouble(), 1500, 2000);
            Assert.NotEqual(blinking.GetProperty("from").GetString(), blinking.GetProperty("to").GetString());
            Assert.Equal(1, blinking.GetProperty("seen").GetDouble());
        }
        Assert.True(strong.GetProperty("ms").GetDouble() < soft.GetProperty("ms").GetDouble());

        await browser.SetReducedMotionAsync("reduce", ct);
        var still = await browser.EvaluateAsync<JsonElement>(look, ct);
        await LeaveAsync(Waiting, TimeSpan.FromSeconds(200), ct);
        await ReadAsync(browser, ct);
        Assert.Equal(still.ToString(), (await browser.EvaluateAsync<JsonElement>(look, ct)).ToString());
        Assert.Equal(0, still.GetProperty("ms").GetDouble());
        Assert.True((await StateAsync(browser, "board", ct)).Contrast >= 4.5);
        Assert.NotEqual(soft.GetProperty("from").GetString(), still.GetProperty("from").GetString());
    }

    /// <summary>
    /// The page's other toasts stand beside it, the bar's settings menu opens over it, a dialog lies above it, and the
    /// button of the blocked-sound warning stays free.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1440, 900)]
    [InlineData("ar-SA", 1440, 900)]
    [InlineData("ru-RU", 1280, 800)]
    [InlineData("ar-SA", 1024, 768)]
    [InlineData("tr-TR", 820, 1180)]
    [InlineData("tr-TR", 390, 844)]
    public async Task TheToast_LeavesTheRestOfThePageUsable(string culture, int width, int height)
    {
        var ct = TestContext.Current.CancellationToken;
        await LeaveAsync(Waiting, TimeSpan.FromSeconds(200), ct);
        await using var browser = await OpenAsync("board", culture, width, height, "light", ct);
        var beside = await browser.EvaluateAsync<string>("""
            (async () => {
              for (const n of [1, 2, 3]) WaslaToast.success('Sipariş onaylandı ve hazırlanıyor.', { key: 'beside-' + n, durationMs: 60000 });
              await new Promise(r => setTimeout(r, 400));
              const mine = document.getElementById('ordersLiveAcceptToast').getBoundingClientRect();
              const over = [...document.querySelectorAll('.wasla-toast')].map(t => t.getBoundingClientRect()).filter(o => o.right > mine.left && o.left < mine.right && o.bottom > mine.top && o.top < mine.bottom).length;
              const start = document.documentElement.dir === 'rtl' ? mine.left - (innerWidth - document.documentElement.clientWidth) : document.documentElement.clientWidth - mine.right;
              document.querySelectorAll('.wasla-toast').forEach(t => t.remove());
              return `${over} over, ${start <= 24 ? 'at the end' : 'elsewhere'}`;
            })()
            """, ct);
        Assert.Equal("0 over, at the end", beside);

        const string onTop = """
            (selector => { const e = document.querySelector(selector), r = e.getBoundingClientRect(), t = document.getElementById('ordersLiveAcceptToast').getBoundingClientRect();
              const x = (Math.max(r.left, t.left) + Math.min(r.right, t.right)) / 2, y = (Math.max(r.top, t.top) + Math.min(r.bottom, t.bottom)) / 2;
              return r.width > 0 && (r.bottom <= t.top || r.top >= t.bottom || r.right <= t.left || r.left >= t.right || e.contains(document.elementFromPoint(x, y))); })
            """;
        await browser.EvaluateAsync<bool>("(() => { document.getElementById('ordersLiveDisplaySettingsToggle').click(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync($"document.getElementById('ordersLiveDisplaySettingsMenu').classList.contains('show') && {onTop}('#ordersLiveDisplaySettingsMenu')", Wait, ct), "The settings menu lies under the toast.");
        await browser.EvaluateAsync<bool>("(() => { document.getElementById('ordersLiveDisplaySettingsToggle').click(); return true; })()", ct);
        await browser.EvaluateAsync<bool>($"(() => {{ WaslaOrders.liveDetailModal.open('{TrendyolGo}', null); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('#ordersLiveDetailModal.show [data-order-id]') && document.getElementById('ordersLiveDetailModal').contains(document.elementFromPoint(document.getElementById('ordersLiveAcceptToast').getBoundingClientRect().left + 20, document.getElementById('ordersLiveAcceptToast').getBoundingClientRect().top + 20))", Wait, ct), "The toast lies over the order dialog.");
        // Bootstrap takes no Escape while the dialog fades in.
        await Task.Delay(500, ct);
        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.True(await browser.WaitForAsync("!document.querySelector('.modal.show') && !document.querySelector('.modal-backdrop')", Wait, ct), "The dialog did not close.");

        // While its sound plays, the button that stops it moves neither the bar's height nor the orders under it.
        var heights = await browser.EvaluateAsync<string>("""
            (() => {
              const at = () => [document.querySelector('.wasla-live-display-header').offsetHeight, ...[...document.querySelectorAll('.wasla-live-screen-view-switch__option, #ordersLiveDisplaySettingsToggle, #ordersLiveScreenHost')].map(e => Math.round(e.getBoundingClientRect().left) + ':' + Math.round(e.getBoundingClientRect().top))].join(' ');
              const stop = document.getElementById('ordersLiveDisplayStopSound'), before = at();
              stop.hidden = false; stop.classList.remove('d-none');
              const during = at(), r = stop.getBoundingClientRect(), free = stop.contains(document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2)) && r.width >= 40 && r.left >= 0 && r.right <= innerWidth
                && ![...document.querySelectorAll('.wasla-live-screen-view-switch, #ordersLiveDisplaySettingsToggle')].some(e => { const o = e.getBoundingClientRect(); return o.right > r.left + 1 && o.left < r.right - 1 && o.bottom > r.top && o.top < r.bottom; });
              stop.hidden = true; stop.classList.add('d-none');
              return before === during && free ? '' : `${before} became ${during}, can be pressed: ${free}`;
            })()
            """, ct);
        Assert.Equal("", heights);

        // The browser refused the sound: the warning's button can be reached beside the toast.
        await browser.EvaluateAsync<bool>("""
            (() => {
              for (const id of ['ordersLiveDisplaySoundBanner', 'ordersLiveDisplayEnableNotificationSound']) { const e = document.getElementById(id); e.hidden = false; e.classList.remove('d-none'); }
              scrollTo({ top: 0, behavior: 'instant' });
              return true;
            })()
            """, ct);
        Assert.True(await browser.WaitForAsync("(() => { const b = document.getElementById('ordersLiveDisplayEnableNotificationSound'), r = b.getBoundingClientRect(); return [[.1, .1], [.9, .1], [.5, .5], [.1, .9], [.9, .9]].every(([x, y]) => b.contains(document.elementFromPoint(r.left + r.width * x, r.top + r.height * y))); })()", Wait, ct), "The toast covers the button that turns the sound on.");
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>A user who switched the new-order sound off sees the warning and hears nothing.</summary>
    [Fact]
    public async Task WithTheSoundOff_NothingRings()
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var db = await DbAsync(ct))
            await db.UserNotificationSettings.Where(s => s.UserId == TenantVisualWebHost.OwnerId).ExecuteUpdateAsync(s => s.SetProperty(n => n.NewOrderSoundEnabled, false), ct);
        await LeaveAsync(Waiting, OrderAcceptDeadline.RingBefore + TimeSpan.FromSeconds(3), ct);
        await using var browser = await OpenAsync("board", "tr-TR", 1440, 900, "light", ct, sound: false);
        Assert.True(await browser.WaitForAsync($"{Card(Waiting)}.dataset.acceptPhase === 'urgent'", Wait, ct));
        await ReadAsync(browser, ct);
        Assert.Equal(0, await RingsAsync(browser, ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The pictures for the owner: every view before the warning, at 4 and at 2 minutes left.</summary>
    [Theory]
    [InlineData("board", "tr-TR", 1440, 900, "light")]
    [InlineData("board", "tr-TR", 1440, 900, "dark")]
    [InlineData("board", "tr-TR", 390, 844, "light")]
    [InlineData("list", "tr-TR", 1440, 900, "light")]
    [InlineData("list", "tr-TR", 1440, 900, "dark")]
    [InlineData("list", "tr-TR", 390, 844, "light")]
    [InlineData("list", "ar-SA", 1440, 900, "light")]
    [InlineData("focus", "tr-TR", 1440, 900, "light")]
    [InlineData("focus", "tr-TR", 1440, 900, "dark")]
    [InlineData("focus", "tr-TR", 390, 844, "light")]
    public async Task Screens(string view, string culture, int width, int height, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await LeaveAsync(Waiting, TimeSpan.FromSeconds(290), ct);
        await using var browser = await OpenAsync(view, culture, width, height, theme, ct);
        foreach (var (move, name, phase) in new[] { (0, "once", "waiting"), (60, "4dk", "warning"), (120, "2dk", "urgent"), (120, "bitti", "over") })
        {
            await MoveClockAsync(browser, TimeSpan.FromSeconds(move), ct);
            Assert.Equal(phase, (await StateAsync(browser, view, ct)).Phase);
            await browser.EvaluateAsync<bool>($"(() => {{ {Card(Waiting)}.scrollIntoView({{ block: 'nearest', behavior: 'instant' }}); return true; }})()", ct);
            await SaveScreenshotAsync(browser, $"{view}-{culture[..2]}-{width}-{theme}-{name}", ct);
        }
        if (view == "focus" && width < 768)
        {
            await LeaveAsync(Waiting, TimeSpan.FromSeconds(110), ct);
            await ReadAsync(browser, ct);
            await browser.EvaluateAsync<bool>($"(() => {{ {Card(Waiting)}.click(); return true; }})()", ct);
            Assert.True(await browser.WaitForAsync("document.querySelector('#ordersLiveFocusDetail .wasla-live-detail')?.dataset.acceptPhase === 'urgent'", Wait, ct));
            await SaveScreenshotAsync(browser, $"{view}-{culture[..2]}-{width}-{theme}-siparis", ct);
        }
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The pictures of the toast: the warned order below the fold at 4 and at 2 minutes left, two orders, and after a press.</summary>
    [Theory]
    [InlineData("board", "tr-TR", 1440, 900, "light")]
    [InlineData("board", "tr-TR", 1440, 900, "dark")]
    [InlineData("board", "tr-TR", 390, 844, "light")]
    [InlineData("focus", "tr-TR", 1440, 900, "light")]
    public async Task ToastScreens(string view, string culture, int width, int height, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await AddNewerOrdersAsync(6, ct);
        await LeaveAsync(Waiting, TimeSpan.FromSeconds(200), ct);
        await using var browser = await OpenAsync(view, culture, width, height, theme, ct, select: false);
        var name = $"toast-{view}-{culture[..2]}-{width}-{theme}";
        await browser.MoveMouseAsync(5, height - 5, ct);
        await FreezeAsync(browser, 0.5, ct);
        await SaveScreenshotAsync(browser, $"{name}-4dk", ct);
        await LeaveAsync(Waiting, TimeSpan.FromSeconds(110), ct);
        await ReadAsync(browser, ct);
        await FreezeAsync(browser, 0.5, ct);
        await SaveScreenshotAsync(browser, $"{name}-2dk", ct);
        await LeaveAsync(FreshYemeksepeti, TimeSpan.FromSeconds(200), ct);
        await ReadAsync(browser, ct);
        await SaveScreenshotAsync(browser, $"{name}-iki", ct);
        await ClickToastAsync(browser, "go", ct);
        await browser.MoveMouseAsync(5, height - 5, ct);
        await Task.Delay(700, ct);
        await SaveScreenshotAsync(browser, $"{name}-basinca", ct, blur: false);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>Holds the toast's blinking at a part of its cycle, so a picture shows the same moment every time.</summary>
    private static Task<bool> FreezeAsync(HeadlessChromium browser, double part, CancellationToken ct) => browser.EvaluateAsync<bool>($$"""
        (() => { for (const a of document.getElementById('ordersLiveAcceptToast').getAnimations()) { const t = a.effect.getTiming(); a.pause(); a.currentTime = a.animationName === 'waslaAcceptToastBlink' ? t.delay + t.duration * {{part.ToString(System.Globalization.CultureInfo.InvariantCulture)}} : t.duration; } return true; })()
        """, ct);

    private static string Card(Guid id) => $"document.querySelector('#ordersLiveScreenHost :is(.wasla-live-screen-card, .wasla-live-line, .wasla-live-focus-entry)[data-order-id=\"{id}\"]')";

    private static string Sentence(string culture, string minutes) => culture switch
    {
        "ru-RU" => $"Утвердите за {minutes} мин, иначе отмена",
        "ar-SA" => $"يُلغى خلال {minutes} د إن لم يُقبل",
        _ => $"{minutes} dk içinde onaylanmazsa iptal olur"
    };

    /// <param name="Bar">Where the parts of the top bar and the orders below it stand.</param>
    /// <param name="Toast">What the toast shows; empty without one.</param>
    /// <param name="ToastFault">What is wrong with the toast: outside the screen, over the bar, cut, or over an action it must not cover.</param>
    /// <param name="OwnEdge">The card's border has another colour than the border of a New card without a warning, on its three free sides.</param>
    /// <param name="Contrast">The lowest of the order's mark and, over its whole blinking, the toast's words and button.</param>
    private sealed record DeadlineState(string Phase, string Text, string Look, string Boxes, double Contrast, double Sideways, bool Cut, string Animation, string Bar, string Toast, string ToastFault, bool OwnEdge);

    /// <summary>What the order shows, and where every order, button and line of the screen stands.</summary>
    private static async Task<DeadlineState> StateAsync(HeadlessChromium browser, string view, CancellationToken ct)
    {
        var state = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const card = {{Card(Waiting)}};
              const focus = '{{view}}' === 'focus';
              const seen = e => !!e && e.getClientRects().length > 0 && getComputedStyle(e).visibility === 'visible';
              const line = card.querySelector('[data-accept-deadline]');
              // The Focus line and the List line show the short words in the place of their time; the Board shows the sentence.
              const list = '{{view}}' === 'list';
              const mark = focus || list ? card.querySelector('[data-elapsed]') : [...line.querySelectorAll('.wasla-accept-deadline__texts > *')].find(seen);
              const text = list ? (card.dataset.acceptPhase ? mark.textContent : '') : focus ? (line ? line.textContent : '') : (mark ? mark.textContent : '');
              const canvas = document.createElement('canvas').getContext('2d', { willReadFrequently: true });
              const over = (top, under) => { canvas.fillStyle = under; canvas.fillRect(0, 0, 1, 1); canvas.fillStyle = top; canvas.fillRect(0, 0, 1, 1); return `rgb(${[...canvas.getImageData(0, 0, 1, 1).data].slice(0, 3)})`; };
              const behind = e => { const chain = []; for (let n = e; n; n = n.parentElement) { chain.unshift(getComputedStyle(n).backgroundColor); if (n === card) { const tint = getComputedStyle(n, '::before'); if (tint.content !== 'none') chain.splice(1, 0, tint.backgroundColor); } } return chain.reduce((under, top) => over(top, under), 'rgb(255,255,255)'); };
              const light = c => { const [r, g, b] = c.match(/[\d.]+/g).map(Number).map(v => { v /= 255; return v <= .03928 ? v / 12.92 : ((v + .055) / 1.055) ** 2.4; }); return .2126 * r + .7152 * g + .0722 * b; };
              const ratio = e => { const bg = behind(e), fg = over(getComputedStyle(e).color, bg); const [a, b] = [light(fg), light(bg)].sort((x, y) => y - x); return (a + .05) / (b + .05); };
              // From the top of the orders: the header above them names the platforms' state, which changes with the clock.
              const top = document.getElementById('ordersLiveScreenHost').getBoundingClientRect().top;
              const box = e => { const r = e.getBoundingClientRect(); return [r.left, r.top - top, r.right, r.bottom - top].map(Math.round).join(',') + ':' + (e.dataset.orderAction || e.dataset.orderId || e.className.split(' ').pop()); };
              const bar = document.querySelector('.wasla-live-display-header');
              const at = e => { const r = e.getBoundingClientRect(); return [r.left, r.top, r.right, r.bottom].map(Math.round).join(','); };
              const toast = document.getElementById('ordersLiveAcceptToast'), shown = !toast.hidden;
              toast.getAnimations().filter(a => a.animationName === 'waslaAcceptToastIn').forEach(a => a.finish());
              const r = toast.getBoundingClientRect(), b = bar.getBoundingClientRect();
              const meets = e => { const o = e.getBoundingClientRect(); return o.width > 0 && o.right > r.left && o.left < r.right && o.bottom > r.top && o.top < r.bottom; };
              // With the page at its top: no action of Focus; a phone has them far below.
              const actions = [...document.querySelectorAll('#ordersLiveScreenHost [data-order-action], #ordersLiveScreenHost .wasla-focus-order__actions .btn')];
              const fault = !shown ? '' : [
                r.left < 0 || r.right > innerWidth ? 'is outside the screen' : '',
                r.top < b.bottom ? 'lies over the bar' : '',
                scrollY === 0 && innerWidth >= 768 && actions.some(meets) ? 'covers ' + actions.filter(meets).map(e => e.textContent.trim()).join(', ') : '',
                [...toast.querySelectorAll('bdi, p, button')].some(e => e.scrollWidth > e.clientWidth + 1) ? 'cuts its words' : ''
              ].filter(Boolean).join(' and ');
              // The blinking changes the tone behind the words: the worst moment of the whole cycle counts.
              const blink = shown ? toast.getAnimations().find(a => a.animationName === 'waslaAcceptToastBlink') : null;
              const words = shown ? [toast.querySelector('.wasla-accept-toast__title'), toast.querySelector('.wasla-accept-toast__left'), toast.querySelector('.wasla-accept-toast__go')] : [];
              const onToast = e => { const own = getComputedStyle(e).backgroundColor, bg = over(own, over(getComputedStyle(toast).backgroundColor, 'rgb(255,255,255)')); const [x, y] = [light(over(getComputedStyle(e).color, bg)), light(bg)].sort((p, q) => q - p); return (x + .05) / (y + .05); };
              let worst = 21;
              if (blink) {
                blink.pause();
                const { delay, duration } = blink.effect.getTiming();
                for (let i = 0; i <= 10; i++) { blink.currentTime = delay + duration * i / 10; worst = Math.min(worst, ...words.map(onToast)); }
                blink.play();
              } else if (shown) worst = Math.min(...words.map(onToast));
              const parts = [...document.querySelectorAll('#ordersLiveScreenHost :is(.wasla-live-screen-card, .wasla-live-line, .wasla-live-line__products, .wasla-live-focus-entry, [data-order-action], [data-order-detail], .wasla-live-screen-card__product, .wasla-focus-order__steps, .wasla-focus-item)')].filter(e => e.getClientRects().length > 0);
              const edges = e => { const c = getComputedStyle(e); return [c.borderBlockStartColor, c.borderBlockEndColor, c.borderInlineEndColor]; };
              const plain = edges({{Card(TrendyolGo)}});
              return {
                ownEdge: edges(card).every((colour, i) => colour !== plain[i]),
                // The List marks an order only from its warning on.
                phase: card.dataset.acceptPhase || (list ? 'waiting' : ''), text: text.trim(),
                // The List's line has no edge of its own, but from two minutes on a red bar.
                look: mark ? [list ? getComputedStyle(card, '::before').backgroundColor : getComputedStyle(card).borderBlockEndColor, getComputedStyle(line && !focus ? line : mark).backgroundColor, getComputedStyle(mark).color].join(' ') : '',
                boxes: parts.map(box).join(' '), contrast: Math.min(mark ? ratio(mark) : 21, worst),
                bar: [bar, ...bar.querySelectorAll('h1, #ordersLiveDisplaySyncStatus, .wasla-live-screen-view-switch__option, #ordersLiveDisplaySettingsToggle, .wasla-live-display-brand')].map(at).join(' ') + ' ' + Math.round(top + scrollY),
                toast: shown ? ['code', 'platform', 'more'].map(n => toast.querySelector(`[data-accept-toast-${n}]`).textContent).filter(Boolean).join(' ') + ' | ' + toast.querySelector('[data-accept-toast-left]').textContent : '',
                toastFault: fault,
                sideways: document.documentElement.scrollWidth - document.documentElement.clientWidth,
                cut: !!mark && mark.scrollWidth > mark.clientWidth + 1, animation: getComputedStyle(line || card).animationName
              };
            })()
            """, ct);
        return new DeadlineState(state.GetProperty("phase").GetString()!, state.GetProperty("text").GetString()!, state.GetProperty("look").GetString()!, state.GetProperty("boxes").GetString()!,
            state.GetProperty("contrast").GetDouble(), state.GetProperty("sideways").GetDouble(), state.GetProperty("cut").GetBoolean(), state.GetProperty("animation").GetString()!,
            state.GetProperty("bar").GetString()!, state.GetProperty("toast").GetString()!, state.GetProperty("toastFault").GetString()!, state.GetProperty("ownEdge").GetBoolean());
    }

    /// <summary>The warned order stands wholly on the screen, clear of the bar and of the toast.</summary>
    private static readonly string OnScreen =
        $"(() => {{ const r = {Card(Waiting)}.getBoundingClientRect(), t = document.getElementById('ordersLiveAcceptToast').getBoundingClientRect(); const top = Math.max(document.querySelector('.wasla-live-display-header').getBoundingClientRect().bottom, t.right > r.left && t.left < r.right ? t.bottom : 0); return r.height > 0 && r.top >= top - 1 && r.bottom <= innerHeight + 1 && r.left >= -1 && r.right <= innerWidth + 1; }})()";

    /// <summary>A real click on the toast's button: "go" or "close".</summary>
    private static async Task ClickToastAsync(HeadlessChromium browser, string button, CancellationToken ct)
    {
        var at = await browser.EvaluateAsync<double[]>($"(() => {{ const r = document.querySelector('[data-accept-toast-{button}]').getBoundingClientRect(); return [r.left + r.width / 2, r.top + r.height / 2]; }})()", ct);
        await browser.ClickAtAsync(at[0], at[1], ct);
    }

    /// <summary>Newer Trendyol GO orders in New, which push the warned order down.</summary>
    private async Task AddNewerOrdersAsync(int count, CancellationToken ct)
    {
        await using var db = await DbAsync(ct);
        var now = _clock.GetUtcNow().UtcDateTime;
        for (var i = 0; i < count; i++)
            db.Orders.Add(LiveScreenFocusSeed.Order(Id(200 + i), 160 + i, FoodPlatform.TrendyolYemek, $"{11900000600 + i}", $"2B{i}", OrderStatus.New, now.AddSeconds(-10 * i), 180m + i,
                LiveScreenFocusSeed.Item("Lahmacun", 1 + i % 3, 180m), LiveScreenFocusSeed.Item("Ayran", 1, 40m)));
        await db.SaveChangesAsync(ct);
    }

    private async Task AnswerAsync(Guid id, CancellationToken ct)
    {
        await using var db = await DbAsync(ct);
        await db.Orders.Where(o => o.Id == id).ExecuteUpdateAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.Preparing).SetProperty(o => o.ChangeVersion, o => o.ChangeVersion + 1), ct);
    }

    private static Task<int> RingsAsync(HeadlessChromium browser, CancellationToken ct) => browser.EvaluateAsync<int>("window.__rings.length", ct);

    /// <summary>
    /// The page reads the server's snapshot now, as its own poll does. Twice: the first call only joins a read that is
    /// already under way and may have begun before the test's last change.
    /// </summary>
    private static async Task ReadAsync(HeadlessChromium browser, CancellationToken ct) =>
        Assert.True(await browser.EvaluateAsync<bool>("WaslaOrders.liveStore.requestRefresh().then(() => WaslaOrders.liveStore.requestRefresh()).then(r => r.applied)", ct), "The snapshot was not read.");

    private async Task MoveClockAsync(HeadlessChromium browser, TimeSpan by, CancellationToken ct)
    {
        _clock.Advance(by);
        await using (var db = await DbAsync(ct))
        {
            // The platforms stay healthy while the clock moves, for the same reason.
            var now = _clock.GetUtcNow().UtcDateTime;
            await db.PlatformConnections.ExecuteUpdateAsync(s => s.SetProperty(c => c.LastSuccessfulSync, now).SetProperty(c => c.LastSyncAttempt, now).SetProperty(c => c.ConsecutiveFailures, 0).SetProperty(c => c.CircuitOpenUntil, (DateTime?)null), ct);
        }
        await ReadAsync(browser, ct);
    }

    /// <summary>The page polls no more by itself, so what follows comes from its own clock.</summary>
    private static async Task StopReadingAsync(HeadlessChromium browser, CancellationToken ct)
    {
        await browser.EvaluateAsync<bool>("(() => { WaslaOrders.liveStore.setPollingIntervalMs(600000); return true; })()", ct);
        await ReadAsync(browser, ct);
    }

    /// <summary>The order was placed so long ago that this much of its time is left on the server's clock.</summary>
    private async Task LeaveAsync(Guid id, TimeSpan left, CancellationToken ct)
    {
        await using var db = await DbAsync(ct);
        var placed = _clock.GetUtcNow().UtcDateTime - Limit + left;
        await db.Orders.Where(o => o.Id == id).ExecuteUpdateAsync(s => s.SetProperty(o => o.CreatedAtPlatform, placed).SetProperty(o => o.ReceivedAt, placed).SetProperty(o => o.ChangeVersion, o => o.ChangeVersion + 1), ct);
    }

    private async Task<HeadlessChromium> OpenAsync(string view, string culture, int width, int height, string theme, CancellationToken ct, bool sound = true, bool select = true)
    {
        var browser = await _host.BrowserAsync(culture, width, height, mobile: width < 768, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the accept-deadline checks.");
        return await browser.SetUpAsync(async started =>
        {
            // Every sound the page starts is recorded and ends at once; nothing is played.
            await started.AddScriptBeforePageScriptsAsync("""
                window.__rings = [];
                window.Audio = function (url) {
                  const handlers = {};
                  return {
                    src: url, volume: 1, currentTime: 0, pause() { }, addEventListener(name, fn) { (handlers[name] ??= []).push(fn); },
                    play() { if (this.volume > .01) window.__rings.push(url); setTimeout(() => (handlers.ended || []).forEach(fn => fn()), 5); return Promise.resolve(); }
                  };
                };
                """, ct);
            await started.SetSystemColorSchemeAsync(theme, ct);
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); localStorage.setItem('Wasla.liveScreen.viewMode', '{view}'); return true; }})()", ct);
            await LoadAsync(started, ct, sound);
            if (view == "focus" && width >= 768 && select)
            {
                await started.EvaluateAsync<bool>($"(() => {{ {Card(Waiting)}.click(); return true; }})()", ct);
                Assert.True(await started.WaitForAsync($"!!document.querySelector('#ordersLiveFocusDetail .wasla-live-detail[data-order-id=\"{Waiting}\"] [data-accept-deadline]')", Wait, ct), "The order did not open in Focus.");
            }
        });
    }

    private async Task LoadAsync(HeadlessChromium browser, CancellationToken ct, bool sound = true)
    {
        await browser.NavigateAsync(new Uri(_host.BaseAddress, "/orders/live-display"), ct);
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
        Assert.True(await browser.WaitForAsync(
            $"!!{Card(Waiting)} && WaslaOrders.state.notificationSettings?.newOrderSoundEnabled === {(sound ? "true" : "false")} && (!document.querySelector('.wasla-live-focus') || innerWidth < 768 || !!document.querySelector('#ordersLiveFocusDetail .wasla-live-detail'))", Wait, ct),
            $"The Live Screen did not show the seeded orders. {_host.ServerErrors}");
        await browser.EvaluateAsync<bool>("document.fonts.ready.then(() => true)", ct);
    }

    private Task<TenantDbContext> DbAsync(CancellationToken ct) =>
        _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);

    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct, bool blur = true)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        if (blur)
            await browser.EvaluateAsync<bool>("(() => { document.activeElement?.blur(); return true; })()", ct);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }

    private static void Seed(TenantDbContext db, DateTime now)
    {
        db.PrintJobs.RemoveRange(db.PrintJobs);
        db.Orders.RemoveRange(db.Orders);
        db.UserNotificationSettings.RemoveRange(db.UserNotificationSettings);
        foreach (var connection in db.PlatformConnections)
        {
            connection.LastSuccessfulSync = now;
            connection.ConsecutiveFailures = 0;
            connection.CircuitOpenUntil = null;
        }
        db.SaveChanges();
        db.UserNotificationSettings.Add(new UserNotificationSettings
        {
            UserId = TenantVisualWebHost.OwnerId, NewOrderSoundEnabled = true, NewOrderSoundName = "bell2", NewOrderSoundRepeatCount = 1
        });

        var waiting = LiveScreenFocusSeed.Order(Waiting, 151, FoodPlatform.Yemeksepeti, "a1b2-2652-x7k9", "417", OrderStatus.New, now.AddMinutes(-5), 396m,
            LiveScreenFocusSeed.Item("Adana Kebap", 2, 280m, "Acısız"), LiveScreenFocusSeed.Item("Mercimek Çorbası", 1, 80m));
        waiting.CustomerNote = "Kapıda zil çalmayın, telefonla arayın.";
        var preparing = LiveScreenFocusSeed.Order(Older, 149, FoodPlatform.Yemeksepeti, "a1b2-2652-m3p5", "415", OrderStatus.Preparing, now.AddMinutes(-11), 560m,
            LiveScreenFocusSeed.Item("Izgara Köfte", 2, 560m, "Az pişmiş"), LiveScreenFocusSeed.Item("Ayran", 2, 60m));
        db.Orders.AddRange(
            LiveScreenFocusSeed.Order(FreshYemeksepeti, 153, FoodPlatform.Yemeksepeti, "a1b2-2652-q8r2", "419", OrderStatus.New, now, 215m,
                LiveScreenFocusSeed.Item("Tavuk Dürüm", 1, 175m, "Acılı"), LiveScreenFocusSeed.Item("Ayran", 1, 40m)),
            LiveScreenFocusSeed.Order(TrendyolGo, 152, FoodPlatform.TrendyolYemek, "11900000490", "1F4", OrderStatus.New, now.AddMinutes(-3), 389m,
                LiveScreenFocusSeed.Item("Lahmacun", 3, 360m), LiveScreenFocusSeed.Item("Şalgam", 1, 29m)),
            waiting, preparing,
            LiveScreenFocusSeed.Order(Id(148), 148, FoodPlatform.TrendyolYemek, "11900000482", "1E1", OrderStatus.ReadyForPickup, now.AddMinutes(-19), 336.40m,
                LiveScreenFocusSeed.Item("Künefe", 1, 82.50m), LiveScreenFocusSeed.Item("Tavuk Kanat", 1, 253.90m)));
    }

    /// <summary>A platform logo asked for with "?held" is answered when the test lets it go.</summary>
    private sealed class HeldLogos(Task released) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, callNext) =>
            {
                if (context.Request.QueryString.Value == "?held")
                    await released;
                await callNext(context);
            });
            next(app);
        };
    }

    /// <summary>The real time plus what the test has moved it by.</summary>
    private sealed class ShiftedClock : TimeProvider
    {
        private long _shift;

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _shift));

        public void Advance(TimeSpan by) => Interlocked.Add(ref _shift, by.Ticks);
    }
}
