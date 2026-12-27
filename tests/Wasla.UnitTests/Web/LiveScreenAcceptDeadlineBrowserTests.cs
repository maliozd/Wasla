using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Orders;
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
    private TenantVisualWebHost _host = null!;

    private static Guid Id(int number) => Guid.Parse($"89000000-0000-4000-8000-{number:D12}");

    public async ValueTask InitializeAsync()
    {
        _host = await TenantVisualWebHost.StartAsync(seed: Seed, configureServices: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock)));
        // Print Bridge counts as seen however far a test moves the clock, so the header above the orders stays as it is.
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<CentralDbContext>().PrintBridgeDevices.ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, DateTime.UtcNow.AddHours(1)));
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    /// <summary>
    /// The order gains its marks at 4 and at 2 minutes left and keeps a calm text once its time is up, and no card, button
    /// or line of the screen moves for it.
    /// </summary>
    [Theory]
    [InlineData("board", "tr-TR", 1440, 900, "light")]
    [InlineData("board", "ru-RU", 1024, 768, "dark")]
    [InlineData("board", "tr-TR", 390, 844, "dark")]
    [InlineData("list", "tr-TR", 1440, 900, "light")]
    [InlineData("list", "ru-RU", 1180, 820, "light")]
    [InlineData("list", "ar-SA", 390, 844, "light")]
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
            Assert.True(state.Contrast >= 4.5, where);
            Assert.True(state.Sideways <= 0 && !state.Cut, where);
            Assert.Equal("none", state.Animation);
            phases.Add(state.Look);
        }

        // Each phase has a look of its own, and it is not the colour alone: the words are there in every one of them.
        Assert.Equal(3, phases.Distinct().Count());
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The page's own timer: the warning and the bell come at their moment, not with the next read.</summary>
    [Fact]
    public async Task TheWarningAndTheBell_ComeByThemselves_AndTheBellRingsOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        await LeaveAsync(Waiting, OrderAcceptDeadline.WarnBefore + TimeSpan.FromSeconds(4), ct);
        await using var browser = await OpenAsync("board", "tr-TR", 1440, 900, "light", ct);
        Assert.Equal("waiting", (await StateAsync(browser, "board", ct)).Phase);
        await StopReadingAsync(browser, ct);
        Assert.True(await browser.WaitForAsync($"{Card(Waiting)}.dataset.acceptPhase === 'warning'", Wait, ct), "The warning did not come by itself.");
        Assert.Equal("4 dk içinde onaylanmazsa iptal olur", (await StateAsync(browser, "board", ct)).Text);
        Assert.Equal("Sipariş 151: 4 dk içinde onaylanmazsa iptal olur", await browser.EvaluateAsync<string>("document.getElementById('ordersLiveAcceptDeadline').textContent", ct));
        Assert.Equal(0, await RingsAsync(browser, ct));

        // 2 minutes and 4 seconds are left after this, on the server and on the page.
        await LeaveAsync(Waiting, OrderAcceptDeadline.RingBefore + TimeSpan.FromSeconds(4), ct);
        await ReadAsync(browser, ct);
        Assert.Equal(0, await RingsAsync(browser, ct));
        Assert.True(await browser.WaitForAsync("window.__rings.length > 0", Wait, ct), "The bell did not ring.");
        Assert.Equal("urgent", (await StateAsync(browser, "board", ct)).Phase);
        Assert.Contains("bell2", await browser.EvaluateAsync<string>("window.__rings[0]", ct));
        await ReadAsync(browser, ct);
        await MoveClockAsync(browser, TimeSpan.FromSeconds(30), ct);
        Assert.Equal(1, await RingsAsync(browser, ct));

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
        await LeaveAsync(Waiting, OrderAcceptDeadline.RingBefore + TimeSpan.FromSeconds(5), ct);
        await using var browser = await OpenAsync("board", "tr-TR", 1440, 900, "light", ct);
        Assert.Equal("warning", (await StateAsync(browser, "board", ct)).Phase);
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
        await LeaveAsync(Waiting, OrderAcceptDeadline.RingBefore + TimeSpan.FromSeconds(20), ct);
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

    private static string Card(Guid id) => $"document.querySelector('#ordersLiveScreenHost :is(.wasla-live-screen-card, .wasla-live-focus-entry)[data-order-id=\"{id}\"]')";

    private sealed record DeadlineState(string Phase, string Text, string Look, string Boxes, double Contrast, double Sideways, bool Cut, string Animation);

    /// <summary>What the order shows, and where every order, button and line of the screen stands.</summary>
    private static async Task<DeadlineState> StateAsync(HeadlessChromium browser, string view, CancellationToken ct)
    {
        var state = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const card = {{Card(Waiting)}};
              const focus = '{{view}}' === 'focus';
              const seen = e => !!e && e.getClientRects().length > 0 && getComputedStyle(e).visibility === 'visible';
              const line = card.querySelector('[data-accept-deadline]');
              // The Focus line shows the short words in the place of its time; Board and List show the sentence.
              const mark = focus ? card.querySelector('[data-elapsed]') : [...line.querySelectorAll('.wasla-accept-deadline__texts > *')].find(seen);
              const text = focus ? (line ? line.textContent : '') : (mark ? mark.textContent : '');
              const canvas = document.createElement('canvas').getContext('2d', { willReadFrequently: true });
              const over = (top, under) => { canvas.fillStyle = under; canvas.fillRect(0, 0, 1, 1); canvas.fillStyle = top; canvas.fillRect(0, 0, 1, 1); return `rgb(${[...canvas.getImageData(0, 0, 1, 1).data].slice(0, 3)})`; };
              const behind = e => { const chain = []; for (let n = e; n; n = n.parentElement) { chain.unshift(getComputedStyle(n).backgroundColor); if (n === card) { const tint = getComputedStyle(n, '::before'); if (tint.content !== 'none') chain.splice(1, 0, tint.backgroundColor); } } return chain.reduce((under, top) => over(top, under), 'rgb(255,255,255)'); };
              const light = c => { const [r, g, b] = c.match(/[\d.]+/g).map(Number).map(v => { v /= 255; return v <= .03928 ? v / 12.92 : ((v + .055) / 1.055) ** 2.4; }); return .2126 * r + .7152 * g + .0722 * b; };
              const ratio = e => { const bg = behind(e), fg = over(getComputedStyle(e).color, bg); const [a, b] = [light(fg), light(bg)].sort((x, y) => y - x); return (a + .05) / (b + .05); };
              // From the top of the orders: the header above them names the platforms' state, which changes with the clock.
              const top = document.getElementById('ordersLiveScreenHost').getBoundingClientRect().top;
              const box = e => { const r = e.getBoundingClientRect(); return [r.left, r.top - top, r.right, r.bottom - top].map(Math.round).join(',') + ':' + (e.dataset.orderAction || e.dataset.orderId || e.className.split(' ').pop()); };
              const parts = [...document.querySelectorAll('#ordersLiveScreenHost :is(.wasla-live-screen-card, .wasla-live-focus-entry, .btn[data-order-action], [data-order-detail], .wasla-live-screen-card__product, .wasla-focus-order__steps, .wasla-focus-item)')].filter(e => e.getClientRects().length > 0);
              return {
                phase: card.dataset.acceptPhase || '', text: text.trim(),
                look: mark ? [getComputedStyle(card).borderBlockEndColor, getComputedStyle(focus ? mark : line).backgroundColor, getComputedStyle(mark).color].join(' ') : '',
                boxes: parts.map(box).join(' '), contrast: mark ? ratio(mark) : 0,
                sideways: document.documentElement.scrollWidth - document.documentElement.clientWidth,
                cut: !!mark && mark.scrollWidth > mark.clientWidth + 1, animation: getComputedStyle(line || card).animationName
              };
            })()
            """, ct);
        return new DeadlineState(state.GetProperty("phase").GetString()!, state.GetProperty("text").GetString()!, state.GetProperty("look").GetString()!, state.GetProperty("boxes").GetString()!,
            state.GetProperty("contrast").GetDouble(), state.GetProperty("sideways").GetDouble(), state.GetProperty("cut").GetBoolean(), state.GetProperty("animation").GetString()!);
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

    private async Task<HeadlessChromium> OpenAsync(string view, string culture, int width, int height, string theme, CancellationToken ct, bool sound = true)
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
            if (view == "focus" && width >= 768)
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

    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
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

    /// <summary>The real time plus what the test has moved it by.</summary>
    private sealed class ShiftedClock : TimeProvider
    {
        private long _shift;

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _shift));

        public void Advance(TimeSpan by) => Interlocked.Add(ref _shift, by.Ticks);
    }
}
