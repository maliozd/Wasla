using System.Text.Json;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-358 in a real headless browser against <see cref="TenantVisualWebHost"/> with the busy shift of
/// <see cref="LiveScreenBoardSeed"/>: a six-digit own order number is whole on every screen that shows it, with the
/// platform's codes below it, left to right in Arabic too, at desktop and phone widths; the confirmation names both; and
/// an order without an own number keeps the platform's number alone. Same browser and CDN prerequisites as the other
/// headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrderNumberScreensBrowserTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: OrderNumberScreensSeed.Add);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("board", "tr-TR", 1440)]
    [InlineData("board", "ar-SA", 1100)]
    [InlineData("board", "tr-TR", 390)]
    [InlineData("list", "ar-SA", 1440)]
    [InlineData("list", "tr-TR", 390)]
    public async Task TheLiveScreen_ShowsTheWholeNumber_WithThePlatformsCodesBelowIt(string view, string culture, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, ct, view);
        await LoadAsync(browser, "/orders/live-display",
            $"!!document.querySelector('#ordersLiveScreenHost [data-order-id=\"{OrderNumberScreensSeed.OlderId}\"]')", ct);

        await AssertCodesAsync(browser, $"{view} {culture} {width}", ct);
        var older = await browser.EvaluateAsync<string>($$"""
            (() => {
              const entry = document.querySelector('#ordersLiveScreenHost [data-order-id="{{OrderNumberScreensSeed.OlderId}}"]');
              return entry.textContent.includes('{{OrderNumberScreensSeed.OlderCode}}') + ' ' + !!entry.querySelector('[data-platform-codes]');
            })()
            """, ct);
        Assert.Equal("true false", older);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// A Focus line shows the whole number and, on a line of its own below it, the platform's codes (owner, 2026-12-28), which
    /// are in its tooltip and accessible name too; the opened order shows both.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1440)]
    [InlineData("ar-SA", 390)]
    public async Task TheFocusView_ShowsTheWholeNumber_AndThePlatformsCodesBelowIt(string culture, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, ct, "focus");
        var line = $"[data-focus-select][data-order-id=\"{LiveScreenBoardSeed.NoteAndOptionsId}\"]";
        await LoadAsync(browser, "/orders/live-display", $"!!document.querySelector('{line}')", ct);

        var lines = await browser.EvaluateAsync<JsonElement>("""
            [...document.querySelectorAll('[data-focus-select]')].filter(e => e.getClientRects().length).map(entry => {
              const code = entry.querySelector('.wasla-live-focus-entry__code'), codes = entry.querySelector('[data-platform-codes]');
              const shown = codes?.getBoundingClientRect();
              return {
                id: entry.getAttribute('data-order-id'), number: code.firstElementChild.textContent.trim(), codes: codes ? codes.querySelector('bdi').textContent.trim() : null,
                title: code.title, name: entry.getAttribute('aria-label') || entry.textContent, cut: code.scrollWidth > code.clientWidth + 1, width: `${code.scrollWidth} in ${code.clientWidth}`, columns: getComputedStyle(entry).gridTemplateColumns, size: codes ? parseFloat(getComputedStyle(codes).fontSize) : 0,
                below: !!codes && shown.top >= code.getBoundingClientRect().bottom - 1 && shown.height > 0, codesCut: !!codes && codes.scrollWidth > codes.clientWidth + 1
              };
            })
            """, ct);
        var measured = lines.EnumerateArray().ToList();
        Assert.True(measured.Count > 1, $"The list has no lines: {lines}");
        foreach (var entry in measured)
        {
            Assert.False(entry.GetProperty("cut").GetBoolean(), $"The number is cut: {entry}");
            if (entry.GetProperty("codes").ValueKind == JsonValueKind.Null)
            {
                Assert.Equal(OrderNumberScreensSeed.OlderId.ToString(), entry.GetProperty("id").GetString());
                Assert.Equal(OrderNumberScreensSeed.OlderCode, entry.GetProperty("number").GetString());
                continue;
            }
            var codes = entry.GetProperty("codes").GetString()!;
            Assert.Matches("^9999\\d\\d$", entry.GetProperty("number").GetString());
            Assert.Contains(codes, entry.GetProperty("title").GetString(), StringComparison.Ordinal);
            Assert.Contains(codes, entry.GetProperty("name").GetString(), StringComparison.Ordinal);
            Assert.True(entry.GetProperty("below").GetBoolean() && !entry.GetProperty("codesCut").GetBoolean(), $"The codes are not whole below the number: {entry}");
            Assert.True(entry.GetProperty("size").GetDouble() >= 12, $"The codes are under 12 px: {entry}");
        }

        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('{line}').click(); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('#ordersLiveFocusDetail .wasla-focus-order[data-order-id=\"{LiveScreenBoardSeed.NoteAndOptionsId}\"]')", Wait, ct),
            $"The order did not open. {_host.ServerErrors}");
        var panel = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const panel = document.querySelector('#ordersLiveFocusDetail .wasla-focus-order');
              const number = panel.querySelector('.wasla-focus-order__code'), codes = panel.querySelector('[data-platform-codes]'), code = codes.querySelector('bdi');
              const letter = (from, to) => { const r = document.createRange(); r.setStart(code.firstChild, from); r.setEnd(code.firstChild, to); return r.getBoundingClientRect(); };
              const rect = codes.getBoundingClientRect(), length = code.textContent.length;
              return {
                number: number.textContent.trim(), codes: code.textContent, cut: number.scrollWidth > number.clientWidth + 1 || codes.scrollWidth > codes.clientWidth + 1,
                below: rect.top >= number.getBoundingClientRect().bottom - 4, ltr: letter(0, 1).left < letter(length - 1, length).left,
                inPage: rect.left >= -1 && rect.right <= document.documentElement.clientWidth + 1, size: parseFloat(getComputedStyle(codes).fontSize),
                sideways: document.documentElement.scrollWidth - document.documentElement.clientWidth
              };
            })()
            """, ct);
        Assert.Equal(OrderNumberScreensSeed.NotedNumber, panel.GetProperty("number").GetString());
        Assert.Equal(OrderNumberScreensSeed.NotedCodes, panel.GetProperty("codes").GetString());
        Assert.False(panel.GetProperty("cut").GetBoolean(), $"Something is cut: {panel}");
        Assert.True(panel.GetProperty("below").GetBoolean() && panel.GetProperty("ltr").GetBoolean() && panel.GetProperty("inPage").GetBoolean(), $"The codes are not whole below the number: {panel}");
        Assert.True(panel.GetProperty("size").GetDouble() >= 12, $"The codes are under 12 px: {panel}");
        Assert.True(panel.GetProperty("sideways").GetDouble() <= 0, $"The page scrolls sideways: {panel}");
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("/orders", "tr-TR", 1440)]
    [InlineData("/orders", "ar-SA", 390)]
    [InlineData("/dashboard", "tr-TR", 1440)]
    [InlineData("/dashboard", "tr-TR", 390)]
    [InlineData("/print-bridge/devices", "tr-TR", 1440)]
    [InlineData("details", "tr-TR", 1440)]
    [InlineData("details", "ar-SA", 390)]
    public async Task ThePages_ShowTheWholeNumber_WithThePlatformsCodesBelowIt(string path, string culture, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, ct);
        var address = path switch
        {
            "details" => $"/orders/details/{LiveScreenBoardSeed.NoteAndOptionsId}",
            "/orders" => TenantVisualWebHost.RecentOrdersPath,
            _ => path
        };
        await LoadAsync(browser, address, "!!document.querySelector('[data-platform-codes]')", ct);

        await AssertCodesAsync(browser, $"{path} {culture} {width}", ct);
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    public async Task TheConfirmations_NameTheNumberAndThePlatformsCodes(string action)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, ct);
        var card = $".wasla-live-screen-card[data-order-id=\"{LiveScreenBoardSeed.NoteAndOptionsId}\"]";
        await LoadAsync(browser, "/orders/live-display", $"!!document.querySelector('{card} [data-order-action=\"{action}\"]')", ct);

        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('{card} [data-order-action=\"{action}\"]').click(); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('.modal.show .wasla-confirm-identity__codes')", Wait, ct), $"{action}: the dialog did not name the platform's codes.");
        var identity = await browser.EvaluateAsync<string>("""
            (() => {
              const shown = document.querySelector('.modal.show');
              return shown.querySelector('.wasla-confirm-identity__primary').textContent + ' | ' + shown.querySelector('.wasla-confirm-identity__codes').textContent;
            })()
            """, ct);
        Assert.Equal($"{OrderNumberScreensSeed.NotedNumber} | {OrderNumberScreensSeed.NotedCodes}", identity);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// Every shown code pair of the page: the number is whole (never cut), its codes start below it, left to right, inside
    /// the page, and the page does not scroll sideways.
    /// </summary>
    private static async Task AssertCodesAsync(HeadlessChromium browser, string context, CancellationToken ct)
    {
        var codes = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const shown = [...document.querySelectorAll('[data-platform-codes]')].filter(e => e.getClientRects().length);
              const range = document.createRange();
              const textRect = node => { range.selectNodeContents(node); return range.getBoundingClientRect(); };
              return {
                sideways: document.documentElement.scrollWidth - document.documentElement.clientWidth,
                pairs: shown.map(below => {
                  // The order's own page and a List row: the number, and one line below it that starts with the order's time.
                  const line = below.closest('.wasla-od-codes, .wasla-live-list-row__meta');
                  let main = line ? line.parentElement.querySelector('[data-od-heading], .wasla-live-screen-card__code') : below.previousElementSibling;
                  while (main && !/\d/.test(main.textContent)) main = main.previousElementSibling;
                  const code = below.querySelector('bdi');
                  const text = main ? main.textContent.replace(/^[^\d]*/, '').trim() : below.parentElement.firstChild.textContent.trim();
                  // The details title also holds a label for screen readers.
                  const mainRect = main ? textRect(main.querySelector('bdi') || main) : null;
                  const host = main ? main.getBoundingClientRect() : null;
                  const rect = below.getBoundingClientRect();
                  const first = document.createRange();
                  first.setStart(code.firstChild, 0);
                  first.setEnd(code.firstChild, 1);
                  const last = document.createRange();
                  last.setStart(code.firstChild, code.textContent.length - 1);
                  last.setEnd(code.firstChild, code.textContent.length);
                  return {
                    text, codes: code.textContent,
                    cut: !!main && (main.scrollWidth > main.clientWidth + 1 && getComputedStyle(main).display !== 'inline'),
                    outside: !!main && (mainRect.left < host.left - 1 || mainRect.right > host.right + 1),
                    below: !main || rect.top >= mainRect.bottom - 4,
                    // Both start at the same edge of the reading direction.
                    offset: !main ? 0 : document.documentElement.dir === 'rtl'
                      ? Math.abs(mainRect.right - textRect(line || code).right) : Math.abs(mainRect.left - textRect(line || code).left),
                    ltr: first.getBoundingClientRect().left < last.getBoundingClientRect().left,
                    inPage: rect.left >= -1 && rect.right <= document.documentElement.clientWidth + 1,
                    size: parseFloat(getComputedStyle(below).fontSize)
                  };
                })
              };
            })()
            """, ct);
        Assert.True(codes.GetProperty("sideways").GetDouble() <= 0, $"{context}: the page scrolls sideways.");
        var pairs = codes.GetProperty("pairs").EnumerateArray().ToList();
        Assert.True(pairs.Count > 0, $"{context}: no order shows its platform codes.");
        foreach (var pair in pairs)
        {
            Assert.Matches("^9999\\d\\d", pair.GetProperty("text").GetString());
            Assert.Matches("^(\\d{11} · [0-9A-F]{3}|2652-[0-9a-f]{4})$", pair.GetProperty("codes").GetString());
            Assert.False(pair.GetProperty("cut").GetBoolean(), $"{context}: the number is cut: {pair}");
            Assert.False(pair.GetProperty("outside").GetBoolean(), $"{context}: the number leaves its place: {pair}");
            Assert.True(pair.GetProperty("below").GetBoolean(), $"{context}: the codes are not below the number: {pair}");
            Assert.True(pair.GetProperty("offset").GetDouble() <= 3, $"{context}: the number and its codes do not start together: {pair}");
            Assert.True(pair.GetProperty("ltr").GetBoolean(), $"{context}: the codes do not run left to right: {pair}");
            Assert.True(pair.GetProperty("inPage").GetBoolean(), $"{context}: the codes leave the page: {pair}");
            Assert.True(pair.GetProperty("size").GetDouble() >= 12, $"{context}: the codes are under 12 px: {pair}");
        }
    }

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, CancellationToken ct, string view = "board")
    {
        var browser = await _host.BrowserAsync(culture, width, width < 992 ? 844 : 900, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the order number checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>(
                $"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', 'light'); localStorage.setItem('Wasla.liveScreen.viewMode', '{view}'); return true; }})()", ct);
        });
    }

    private async Task LoadAsync(HeadlessChromium browser, string path, string ready, CancellationToken ct)
    {
        try { await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct); }
        catch (TimeoutException) { await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct); }
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be measured.");
        Assert.True(await browser.WaitForAsync(ready, Wait, ct), $"{path} did not show the seeded orders. {_host.ServerErrors}");
        await Task.Delay(300, ct);
    }
}

