using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Orders;
using Wasla.Web.Security;

namespace Wasla.UnitTests.Web;

// WAS-399: the order page and the side window stay open while the platform's answer is awaited, and learn it by themselves.
// When they look and when they do not is in Orders/order-item-answer.test.js.
public sealed partial class OrderItemRemovalBrowserTests
{
    /// <summary>For a screen without a live connection: its next look comes after ten seconds.</summary>
    private static readonly TimeSpan NextLook = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Each end reaches the open order without a reload, and the user stays where they were. The Owner's screen has only the
    /// live connection here (its timer is taken away), a Viewer's and a Kitchen user's have none and only the timer.
    /// </summary>
    [Theory]
    [InlineData("page", null, "Changed", "tr-TR", 1440)]
    [InlineData("page", null, "Refused", "ar-SA", 390)]
    [InlineData("window", null, "Changed", "tr-TR", 1440)]
    [InlineData("window", null, "Unknown", "ru-RU", 390)]
    [InlineData("page", "viewer", "Changed", "en-US", 1440)]
    [InlineData("window", "kitchen", "Refused", "tr-TR", 1440)]
    public async Task ALateAnswer_ReachesTheOpenOrderByItself(string place, string? signInAs, string end, string culture, int width)
    {
        var id = await YemeksepetiOrderAsync("tok-late", OrderStatus.Preparing, Basket);
        await AskedAsync(id);
        var isLive = signInAs is null;
        var name = $"cevap-{place}-{signInAs ?? "owner"}-{end}-{culture[..2]}-{width}";
        await using var browser = await BrowserAsync(culture, width, 620, "light", "board", signInAs);
        await OpenWaitingAsync(browser, place, id, "Waiting", isLive);
        await ShootAsync(browser, $"{name}-1");

        // A look that finds nothing new draws nothing again.
        await browser.EvaluateAsync<bool>($"(() => {{ window.__drawn = {Drawn(place)}; window.__before = window.__looks; document.dispatchEvent(new Event('hidden.bs.modal')); return true; }})()", Ct);
        Assert.True(await browser.WaitForAsync("window.__looks > window.__before && window.__answered === window.__looks", Wait, Ct), "The order was not looked at.");
        await Task.Delay(300, Ct);
        Assert.True(await browser.EvaluateAsync<bool>($"window.__drawn === {Drawn(place)}", Ct), "The unchanged order was drawn again.");

        var row = $"document.querySelector('#ordersTableHost [data-order-id=\"{id}\"]')?.innerText ?? ''";
        var rowBefore = await browser.EvaluateAsync<string>(row, Ct);
        var before = await browser.EvaluateAsync<double[]>($$"""
            (() => {
              {{Places(place)}}.forEach(e => { e.scrollTop = 100; });
              [...document.querySelectorAll('{{Scope(place)}} [data-od-history-open]')].find(e => e.getClientRects().length).focus({ preventScroll: true });
              return {{Places(place)}}.map(e => e.scrollTop);
            })()
            """, Ct);
        switch (end)
        {
            case "Changed":
                Assert.True(await NoticeAsync(id, FakeYemeksepetiMiddleware.Order("tok-late", Basket[1..])));
                break;
            case "Refused":
                Assert.True(await Elsewhere().RefuseItemChangeAsync(TenantVisualWebHost.TenantId, id, Ct));
                break;
            default:
                await OverdueAsync(id);
                await OverdueAsync(id);
                break;
        }

        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{Scope(place)} [data-item-change=\"{end}\"]')", isLive ? Wait : NextLook, Ct), $"{name}: the open order does not say it. {_host.ServerErrors}");
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} [data-item-change=\"{end}\"]"));
        Assert.Equal(0, await CountAsync(browser, $"{Scope(place)} :is([data-item-change=\"Waiting\"], [data-item-mark=\"wait\"])"));
        Assert.Equal(end == "Changed" ? (1, 1) : (0, 0), (await VisibleAsync(browser, $"{Scope(place)} .is-out"), await VisibleAsync(browser, $"{Scope(place)} del")));
        Assert.Equal(end == "Unknown" ? 1 : 0, await VisibleAsync(browser, $"{Scope(place)} [data-order-item-step=\"retry\"]"));
        Assert.Equal(end != "Unknown" && signInAs != "viewer" ? 1 : 0, await VisibleAsync(browser, $"{Scope(place)} [data-order-remove-items]"));

        Assert.True(await browser.EvaluateAsync<bool>("window.__here === true && document.activeElement.matches('[data-od-history-open]')", Ct), "The page was loaded again or the focus moved.");
        var after = await browser.EvaluateAsync<double[]>($"{Places(place)}.map(e => e.scrollTop)", Ct);
        Assert.Equal(before.Length, after.Length);
        Assert.True(before.Any(top => top > 0), "Nothing scrolls here, so this run shows nothing about it.");
        Assert.All(before.Zip(after), pair => Assert.True(Math.Abs(pair.First - pair.Second) <= 40, $"It scrolled from {pair.First} to {pair.Second}."));
        Assert.True(await browser.WaitForAsync($"document.querySelector('[data-wasla-confirm-announcer]').textContent === document.querySelector('{Scope(place)} .wasla-item-change__title').textContent", Wait, Ct), "The answer was not announced.");
        if (place == "window" && end == "Changed")
            Assert.True(await browser.WaitForAsync($"({row}) !== {System.Text.Json.JsonSerializer.Serialize(rowBefore)}", Wait, Ct), "The list behind the window shows the old amount.");
        await ShootAsync(browser, $"{name}-2");
        Assert.Equal("", await OverflowAsync(browser));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>A question or the page's history that is open over the order is not taken away; the answer shows once it is closed.</summary>
    [Theory]
    [InlineData("page", "#waslaConfirmDialog", "[data-order-action=\"mark-ready\"]")]
    [InlineData("window", "#waslaConfirmDialog", "[data-order-action=\"mark-ready\"]")]
    [InlineData("page", "#orderHistoryPanel", "[data-od-history-open]")]
    public async Task WhatIsOpenOverTheOrder_Stays_AndTheAnswerComesAfterIt(string place, string over, string opens)
    {
        var id = await YemeksepetiOrderAsync("tok-over", OrderStatus.Preparing, Basket);
        await AskedAsync(id);
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", "board");
        await OpenWaitingAsync(browser, place, id, "Waiting", isLive: true);
        await PressAsync(browser, $"{Scope(place)} {opens}");
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{over}.show:not(.showing)')", Wait, Ct), $"{over} did not open.");
        await SettledAsync(browser);

        Assert.True(await NoticeAsync(id, FakeYemeksepetiMiddleware.Order("tok-over", Basket[1..])));

        var changed = $"!!document.querySelector('{Scope(place)} [data-item-change=\"Changed\"]')";
        Assert.False(await browser.WaitForAsync($"{changed} || !document.querySelector('{over}.show')", TimeSpan.FromSeconds(2), Ct), "What was open was disturbed.");
        await browser.PressKeyAsync("Escape", shift: false, Ct);
        Assert.True(await browser.WaitForAsync($"!document.querySelector('{over}.show') && {changed}", Wait, Ct), $"The answer did not come after it. {_host.ServerErrors}");
        Assert.True(await browser.EvaluateAsync<bool>($"window.__here === true && document.activeElement.matches('{opens}')", Ct), "The focus did not return to the button.");
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// "The new amount comes shortly" of Trendyol Go goes the same way: the new package comes, or five minutes pass, which
    /// nothing announces, so only the next look can find it.
    /// </summary>
    [Theory]
    [InlineData("page", "Changed")]
    [InlineData("window", "Changed")]
    [InlineData("window", "Unknown")]
    public async Task OnTrendyolGo_TheNewAmount_OrItsAbsence_ComesByItself(string place, string end)
    {
        _store.HoldNewPackages = true;
        var id = await OrderIdAsync(Preparing);
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", "board");
        await OpenWaitingAsync(browser, place, id, null, isLive: end == "Changed");
        await PressAsync(browser, $"{Scope(place)} [data-order-remove-items]");
        await DialogIsOpenAsync(browser);
        await ClickAsync(browser, "[data-removal-line=\"2\"] [data-removal-pick]");
        await ClickAsync(browser, "[data-removal-continue]");
        await ClickAsync(browser, "[data-removal-confirm]");
        Assert.True(await browser.WaitForAsync($"!document.querySelector('.modal.show') && !!document.querySelector('{Scope(place)} [data-item-change=\"Accepted\"]')", Wait, Ct), $"The order does not wait for its new amount. {_host.ServerErrors}");

        if (end == "Changed")
        {
            _store.ShowNewPackages();
            await PollAsync();
        }
        else
        {
            DateTime? longAgo = DateTime.UtcNow - OrderItemRemovals.WaitsFor - TimeSpan.FromSeconds(1);
            await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct);
            await db.Orders.Where(o => o.Id == id).ExecuteUpdateAsync(s => s.SetProperty(o => o.ItemRemovalRequestedAt, longAgo), Ct);
        }

        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{Scope(place)} [data-item-change=\"{end}\"]')", end == "Changed" ? Wait : NextLook, Ct), $"The open order does not say it. {_host.ServerErrors}");
        Assert.Equal(end == "Changed" ? 1 : 0, await VisibleAsync(browser, $"{Scope(place)} .is-out"));
        Assert.True(await browser.EvaluateAsync<bool>("window.__here === true", Ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>An ended session is said as such, by the button and by an order that waits, and only once.</summary>
    [Theory]
    [InlineData("page", false)]
    [InlineData("window", false)]
    [InlineData("page", true)]
    public async Task WithAnEndedSession_TheOrderSaysSo(string place, bool waits)
    {
        var id = waits ? await YemeksepetiOrderAsync("tok-ended", OrderStatus.Preparing, Basket) : await OrderIdAsync(Preparing);
        if (waits)
            await AskedAsync(id);
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", "board");
        await OpenWaitingAsync(browser, place, id, waits ? "Waiting" : null, isLive: true);
        await browser.SetCookieAsync(_host.BaseAddress, TenantAuthCookieNames.Active, "ended", Ct);

        if (waits)
            await browser.EvaluateAsync<bool>("(() => { document.dispatchEvent(new Event('hidden.bs.modal')); return true; })()", Ct);
        else
            await PressAsync(browser, $"{Scope(place)} [data-order-remove-items]");

        Assert.True(await browser.WaitForAsync("!!document.querySelector('.wasla-toast')", Wait, Ct), "Nothing was said.");
        await Task.Delay(500, Ct);
        Assert.Equal(["Oturum süresi doldu. Devam etmek için sayfayı yenileyin."], await browser.EvaluateAsync<string[]>(
            "[...document.querySelectorAll('.wasla-toast:not(.is-leaving)')].map(t => t.innerText.trim())", Ct));
        Assert.Equal(0, await CountAsync(browser, ".modal.show"));
        Assert.True(await VisibleAsync(browser, $"{Scope(place)} [data-order-items]") > 0, "The order left the screen.");
    }

    /// <summary>
    /// Opens the order on a page that counts its looks. With <paramref name="isLive"/> the ten-second timer never fires, and
    /// the live connection is there before this returns, so what comes afterwards came through it.
    /// </summary>
    private async Task OpenWaitingAsync(HeadlessChromium browser, string place, Guid id, string? notice, bool isLive)
    {
        await browser.AddScriptBeforePageScriptsAsync(
            """
            (() => {
              window.__looks = 0;
              window.__answered = 0;
              const realFetch = window.fetch;
              window.fetch = async function (url) {
                const isLook = String(url).includes('/detail-panel?view=window');
                if (isLook) window.__looks++;
                try { return await realFetch.apply(this, arguments); } finally { if (isLook) window.__answered++; }
              };
            """ + (isLive ? "const realTimeout = window.setTimeout; window.setTimeout = function (run, ms) { return ms === 10000 ? 0 : realTimeout.apply(this, arguments); };" : "") + "})();", Ct);
        await OpenAsync(browser, place, id);
        await browser.EvaluateAsync<bool>("window.__here = true", Ct);
        if (notice is not null)
            Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} [data-item-change=\"{notice}\"]"));
        if (isLive)
            Assert.True(await browser.WaitForAsync("window.WaslaRealtime?.get()?.state() === 'connected'", Wait, Ct), "The page has no live connection.");
    }

    /// <summary>The element that a fresh read replaces.</summary>
    private static string Drawn(string place) => $"document.querySelector('{(place == "page" ? Scope(place) : $"{Scope(place)} [data-od-sheet]")}')";

    /// <summary>What scrolls on this screen at this size.</summary>
    private static string Places(string place) =>
        $"[...(('{place}' === 'page') ? [document.scrollingElement] : []), ...document.querySelectorAll('{Scope(place)} :is([data-od-path], [data-od-scroll]), {Scope(place)} .wasla-od-window__body')].filter(e => e.getClientRects().length && e.scrollHeight > e.clientHeight + 1 && (e === document.scrollingElement || getComputedStyle(e).overflowY === 'auto'))";
}
