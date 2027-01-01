using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// An order that arrives moves the others on the Live Screen, and a finger already on its way lands on another order's
/// button (orders-live-press-guard.js). Real mouse and touch input in a headless browser, "ask first" off so that a press
/// sends at once, the mock platforms and fictional orders. Same browser and CDN prerequisites as the other
/// headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class LiveScreenPressGuardBrowserTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private static readonly Guid Older = Id(301);
    private static readonly Guid Newer = Id(302);
    private static readonly Guid Preparing = Id(300);
    private static readonly Guid Arriving = Id(303);

    private const string Recorder = """
        window.__posts = [];
        // The browser would refuse the new order's sound, and the warning about that pushes the orders down.
        window.Audio = function () { return { addEventListener() { }, pause() { }, play() { return Promise.resolve(); } }; };
        const realFetch = window.fetch.bind(window);
        window.fetch = (url, options) => {
          const path = new URL(String((url && url.url) || url), location.href).pathname;
          if (options && options.method === 'POST' && !path.includes('/hubs/')) window.__posts.push(path);
          const answer = realFetch(url, options);
          if (path === '/orders/live-data') answer.then(() => { window.__reads = (window.__reads || 0) + 1; });
          return answer;
        };
        """;

    private TenantVisualWebHost _host = null!;

    private static Guid Id(int number) => Guid.Parse($"83310000-0000-4000-8000-{number:D12}");

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: Seed);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    /// <summary>The press began before the orders moved: they wait for its end, and it reaches its own order.</summary>
    [Theory]
    [InlineData("board")]
    [InlineData("list")]
    public async Task WhileAnOrderIsPressed_NoOrderMoves_AndThePressReachesIt(string view)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await OpenAsync(view, 1440, 900, ct);
        var (pressed, step) = await AimAsync(browser, view, ct);
        var (x, y) = await PlaceOfAsync(browser, pressed, step, ct);

        await browser.PressMouseAsync(x, y, ct);
        await ArriveAsync(ct);
        var reads = await browser.EvaluateAsync<int>("(() => { const reads = window.__reads; WaslaOrders.liveStore.requestRefresh(); return reads; })()", ct);
        Assert.True(await browser.WaitForAsync($"window.__reads > {reads}", Wait, ct), "The orders were not read again.");
        await Task.Delay(500, ct);
        Assert.False(await browser.EvaluateAsync<bool>(Shown(Arriving), ct), "The new order moved the others under the press.");
        Assert.Equal(pressed.ToString(), await OrderAtAsync(browser, x, y, ct));
        await browser.ReleaseMouseAsync(x, y, ct);

        Assert.True(await browser.WaitForAsync("window.__posts.length > 0", Wait, ct), "The press was lost.");
        Assert.True(await browser.WaitForAsync(Shown(Arriving), Wait, ct), "The new order did not come after the press.");
        Assert.Equal([$"/orders/{pressed}/{step}"], await PostsAsync(browser, ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The orders moved while the finger was on its way: nothing is sent, the button there says so, and then works.</summary>
    [Theory]
    [InlineData("board", 1440, 900, false)]
    [InlineData("board", 390, 844, true)]
    [InlineData("list", 1440, 900, true)]
    [InlineData("list", 390, 844, false)]
    public async Task APressAimedAtAnOrderThatMovedAway_SendsNothing(string view, int width, int height, bool touch)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await OpenAsync(view, width, height, ct);
        var (aimed, step) = await AimAsync(browser, view, ct);
        var (x, y) = await PlaceOfAsync(browser, aimed, step, ct);

        // Longer than on the page, so that a slow computer's press still comes in time.
        await ArriveOnScreenAsync(browser, settleMs: 6000, ct);
        var there = await OrderAtAsync(browser, x, y, ct);
        Assert.NotNull(there);
        Assert.NotEqual(aimed.ToString(), there);
        await PressAsync(browser, touch, x, y, ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#ordersLiveScreenHost [data-order-press-pause][aria-disabled=\"true\"]')", TimeSpan.FromSeconds(3), ct), "The button there does not look unavailable.");
        Assert.Empty(await PostsAsync(browser, ct));

        Assert.True(await browser.WaitForAsync("!document.querySelector('[data-order-press-pause]')", Wait, ct), "The button stayed unavailable.");
        await PressAsync(browser, touch, x, y, ct);
        Assert.True(await browser.WaitForAsync("window.__posts.length > 0", Wait, ct), "The next press did nothing.");
        Assert.Equal([$"/orders/{there}/approve"], await PostsAsync(browser, ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// The new order stands in another column, or in the List under the older New orders: this one did not move, so its
    /// button works at once.
    /// </summary>
    [Theory]
    [InlineData("board")]
    [InlineData("list")]
    public async Task AnOrderThatDidNotMove_TakesThePressAtOnce(string view)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await OpenAsync(view, 1440, 900, ct);
        var (id, step) = view == "list" ? (Newer, "approve") : (Preparing, "mark-ready");
        var (x, y) = await PlaceOfAsync(browser, id, step, ct);
        await ArriveOnScreenAsync(browser, settleMs: 60000, ct);
        await browser.ClickAtAsync(x, y, ct);
        Assert.True(await browser.WaitForAsync("window.__posts.length > 0", Wait, ct), "The press was held back.");
        Assert.Equal([$"/orders/{id}/{step}"], await PostsAsync(browser, ct));
    }

    private static Task PressAsync(HeadlessChromium browser, bool touch, double x, double y, CancellationToken ct) =>
        touch ? browser.TapAtAsync(x, y, ct) : browser.ClickAtAsync(x, y, ct);

    private static string Shown(Guid id) => $"!!document.querySelector('#ordersLiveScreenHost [data-order-id=\"{id}\"]')";

    private static Task<string[]> PostsAsync(HeadlessChromium browser, CancellationToken ct) => browser.EvaluateAsync<string[]>("window.__posts", ct);

    private static Task<string?> OrderAtAsync(HeadlessChromium browser, double x, double y, CancellationToken ct) =>
        browser.EvaluateAsync<string?>(FormattableString.Invariant($"document.elementFromPoint({x}, {y})?.closest('[data-order-action]')?.getAttribute('data-order-id') ?? null"), ct);

    /// <summary>
    /// The order whose place one that arrives takes: the newest New order on the Board, where it goes on top, and in the List
    /// the first one under New, where it goes to the end.
    /// </summary>
    private static async Task<(Guid Id, string Step)> AimAsync(HeadlessChromium browser, string view, CancellationToken ct) => view == "list" ? (Preparing, "mark-ready") : (Guid.Parse(await browser.EvaluateAsync<string>(
        "[...document.querySelectorAll('#ordersLiveScreenHost [data-order-action=\"approve\"]')].sort((a, b) => a.getBoundingClientRect().top - b.getBoundingClientRect().top)[0].getAttribute('data-order-id')", ct)), "approve");

    private static async Task<(double X, double Y)> PlaceOfAsync(HeadlessChromium browser, Guid id, string action, CancellationToken ct)
    {
        var place = await browser.EvaluateAsync<double[]>($$"""
            (() => {
              const r = document.querySelector('#ordersLiveScreenHost [data-order-action="{{action}}"][data-order-id="{{id}}"]').getBoundingClientRect();
              // A quarter down and not the middle. On a phone the List has a gap and a heading between New and the next
              // section, so the middle of a button that moved down can lie between two orders, where a press reaches
              // none and shows nothing. Its upper part lies on the order that now stands there.
              return [r.left + r.width / 2, r.top + r.height / 4, scrollY, innerHeight - r.bottom];
            })()
            """, ct);
        // Scrolled down, the browser would keep the orders in place by itself.
        Assert.True(place[2] == 0 && place[3] > 0, $"{action} of {id} is not on the first screen.");
        return (place[0], place[1]);
    }

    private async Task ArriveAsync(CancellationToken ct)
    {
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        db.Orders.Add(Order(Arriving, 303, OrderStatus.New, DateTime.UtcNow));
        await db.SaveChangesAsync(ct);
    }

    private async Task ArriveOnScreenAsync(HeadlessChromium browser, int settleMs, CancellationToken ct)
    {
        await ArriveAsync(ct);
        await browser.EvaluateAsync<bool>($"(async () => {{ WaslaOrders.opts.livePressSettleMs = {settleMs}; await WaslaOrders.liveStore.requestRefresh(); return true; }})()", ct);
        // A poll that was already on its way answers for the refresh and may have read before the order was there; the store
        // then reads once more by itself.
        Assert.True(await browser.WaitForAsync(Shown(Arriving), Wait, ct), "The new order is not on the screen.");
    }

    private async Task<HeadlessChromium> OpenAsync(string view, int width, int height, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync("tr-TR", width, height, mobile: width < 768, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the press checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.liveScreen.viewMode', '{view}'); return true; }})()", ct);
            await started.AddScriptBeforePageScriptsAsync(Recorder, ct);
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/orders/live-display"), ct);
            if (!await started.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
                Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
            Assert.True(await started.WaitForAsync(Shown(Older), Wait, ct), (_host.ServerErrors ?? "") + " The seeded orders are not on the screen.");
            Assert.True(await started.WaitForAsync("window.WaslaOrders.actionPreference.confirmsRoutineActions() === false", Wait, ct), "The page did not read the stored preference.");
            await Task.Delay(400, ct);
        });
    }

    private static Order Order(Guid id, int number, OrderStatus status, DateTime orderedAt)
    {
        var order = LiveScreenFocusSeed.Order(id, number, FoodPlatform.TrendyolYemek, $"119{number:D8}", $"2A{number}", status, orderedAt, 120m, LiveScreenFocusSeed.Item("Lahmacun", 1, 120m));
        order.CustomerName = "Kurgu Müşteri";
        order.ChangeVersion = 1;
        return order;
    }

    private static void Seed(TenantDbContext db, DateTime now)
    {
        db.PrintJobs.RemoveRange(db.PrintJobs);
        db.Orders.RemoveRange(db.Orders);
        db.SaveChanges();
        db.UserOrderActionPreferences.Add(new UserOrderActionPreference { UserId = TenantVisualWebHost.OwnerId, ConfirmRoutineActions = false });
        db.Orders.Add(Order(Preparing, 300, OrderStatus.Preparing, now.AddMinutes(-9)));
        db.Orders.Add(Order(Older, 301, OrderStatus.New, now.AddMinutes(-3)));
        db.Orders.Add(Order(Newer, 302, OrderStatus.New, now.AddMinutes(-2)));
    }
}