/// <summary>
/// The fictional busy shift of <see cref="LiveScreenBoardSeed"/> with the restaurant's own six-digit order numbers and
/// platform codes shaped like the real ones; one New order is from before the numbers.
/// </summary>
internal static class OrderNumberScreensSeed
{
    /// <summary>A Trendyol Go order without an own number.</summary>
    public static readonly Guid OlderId = LiveScreenBoardSeed.CappedItemsId;
    public const string OlderCode = "TG-48233";

    /// <summary>The number and codes of <see cref="LiveScreenBoardSeed.NoteAndOptionsId"/>.</summary>
    public const string NotedNumber = "999990";
    public const string NotedCodes = "2652-b3f0";

    public static void Add(TenantDbContext db, DateTime now)
    {
        LiveScreenBoardSeed.Add(db, now);
        // The host's own orders are saved already; these are not yet.
        var orders = db.Orders.Local.Concat(db.Orders.ToList()).Distinct().OrderBy(o => o.ReceivedAt).ThenBy(o => o.Id).ToList();
        for (var i = 0; i < orders.Count; i++)
        {
            var order = orders[i];
            if (order.Id == OlderId)
                continue;
            var noted = order.Id == LiveScreenBoardSeed.NoteAndOptionsId;
            order.WaslaOrderNumber = noted ? 999990 : 999901 + i;
            order.WaslaOrderNumberSequence = 0;
            order.ExternalOrderCode = noted ? NotedCodes
                : order.Platform == FoodPlatform.TrendyolYemek ? $"119799{32000 + i * 137}" : $"2652-{0xa310 + i * 211:x4}";
            order.ShortOrderCode = order.Platform == FoodPlatform.TrendyolYemek ? $"{0x1E1 + i * 37:X3}" : null;
        }
    }
}
