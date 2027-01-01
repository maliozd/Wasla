using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The platform courier's expected arrival (WAS-357) in a real headless browser against <see cref="TenantVisualWebHost"/>:
/// its three texts on the Board card, the List row, the Focus panel, the Live Screen's dialog, the side window and the
/// order's page, nothing for every order without it, and a new estimate that changes the line and nothing around it. With
/// <c>WASLA_TEST_SCREENSHOTS</c> set to a folder, the views are saved there. The countdown itself is
/// <c>Orders/live-screen-courier-arrival.test.js</c>. Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrderCourierArrivalBrowserTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly Guid ExpectedId = Id(1);
    private static readonly Guid UnassignedId = Id(2);
    private static readonly Guid SoonId = Id(3);
    private static readonly Guid ReadyId = Id(4);

    /// <summary>Each has an estimate or a missing courier that must not show: passed, pickup, own courier, New, on its way, none at all.</summary>
    private static readonly Guid[] WithoutIds = [Id(5), Id(6), Id(7), Id(8), Id(9), Id(10)];

    private TenantVisualWebHost _host = null!;

    private static Guid Id(int n) => Guid.Parse($"89000000-0000-4000-8000-{n:000000000000}");

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: Seed);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("board", "tr-TR", 1440, "light")]
    [InlineData("board", "ar-SA", 1100, "dark")]
    [InlineData("board", "ru-RU", 390, "light")]
    [InlineData("board", "tr-TR", 390, "dark")]
    [InlineData("list", "tr-TR", 1440, "light")]
    [InlineData("list", "en-US", 1100, "dark")]
    [InlineData("list", "ar-SA", 390, "light")]
    [InlineData("list", "ru-RU", 390, "dark")]
    public async Task TheCards_SayWhenTheCourierComes_AndTheOthersSayNothing(string view, string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, theme, view, ct);
        await LoadAsync(browser, "/orders/live-display", $"!!document.querySelector('{Card(ExpectedId)} [data-courier-text]')", ct);
        var context = $"{view} {culture} {width} {theme}";

        await AssertLineAsync(browser, Card(ExpectedId), Expected(culture, view == "list"), hasTimes: true, context, ct);
        await AssertLineAsync(browser, Card(SoonId), Text(culture, "Orders.CourierArrival.Soon"), hasTimes: true, context, ct);
        await AssertLineAsync(browser, Card(UnassignedId), Text(culture, "Orders.CourierArrival.NotAssigned"), hasTimes: false, context, ct);
        await AssertLineAsync(browser, Card(ReadyId), null, hasTimes: true, context, ct);
        // The longest times there are, whatever the hour of the run: from ten to one o'clock English needs two more digits.
        await browser.EvaluateAsync<bool>("(() => { document.querySelectorAll('#ordersLiveScreenHost [data-courier-times]').forEach(e => { if (/[AP]M/.test(e.textContent)) e.textContent = '12:50 AM-12:55 AM'; }); return true; })()", ct);
        foreach (var id in new[] { ExpectedId, SoonId, ReadyId })
            await AssertLineAsync(browser, Card(id), null, hasTimes: true, context + ", longest times", ct);
        // Not even an empty element: a card without it is as high as before.
        foreach (var id in WithoutIds)
            Assert.Equal(0, await browser.EvaluateAsync<int>($"document.querySelectorAll('[data-order-id=\"{id}\"] [data-courier-host]').length", ct));
        Assert.Equal(WithoutIds.Length, await browser.EvaluateAsync<int>(
            $"[{string.Join(',', WithoutIds.Select(id => $"'{id}'"))}].filter(id => document.querySelector(`#ordersLiveScreenHost [data-order-id=\"${{id}}\"]`)).length", ct));

        await SaveScreenshotAsync(browser, $"{view}-{culture}-{width}-{theme}", ct);
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("focus", "tr-TR", 1440, "light")]
    [InlineData("focus", "ar-SA", 1100, "dark")]
    [InlineData("focus", "ru-RU", 390, "light")]
    [InlineData("dialog", "tr-TR", 1440, "light")]
    [InlineData("dialog", "en-US", 390, "dark")]
    [InlineData("window", "tr-TR", 1440, "light")]
    [InlineData("window", "ar-SA", 390, "light")]
    [InlineData("page", "tr-TR", 1440, "dark")]
    [InlineData("page", "ru-RU", 390, "light")]
    public async Task TheOpenOrder_SaysTheSame(string place, string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, theme, place == "focus" ? "focus" : "board", ct);
        var context = $"{place} {culture} {width} {theme}";

        if (place == "focus")
        {
            // The Focus panel says it beside the waiting time, in the place of every other time that counts (WAS-409).
            foreach (var (id, expected, tone) in new (Guid, string?, string)[]
            {
                (ExpectedId, $"{Text(culture, "Orders.FocusTime.CourierEstimate")} {Times} {string.Format(CultureInfo.InvariantCulture, Text(culture, "Orders.FocusTime.Left"), string.Format(CultureInfo.InvariantCulture, Text(culture, "Orders.LiveScreen.ElapsedMinutes"), "[78]"))}", "near"),
                (UnassignedId, Text(culture, "Orders.CourierArrival.NotAssigned"), "near"),
                (SoonId, $"{Text(culture, "Orders.CourierArrival.Soon")} {Times}", "near"),
                (WithoutIds[0], null, "")
            })
            {
                await AssertFocusTimeAsync(browser, await OpenAsync(browser, place, id, ct), expected, tone, context, ct);
                await SaveScreenshotAsync(browser, $"{place}-{culture}-{width}-{theme}-{id.ToString("N")[^1..]}", ct);
            }

            Assert.Null(_host.ServerErrors);
            return;
        }

        foreach (var (id, words, times) in new (Guid, string?, bool)[]
        {
            (ExpectedId, Expected(culture, false), true),
            (UnassignedId, Text(culture, "Orders.CourierArrival.NotAssigned"), false),
            (SoonId, Text(culture, "Orders.CourierArrival.Soon"), true),
            (WithoutIds[0], null, false)
        })
        {
            var root = await OpenAsync(browser, place, id, ct);
            if (id == WithoutIds[0])
                Assert.Equal(0, await browser.EvaluateAsync<int>($"[...document.querySelectorAll('{root} [data-courier-host]')].filter(e => e.getClientRects().length).length", ct));
            else
                await AssertLineAsync(browser, root, words, times, context, ct);
            await SaveScreenshotAsync(browser, $"{place}-{culture}-{width}-{theme}-{id.ToString("N")[^1..]}", ct);
        }

        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// WAS-376: near (Trendyol Go), at the restaurant and waiting (Yemeksepeti), in the same places, without times. Each
    /// is set on the orders the other checks use, so what it replaces was there before. The Board and the List are the
    /// narrow places, so every language is measured there on a phone, and in the List on a tablet, where its column is narrowest.
    /// </summary>
    [Theory]
    [InlineData("board", "tr-TR", 1440, "light")]
    [InlineData("board", "ru-RU", 1100, "light")]
    [InlineData("board", "tr-TR", 390, "dark")]
    [InlineData("board", "en-US", 390, "light")]
    [InlineData("board", "ar-SA", 390, "light")]
    [InlineData("board", "ru-RU", 390, "light")]
    [InlineData("list", "tr-TR", 1440, "light")]
    [InlineData("list", "tr-TR", 1100, "light")]
    [InlineData("list", "en-US", 1100, "light")]
    [InlineData("list", "ar-SA", 1100, "light")]
    [InlineData("list", "ru-RU", 1100, "light")]
    [InlineData("list", "tr-TR", 390, "light")]
    [InlineData("list", "en-US", 390, "light")]
    [InlineData("list", "ar-SA", 390, "light")]
    [InlineData("list", "ru-RU", 390, "light")]
    [InlineData("focus", "tr-TR", 1440, "light")]
    [InlineData("focus", "ru-RU", 390, "dark")]
    [InlineData("dialog", "en-US", 1440, "light")]
    [InlineData("page", "ar-SA", 1440, "dark")]
    public async Task ACourierThatIsNearOrThere_IsSaidInTheSamePlace(string place, string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        var states = new (Guid Id, OrderCourierArrivalState State, FoodPlatform Platform, string Key)[]
        {
            (ExpectedId, OrderCourierArrivalState.Nearby, FoodPlatform.TrendyolYemek, "Orders.CourierArrival.Nearby"),
            (UnassignedId, OrderCourierArrivalState.Waiting, FoodPlatform.Yemeksepeti, place == "list" ? "Orders.CourierArrival.WaitingShort" : "Orders.CourierArrival.Waiting"),
            (ReadyId, OrderCourierArrivalState.AtRestaurant, FoodPlatform.Yemeksepeti, "Orders.CourierArrival.AtRestaurant")
        };
        await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct))
        {
            foreach (var (id, state, platform, _) in states)
                await db.Orders.Where(o => o.Id == id).ExecuteUpdateAsync(s => s.SetProperty(o => o.CourierArrivalState, state).SetProperty(o => o.Platform, platform), ct);
        }

        await using var browser = await BrowserAsync(culture, width, theme, place is "list" or "focus" ? place : "board", ct);
        var context = $"{place} {culture} {width} {theme}";
        if (place is "board" or "list")
        {
            await LoadAsync(browser, "/orders/live-display", $"!!document.querySelector('{Card(ExpectedId)} [data-courier-text]')", ct);
            foreach (var (id, _, _, key) in states)
                await AssertLineAsync(browser, Card(id), Text(culture, key), hasTimes: false, context, ct);
            // A phone shows two cards at a time: its picture is of the one that waits.
            if (width < 992)
                await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('{Card(UnassignedId)}').scrollIntoView({{ block: 'center', behavior: 'instant' }}); return true; }})()", ct);
            await SaveScreenshotAsync(browser, $"there-{place}-{culture}-{width}-{theme}", ct);
        }
        else
        {
            foreach (var (id, state, _, key) in states)
            {
                var root = await OpenAsync(browser, place, id, ct);
                if (place == "focus")
                    await AssertFocusTimeAsync(browser, root, Text(culture, key), state == OrderCourierArrivalState.Waiting ? "near" : "", context, ct);
                else
                    await AssertLineAsync(browser, root, Text(culture, key), hasTimes: false, context, ct);
                await SaveScreenshotAsync(browser, $"there-{place}-{culture}-{width}-{theme}-{state}", ct);
            }
        }

        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// A courier assigned after all, an estimate that moved and one that is gone: each changes the line in the card, and in
    /// the open panel or dialog, at the next refresh. The card and what is open stay the same elements, and nothing is
    /// announced as new.
    /// </summary>
    [Theory]
    [InlineData("board")]
    [InlineData("list")]
    [InlineData("focus")]
    public async Task ANewEstimate_ChangesTheLine_AndNothingAroundIt(string view)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, "light", view, ct);
        var root = await OpenAsync(browser, view == "focus" ? "focus" : "dialog", UnassignedId, ct);
        var card = view == "focus" ? null : Card(UnassignedId);
        await AssertTextsAsync("Kurye henüz atanmadı", inFocus: "Kurye henüz atanmadı");
        await browser.EvaluateAsync<bool>($$"""
            (() => {
              window.__kept = [document.querySelector('{{card ?? root}}'), document.querySelector('{{root}}')];
              window.__sounds = 0;
              const play = HTMLMediaElement.prototype.play;
              HTMLMediaElement.prototype.play = function () { window.__sounds += 1; return play.apply(this, arguments); };
              return true;
            })()
            """, ct);

        var now = DateTime.UtcNow;
        await ChangeAsync(OrderCourierArrivalState.Estimated, now.AddMinutes(20.5), now.AddMinutes(25));
        await AssertTextsAsync("Kurye yaklaşık 21 dk sonra", "Kurye ~21 dk", inFocus: "21 dk var");
        await ChangeAsync(OrderCourierArrivalState.Estimated, now.AddMinutes(12.5), now.AddMinutes(17));
        await AssertTextsAsync("Kurye yaklaşık 13 dk sonra", "Kurye ~13 dk", inFocus: "13 dk var");
        await ChangeAsync(null, null, null);
        await AssertTextsAsync(null);

        Assert.True(await browser.EvaluateAsync<bool>($"window.__kept[0] === document.querySelector('{card ?? root}') && window.__kept[1] === document.querySelector('{root}') && window.__sounds === 0", ct),
            $"{view}: a new estimate drew the order again or made a sound.");
        Assert.Null(_host.ServerErrors);

        async Task ChangeAsync(OrderCourierArrivalState? state, DateTime? earliest, DateTime? latest)
        {
            await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct))
                await db.Orders.Where(o => o.Id == UnassignedId).ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.CourierArrivalState, state)
                    .SetProperty(o => o.CourierArrivalEarliestAt, earliest)
                    .SetProperty(o => o.CourierArrivalLatestAt, latest)
                    .SetProperty(o => o.UpdatedAt, DateTime.UtcNow), ct);
            await browser.EvaluateAsync<bool>("WaslaOrders.liveStore.requestRefresh().then(() => true)", ct);
        }

        async Task AssertTextsAsync(string? words, string? chip = null, string? inFocus = null)
        {
            await AssertShownAsync(root, view == "focus" ? inFocus : words);
            if (card is not null)
                await AssertShownAsync(card, view == "list" ? chip ?? words : words);
        }

        async Task AssertShownAsync(string scope, string? words)
        {
            // In Focus the last thing it says: how long is left, or the words alone.
            var texts = view == "focus" ? "[data-focus-when] :is([data-when-time], [data-when-left])" : "[data-courier-text]";
            var shown = $"(() => {{ const e = [...document.querySelectorAll('{scope} {texts}')].filter(x => x.getClientRects().length).at(-1); return e ? e.textContent : null; }})()";
            var expected = words is null ? "null" : $"'{words}'";
            Assert.True(await browser.WaitForAsync($"{shown} === {expected}", Wait, ct),
                $"{view}, {scope}: expected {expected}, shown {await browser.EvaluateAsync<string?>(shown, ct)}. {_host.ServerErrors}");
        }
    }

    /// <summary>Two times with a dash, in any of the languages' digits.</summary>
    private const string Times = @"\S[^-]*[:٫.][^-]*-[^-]*[:٫.][^-]*\S";

    /// <summary>
    /// The time that counts in the Focus panel: its words and tone, whole and inside the order's head, at least 12 px,
    /// readable, and without scrolling the page sideways. Null: nothing, and no room kept for it.
    /// </summary>
    private static async Task AssertFocusTimeAsync(HeadlessChromium browser, string root, string? expected, string tone, string context, CancellationToken ct)
    {
        var time = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const { parse, ratio, behind } = (() => { {{TenantDarkModeBrowserTests.Library}} return { parse, ratio, behind }; })();
              const host = document.querySelector('{{root}} [data-focus-when]'), parts = [...host.querySelectorAll('[data-when-label], [data-when-time], [data-when-left], [data-when-travel]')].filter(e => e.getClientRects().length);
              const head = host.closest('.wasla-focus-order__head').getBoundingClientRect();
              return {
                shown: host.getClientRects().length > 0, text: parts.map(e => e.textContent.trim()).join(' '), tone: host.getAttribute('data-tone') || '',
                whole: parts.every(e => { const r = e.getBoundingClientRect(); return r.left >= head.left - 1 && r.right <= head.right + 1 && e.scrollWidth <= e.clientWidth + 1 || getComputedStyle(e).display === 'inline'; }),
                size: Math.min(99, ...parts.map(e => parseFloat(getComputedStyle(e).fontSize))), contrast: Math.min(99, ...parts.map(e => ratio(parse(getComputedStyle(e).color), behind(e)))),
                sideways: document.documentElement.scrollWidth - document.documentElement.clientWidth
              };
            })()
            """, ct);

        Assert.True(time.GetProperty("sideways").GetDouble() <= 0, $"{context}: the page scrolls sideways.");
        Assert.True(time.GetProperty("shown").GetBoolean() == expected is not null, $"{context}: {time}");
        if (expected is null)
            return;
        Assert.Matches("^" + expected + "$", time.GetProperty("text").GetString()!);
        Assert.True(time.GetProperty("tone").GetString() == tone, $"{context}: {time}");
        Assert.True(time.GetProperty("whole").GetBoolean(), $"{context}: a part of it is cut: {time}");
        Assert.True(time.GetProperty("size").GetDouble() >= 12 && time.GetProperty("contrast").GetDouble() >= 4.5, $"{context}: hard to read: {time}");
    }

    private static string Card(Guid id) => $"#ordersLiveScreenHost .wasla-live-screen-card[data-order-id=\"{id}\"]";

    private static string Text(string culture, string key) => ReceiptPayloadCustomerTextTests.Resource(culture, key)!;

    /// <summary>The seeded estimate is seven and a half minutes away: eight, or seven when the test took its time.</summary>
    private static string Expected(string culture, bool shortForm)
    {
        var minutes = string.Format(CultureInfo.InvariantCulture, Text(culture, "Orders.LiveScreen.ElapsedMinutes"), "[78]");
        return string.Format(CultureInfo.InvariantCulture, Text(culture, shortForm ? "Orders.CourierArrival.ExpectedShort" : "Orders.CourierArrival.Expected"), minutes);
    }

    /// <summary>
    /// One visible line under the root with the words and, when there are any, two times; whole, words without
    /// times on one row beside the icon, at least 12 px, readable on its own ground, not moving, and without scrolling the page sideways. A null text
    /// checks everything but the words.
    /// </summary>
    private static async Task AssertLineAsync(HeadlessChromium browser, string root, string? words, bool hasTimes, string context, CancellationToken ct)
    {
        var line = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const { parse, ratio } = (() => { {{TenantDarkModeBrowserTests.Library}} return { parse, ratio }; })();
              const lines = [...document.querySelectorAll('{{root}} [data-courier-host]')].filter(e => e.getClientRects().length);
              if (lines.length !== 1) return { count: lines.length };
              const host = lines[0], box = host.getBoundingClientRect(), style = getComputedStyle(host);
              const text = host.querySelector('[data-courier-text]'), times = host.querySelector('[data-courier-times]'), icon = host.querySelector('[data-courier-icon]');
              const inside = e => { const r = e.getBoundingClientRect(); return r.width > 0 && r.left >= box.left - 1 && r.right <= box.right + 1 && r.top >= box.top - 1 && r.bottom <= box.bottom + 1; };
              const words = document.createRange();
              words.selectNodeContents(text);
              const rows = [...words.getClientRects()], mark = icon.getBoundingClientRect();
              return {
                oneRow: rows.length > 0 && rows.every(r => r.top < mark.bottom && r.bottom > mark.top && Math.abs(r.top - rows[0].top) < 2),
                count: 1, text: text.textContent, times: times.getClientRects().length ? times.textContent : '',
                whole: inside(text) && inside(icon) && (!times.getClientRects().length || inside(times)) && box.left >= -1 && box.right <= document.documentElement.clientWidth + 1,
                size: parseFloat(style.fontSize), contrast: ratio(parse(style.color), parse(style.backgroundColor)), solid: parse(style.backgroundColor)[3] === 1,
                still: host.getAnimations({ subtree: true }).length === 0,
                sideways: document.documentElement.scrollWidth - document.documentElement.clientWidth
              };
            })()
            """, ct);

        Assert.True(line.GetProperty("count").GetInt32() == 1, $"{context}: {line.GetProperty("count")} lines under {root}.");
        if (words is not null)
            Assert.Matches("^" + words + "$", line.GetProperty("text").GetString()!);
        var times = line.GetProperty("times").GetString()!;
        if (hasTimes)
            Assert.Matches(@"^\S.*[:٫.]\S.*-\S.*[:٫.].*\S$", times);
        else
            Assert.Equal(string.Empty, times);
        Assert.True(line.GetProperty("whole").GetBoolean(), $"{context}: a part of the line is cut: {line}");
        Assert.True(hasTimes || line.GetProperty("oneRow").GetBoolean(), $"{context}: the words take more than one row: {line}");
        Assert.True(line.GetProperty("size").GetDouble() >= 12, $"{context}: under 12 px: {line}");
        Assert.True(line.GetProperty("solid").GetBoolean() && line.GetProperty("contrast").GetDouble() >= 4.5, $"{context}: hard to read: {line}");
        Assert.True(line.GetProperty("still").GetBoolean(), $"{context}: the line moves.");
        // The Board is wider than a tablet and scrolls inside its own host.
        Assert.True(line.GetProperty("sideways").GetDouble() <= 0, $"{context}: the page scrolls sideways.");
    }

    /// <summary>Opens the order in a place and gives the selector of its contents.</summary>
    private async Task<string> OpenAsync(HeadlessChromium browser, string place, Guid id, CancellationToken ct)
    {
        var (path, opener, root) = place switch
        {
            "page" => ($"/orders/details/{id}", null, ".wasla-od"),
            "window" => (TenantVisualWebHost.RecentOrdersPath, $"#order-{id} a.wasla-orders-row__link", "[data-order-window] [data-od-sheet]"),
            "dialog" => ("/orders/live-display", $"#ordersLiveScreenHost [data-order-detail=\"{id}\"]", ".modal.show [data-od-sheet]"),
            _ => ("/orders/live-display", $"[data-focus-select][data-order-id=\"{id}\"]", $"#ordersLiveFocusDetail .wasla-live-detail[data-order-id=\"{id}\"]")
        };
        await LoadAsync(browser, path, $"!!document.querySelector('{opener ?? root}')", ct);
        if (opener is not null)
            await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('{opener}').click(); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{root}') && document.querySelector('{root}').getClientRects().length > 0", Wait, ct), $"{place} did not open the order. {_host.ServerErrors}");
        // The window and the dialog slide in: their place is final once nothing moves.
        Assert.True(await browser.WaitForAsync("document.getAnimations().every(a => a.playState !== 'running' || a.effect.getComputedTiming().iterations === Infinity)", Wait, ct), $"{place} did not come to rest.");
        return root;
    }

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, string theme, string view, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync(culture, width, width < 992 ? 844 : 900, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the courier checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>(
                $"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); localStorage.setItem('Wasla.liveScreen.viewMode', '{view}'); return true; }})()", ct);
        });
    }

    private async Task LoadAsync(HeadlessChromium browser, string path, string ready, CancellationToken ct)
    {
        try { await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct); }
        catch (TimeoutException) { await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct); }
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be measured.");
        Assert.True(await browser.WaitForAsync(ready, Wait, ct), $"{path} did not show the seeded orders. {_host.ServerErrors}");
    }

    /// <summary>Saves the viewport as a PNG when WASLA_TEST_SCREENSHOTS names a folder; otherwise does nothing.</summary>
    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"courier-arrival-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }

    /// <summary>Ten invented orders: four whose courier is known or missing, and six that must say nothing about one.</summary>
    private static void Seed(TenantDbContext db, DateTime now)
    {
        db.PrintJobs.RemoveRange(db.PrintJobs.ToList());
        db.Orders.RemoveRange(db.Orders.ToList());
        db.SaveChanges();

        Order Make(int n, int minutesAgo, OrderStatus status, double? from, double? to, decimal total, params (string Name, int Quantity)[] items)
        {
            var order = LiveScreenBoardSeed.Order(Id(n), FoodPlatform.TrendyolYemek, "119000006" + n.ToString("00", CultureInfo.InvariantCulture), status, now.AddMinutes(-minutesAgo), null, total,
                [.. items.Select(i => LiveScreenBoardSeed.Item(i.Name, i.Quantity))]);
            order.FulfillmentMode = OrderFulfillmentMode.PlatformCourier;
            (order.WaslaOrderNumber, order.WaslaOrderNumberSequence, order.ShortOrderCode) = (160 + n, 0, "3C" + n);
            order.CourierArrivalState = from is null ? OrderCourierArrivalState.NotAssigned : OrderCourierArrivalState.Estimated;
            order.CourierArrivalEarliestAt = from is null ? null : now.AddMinutes(from.Value);
            order.CourierArrivalLatestAt = to is null ? null : now.AddMinutes(to.Value);
            return order;
        }

        var pickup = Make(6, 12, OrderStatus.Preparing, 8, 13, 210m, ("Lahmacun", 2));
        pickup.FulfillmentMode = OrderFulfillmentMode.CustomerPickup;
        var own = Make(7, 16, OrderStatus.Preparing, null, null, 240m, ("Kıymalı Pide", 1));
        own.FulfillmentMode = OrderFulfillmentMode.RestaurantCourier;
        var silent = Make(10, 25, OrderStatus.ReadyForPickup, null, null, 180m, ("Mercimek Çorbası", 2));
        silent.CourierArrivalState = null;

        db.Orders.AddRange(
            Make(1, 9, OrderStatus.Preparing, 7.5, 12.5, 560m, ("Izgara Köfte", 2), ("Ayran", 1)),
            Make(2, 14, OrderStatus.Preparing, null, null, 336.40m, ("Künefe", 1), ("Tavuk Kanat", 1)),
            Make(3, 18, OrderStatus.Preparing, -1, 30, 295m, ("Adana Kebap", 1), ("Şalgam", 1)),
            Make(4, 21, OrderStatus.ReadyForPickup, 2.5, 30, 418m, ("Lahmacun", 3), ("Şalgam", 1)),
            Make(5, 23, OrderStatus.Preparing, -12, -7, 150m, ("Künefe", 1)),
            pickup,
            own,
            Make(8, 1, OrderStatus.New, 20, 25, 320m, ("Tavuk Şiş", 1)),
            Make(9, 30, OrderStatus.OnTheWay, 3, 8, 275m, ("Karnıyarık", 1)),
            silent);
    }
}
