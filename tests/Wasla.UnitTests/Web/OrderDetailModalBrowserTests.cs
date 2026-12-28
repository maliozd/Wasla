using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;
using Xunit;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The Live Screen's order dialog (approved Figma frame 3091:6871) in a real headless browser, served by
/// <see cref="TenantVisualWebHost"/> with the fictional orders of <see cref="OrderDetailModalSeed"/>: the sheet of the
/// Orders list's side window, 680 px wide and only as high as its order, where only the middle scrolls; the whole screen on
/// a phone; Arabic mirrored, long Russian labels, the unknown order time, keyboard focus, the history, a lifecycle action
/// submitted from the dialog, and a refresh that keeps the user's place. Same browser and CDN prerequisites as the other
/// headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrderDetailModalBrowserTests : IAsyncLifetime
{
    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: OrderDetailModalSeed.Add);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData(1440, 900, "light")]
    [InlineData(1024, 768, "dark")]
    [InlineData(768, 1024, "light")]
    public async Task ALongOrder_ScrollsOnlyItsMiddle_AndAShortOneMakesALowerDialog(int width, int height, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", width, height, theme, ct);
        await OpenAsync(browser, OrderDetailModalSeed.LongOrderId, ct);

        var before = await LayoutAsync(browser, ct);
        Assert.Equal(680, before.GetProperty("width").GetDouble(), 1);
        Assert.True(Math.Abs(before.GetProperty("offCentre").GetDouble()) <= 1, $"{width}px: the dialog is not centred: {before}");
        Assert.True(before.GetProperty("top").GetDouble() >= 27 && before.GetProperty("bottomGap").GetDouble() >= 27, $"{width}px: the dialog comes too close to the edges: {before}");
        Assert.True(before.GetProperty("scrolls").GetBoolean(), $"{width}px: the long order does not scroll: {before}");
        Assert.False(before.GetProperty("othersScroll").GetBoolean(), $"{width}px: more than the middle scrolls: {before}");
        Assert.True(before.GetProperty("sideways").GetInt32() <= 0, $"{width}px: horizontal overflow: {before}");

        await browser.EvaluateAsync<bool>("(() => { const m = document.querySelector('#ordersLiveDetailModal [data-od-scroll]'); m.scrollTop = m.scrollHeight; return true; })()", ct);
        var after = await LayoutAsync(browser, ct);
        Assert.True(after.GetProperty("scrollTop").GetDouble() > 0, $"{width}px: the middle did not scroll: {after}");
        foreach (var fixedPart in new[] { "headTop", "actionsTop" })
            Assert.Equal(before.GetProperty(fixedPart).GetDouble(), after.GetProperty(fixedPart).GetDouble(), 0.5);

        // The unit price stands before the amount of a line with more than one, and only there.
        var prices = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const rows = [...document.querySelectorAll('#ordersLiveDetailModal .wasla-od-item')];
              const many = rows.filter(r => r.querySelector('.wasla-od-item__qty--multiple'));
              return {
                many: many.length,
                named: rows.filter(r => r.querySelector('[data-order-unit-price]')).length,
                allNamed: many.every(r => !!r.querySelector('[data-order-unit-price]')),
                first: many[0].querySelector('[data-order-unit-price]').textContent.trim()
              };
            })()
            """, ct);
        Assert.Equal(4, prices.GetProperty("many").GetInt32());
        Assert.Equal(4, prices.GetProperty("named").GetInt32());
        Assert.True(prices.GetProperty("allNamed").GetBoolean());
        Assert.Matches(@"^3 ×\s₺235,00$", prices.GetProperty("first").GetString()!);

        await CloseAsync(browser, ct);
        await OpenAsync(browser, OrderDetailModalSeed.SecondNewOrderId, ct);
        var low = await LayoutAsync(browser, ct);
        Assert.False(low.GetProperty("scrolls").GetBoolean(), $"{width}px: a short order scrolls: {low}");
        Assert.True(low.GetProperty("height").GetDouble() < before.GetProperty("height").GetDouble() - 40, $"{width}px: the dialog kept its height for a short order: {low}");
        Assert.Equal(low.GetProperty("top").GetDouble(), low.GetProperty("bottomGap").GetDouble(), 2);
    }

    [Theory]
    [InlineData("tr-TR", "light")]
    [InlineData("ar-SA", "dark")]
    public async Task OnAPhone_ItFillsTheScreen_WithItsTitleAboveAndItsActionsBelow(string culture, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, 390, 844, theme, ct);
        await OpenAsync(browser, OrderDetailModalSeed.LongOrderId, ct);

        var layout = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const m = document.getElementById('ordersLiveDetailModal');
              const box = s => m.querySelector(s).getBoundingClientRect();
              const content = box('.modal-content'), title = box('#ordersLiveDetailModalTitle'), close = box('.wasla-od-window__close');
              const body = m.querySelector('.wasla-od-window__body');
              body.scrollTop = body.scrollHeight;
              const last = [...m.querySelectorAll('.wasla-od-fact')].pop().getBoundingClientRect();
              const bar = box('[data-order-details-actions]');
              const amount = box('.wasla-od-item:first-child .wasla-od-item__amount'), unit = box('[data-order-unit-price]');
              return {
                width: content.width, height: content.height, titleTop: title.top, titleShown: title.width > 60 && title.height > 20,
                close: close.width + 'x' + close.height, closeInside: close.left >= 0 && close.right <= 390,
                barBottom: bar.bottom, lastBottom: last.bottom, barTop: bar.top,
                unitUnderAmount: unit.top > amount.top + 10,
                sideways: document.documentElement.scrollWidth - innerWidth + (body.scrollWidth - body.clientWidth)
              };
            })()
            """, ct);
        Assert.Equal((390, 844), ((int)Math.Round(layout.GetProperty("width").GetDouble()), (int)Math.Round(layout.GetProperty("height").GetDouble())));
        Assert.True(layout.GetProperty("titleShown").GetBoolean(), $"The title is not shown: {layout}");
        Assert.Equal("40x40", layout.GetProperty("close").GetString());
        Assert.True(layout.GetProperty("closeInside").GetBoolean(), $"The close button leaves the screen: {layout}");
        Assert.InRange(layout.GetProperty("barBottom").GetDouble(), 843, 844.5);
        Assert.True(layout.GetProperty("lastBottom").GetDouble() <= layout.GetProperty("barTop").GetDouble() + 0.5, $"The actions cover the last content: {layout}");
        Assert.True(layout.GetProperty("unitUnderAmount").GetBoolean(), $"The unit price is not under the amount: {layout}");
        Assert.True(layout.GetProperty("sideways").GetDouble() <= 0, $"Horizontal overflow at 390 px: {layout}");
        Assert.Null(_host.ServerErrors);
    }

    [Fact]
    public async Task Arabic_MirrorsTheLayout_AndKeepsCodesAndPhonesLeftToRight()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("ar-SA", 1440, 900, "light", ct);
        await OpenAsync(browser, OrderDetailModalSeed.StandardOrderId, ct);

        var layout = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const m = document.getElementById('ordersLiveDetailModal');
              const r = s => m.querySelector(s).getBoundingClientRect();
              // "2 × 45": in Arabic the quantity stands at the right, the sign next to it and the price at the left.
              const price = m.querySelector('[data-order-unit-price]').firstChild, sign = price.data.indexOf('×'), digit = price.data.slice(sign).search(/\d/) + sign;
              const at = i => { const range = document.createRange(); range.setStart(price, i); range.setEnd(price, i + 1); return range.getBoundingClientRect(); };
              return {
                dir: document.documentElement.dir,
                closeAtTheLeft: r('.wasla-od-window__close').right <= r('[data-od-heading]').left,
                platformLeftOfCode: r('.wasla-od-platform').right <= r('[data-od-heading]').left + 1,
                amountLeftOfName: r('.wasla-od-item__amount').right <= r('.wasla-od-item__name').left,
                unitPriceReadsFromTheRight: at(0).left >= at(sign).right - 0.5 && at(sign).left >= at(digit).right - 0.5,
                lifecycleBeforePrint: r('.wasla-orders-actions .btn').left >= r('[data-order-print]').right,
                codeDirection: getComputedStyle(m.querySelector('[data-od-heading] bdi')).direction,
                phoneDirection: m.querySelector('.wasla-od-customer__phone').dir
              };
            })()
            """, ct);
        Assert.Equal("rtl", layout.GetProperty("dir").GetString());
        foreach (var check in new[] { "closeAtTheLeft", "platformLeftOfCode", "amountLeftOfName", "unitPriceReadsFromTheRight", "lifecycleBeforePrint" })
            Assert.True(layout.GetProperty(check).GetBoolean(), $"Arabic is not mirrored ({check}): {layout}");
        Assert.Equal("before", await browser.EvaluateAsync<string>(OrderDetailModalSeed.QuantitySign, ct));
        Assert.Equal("ltr", layout.GetProperty("codeDirection").GetString());
        Assert.Equal("ltr", layout.GetProperty("phoneDirection").GetString());
    }

    [Theory]
    [InlineData(1024, 768)]
    [InlineData(390, 844)]
    public async Task Russian_LongLabels_StayInsideTheirControls(int width, int height)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("ru-RU", width, height, "light", ct);
        foreach (var id in new[] { OrderDetailModalSeed.ApprovedOrderId, OrderDetailModalSeed.StandardOrderId })
        {
            await OpenAsync(browser, id, ct);
            var clipped = await browser.EvaluateAsync<string[]>("""
                [...document.querySelectorAll('#ordersLiveDetailModal .btn, #ordersLiveDetailModal dt, #ordersLiveDetailModal .wasla-od-sheet__head > *')]
                  .filter(e => e.getClientRects().length > 0 && getComputedStyle(e).position !== 'absolute')
                  .filter(e => e.scrollWidth > e.clientWidth + 1 || e.getBoundingClientRect().right > e.closest('.modal-content').getBoundingClientRect().right + 0.5)
                  .map(e => e.className + ': ' + e.textContent.trim())
                """, ct);
            Assert.True(clipped.Length == 0, $"{width}px: clipped or overflowing: {string.Join(" | ", clipped)}");
            await CloseAsync(browser, ct);
        }
    }

    [Fact]
    public async Task WithoutAProviderTime_ItSaysSo_BesideTheTimeWaslaGotTheOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", ct);
        await OpenAsync(browser, OrderDetailModalSeed.NoProviderTimeOrderId, ct);
        const string codes = "document.querySelector('#ordersLiveDetailModal .wasla-od-codes').innerText.replace(/\\s+/g, ' ').trim()";
        Assert.Matches(@"^Wasla'ya alındı .*\d\d:\d\d ?Sipariş tarihi bilinmiyor", await browser.EvaluateAsync<string>(codes, ct));

        await CloseAsync(browser, ct);
        await OpenAsync(browser, OrderDetailModalSeed.StandardOrderId, ct);
        var known = await browser.EvaluateAsync<string>(codes, ct);
        Assert.DoesNotContain("bilinmiyor", known, StringComparison.Ordinal);
        Assert.DoesNotContain("Wasla'ya alındı", known, StringComparison.Ordinal);
        // The order's own page opens beside the Live Screen.
        Assert.Equal($"/orders/details/{OrderDetailModalSeed.StandardOrderId} _blank noopener noreferrer", await browser.EvaluateAsync<string>(
            "(() => { const a = document.querySelector('#ordersLiveDetailModal [data-order-open]'); return [a.getAttribute('href'), a.target, a.rel].join(' '); })()", ct));
    }

    [Fact]
    public async Task TheHistory_TakesTheOrdersPlace_AndEscapeStepsBackBeforeItCloses()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", ct);
        await OpenAsync(browser, OrderDetailModalSeed.LongOrderId, ct);
        await browser.EvaluateAsync<bool>("""
            (() => {
              const m = document.querySelector('#ordersLiveDetailModal [data-od-scroll]');
              m.scrollTop = m.scrollHeight;
              document.querySelector('#ordersLiveDetailModal [data-od-history-open]').click();
              return true;
            })()
            """, ct);
        const string shown = """
            (() => {
              const m = document.getElementById('ordersLiveDetailModal'), visible = s => m.querySelector(s).getClientRects().length > 0;
              return (visible('[data-od-history]') ? 'history' : '') + (visible('[data-od-detail]') ? 'order' : '') + ' ' + (document.activeElement.id || document.activeElement.hasAttribute('data-od-history-open'));
            })()
            """;
        Assert.Equal("history orderSheetHistoryTitle", await browser.EvaluateAsync<string>(shown, ct));

        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.Equal("order true", await browser.EvaluateAsync<string>(shown, ct));
        Assert.True(await browser.EvaluateAsync<bool>("document.querySelector('#ordersLiveDetailModal.show [data-od-scroll]').scrollTop > 0", ct), "The order did not come back where it was.");

        await CloseAsync(browser, ct);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// The order is read again while its history is open: Back still returns to where it was scrolled. On a wide screen the
    /// middle scrolls, on a phone the whole dialog.
    /// </summary>
    [Theory]
    [InlineData(1440, 900, "[data-od-scroll]")]
    [InlineData(390, 844, ".wasla-od-window__body")]
    public async Task AReadBehindTheHistory_KeepsWhereTheOrderWasScrolled(int width, int height, string scroller)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", width, height, "light", ct);
        await OpenAsync(browser, OrderDetailModalSeed.LongOrderId, ct);
        await browser.EvaluateAsync<bool>($$"""
            (() => {
              const body = document.getElementById('ordersLiveDetailModalBody');
              document.querySelector('#ordersLiveDetailModal {{scroller}}').scrollTop = 150;
              body.querySelector('[data-od-history-open]').click();
              window.__oldSheet = body.querySelector('[data-od-sheet]');
              document.dispatchEvent(new CustomEvent('wasla:order-action-completed', { detail: { orderId: '{{OrderDetailModalSeed.LongOrderId}}' } }));
              return true;
            })()
            """, ct);
        Assert.True(await browser.WaitForAsync("(() => { const s = document.querySelector('#ordersLiveDetailModal [data-od-sheet]'); return !!s && s !== window.__oldSheet && !s.querySelector('[data-od-history]').hidden; })()", TimeSpan.FromSeconds(10), ct), "The order was not read again behind its history.");
        Assert.True(await browser.EvaluateAsync<bool>("document.getElementById('orderSheetHistoryTitle').getBoundingClientRect().top >= 0", ct), "The history does not start at its top.");
        await browser.EvaluateAsync<bool>("(() => { document.querySelector('#ordersLiveDetailModal [data-od-history-close]').click(); return true; })()", ct);
        Assert.Equal(150, await browser.EvaluateAsync<double>($"document.querySelector('#ordersLiveDetailModal {scroller}').scrollTop", ct), 1);
    }

    /// <summary>Another place changed the order: what is on screen is replaced at once, never by a loading line.</summary>
    [Fact]
    public async Task ARefresh_KeepsTheScrollAndTheFocus_AndNeverEmptiesTheDialog()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", ct);
        await OpenAsync(browser, OrderDetailModalSeed.LongOrderId, ct);
        await browser.EvaluateAsync<bool>($$"""
            (() => {
              const body = document.getElementById('ordersLiveDetailModalBody'), sheet = body.querySelector('[data-od-sheet]');
              body.querySelector('[data-od-scroll]').scrollTop = 120;
              body.querySelector('[data-order-print]').focus({ preventScroll: true });
              window.__oldSheet = sheet;
              window.__emptied = false;
              new MutationObserver(() => { if (!body.querySelector('[data-od-sheet]')) window.__emptied = true; }).observe(body, { childList: true });
              document.dispatchEvent(new CustomEvent('wasla:order-action-completed', { detail: { orderId: '{{OrderDetailModalSeed.LongOrderId}}' } }));
              return true;
            })()
            """, ct);
        Assert.True(await browser.WaitForAsync("(() => { const s = document.querySelector('#ordersLiveDetailModal [data-od-sheet]'); return !!s && s !== window.__oldSheet; })()", TimeSpan.FromSeconds(10), ct), "The order was not read again.");
        Assert.False(await browser.EvaluateAsync<bool>("window.__emptied", ct), "The dialog was empty while it was read again.");
        Assert.Equal(120, await browser.EvaluateAsync<double>("document.querySelector('#ordersLiveDetailModal [data-od-scroll]').scrollTop", ct), 1);
        Assert.True(await browser.EvaluateAsync<bool>("document.activeElement.hasAttribute('data-order-print') && !!document.activeElement.closest('#ordersLiveDetailModal')", ct), "The focus left the print button.");

        // A read that fails leaves the order where it is.
        await browser.EvaluateAsync<bool>($$"""
            (() => {
              window.fetch = () => Promise.reject(new TypeError('offline'));
              document.dispatchEvent(new CustomEvent('wasla:order-action-completed', { detail: { orderId: '{{OrderDetailModalSeed.LongOrderId}}' } }));
              return true;
            })()
            """, ct);
        Assert.True(await browser.WaitForAsync("[...document.querySelectorAll('.toast, .wasla-toast, [role=\"alert\"]')].some(t => t.getClientRects().length > 0)", TimeSpan.FromSeconds(10), ct), "The failed read said nothing.");
        Assert.True(await browser.EvaluateAsync<bool>("!!document.querySelector('#ordersLiveDetailModal.show [data-od-sheet]')", ct), "The failed read took the order away.");
    }

    [Fact]
    public async Task Keyboard_TabStaysInTheDialog_AndEscapeReturnsFocusToTheOpener()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", ct);
        await LoadLiveScreenAsync(browser, ct);
        var opener = $"#ordersLiveScreenHost [data-order-detail=\"{OrderDetailModalSeed.StandardOrderId}\"]";
        Assert.True(await browser.EvaluateAsync<bool>($"(() => {{ const e = document.querySelector({JsonSerializer.Serialize(opener)}); e.focus(); return document.activeElement === e; }})()", ct));
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#ordersLiveDetailModal.show [data-order-details-actions]')", TimeSpan.FromSeconds(10), ct));
        Assert.True(await browser.EvaluateAsync<bool>("document.getElementById('ordersLiveDetailModal').getAttribute('aria-modal') === 'true'", ct));
        // The focus starts on the order's number once the dialog has opened.
        Assert.True(await browser.WaitForAsync("document.activeElement === document.querySelector('#ordersLiveDetailModal [data-od-heading]')", TimeSpan.FromSeconds(5), ct),
            "Focus did not move to the order's number.");

        // Bootstrap's focus trap: after the last control focus may pass the browser's own position (the document body)
        // and comes back to the dialog on the next Tab; it never reaches a control behind the dialog.
        var insideCount = 0;
        for (var i = 0; i < 16; i++)
        {
            await browser.PressKeyAsync("Tab", shift: false, ct);
            var where = await browser.EvaluateAsync<string>(
                "document.getElementById('ordersLiveDetailModal').contains(document.activeElement) ? 'dialog' : (document.activeElement === document.body ? 'body' : document.activeElement.outerHTML.slice(0, 120))", ct);
            Assert.True(where is "dialog" or "body", $"Tab {i + 1} reached a control behind the dialog: {where}");
            if (where == "dialog") insideCount++;
            if (where == "dialog" && await browser.EvaluateAsync<bool>("document.activeElement.matches('button, a')", ct))
                Assert.True(await browser.EvaluateAsync<bool>(
                    "(() => { const s = getComputedStyle(document.activeElement); return (s.outlineStyle !== 'none' && parseFloat(s.outlineWidth) > 0) || s.boxShadow !== 'none'; })()", ct),
                    $"Tab {i + 1}: the focused control has no visible focus indicator.");
        }
        Assert.True(insideCount >= 12, $"Focus stayed in the dialog on only {insideCount} of 16 Tab presses.");

        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.True(await browser.WaitForAsync("!document.querySelector('.modal.show, .modal-backdrop')", TimeSpan.FromSeconds(5), ct));
        Assert.True(await browser.WaitForAsync(
            $"document.activeElement && document.activeElement.getAttribute('data-order-detail') === '{OrderDetailModalSeed.StandardOrderId}'", TimeSpan.FromSeconds(5), ct),
            "Focus did not return to the order's details button.");
    }

    [Fact]
    public async Task Approve_InTheModal_WithConfirmationOff_SubmitsOnceAndShowsTheNextAction()
    {
        var ct = TestContext.Current.CancellationToken;
        // With confirmation on, the dialog replaces this modal (OrderActionConfirmBrowserTests); off, the action runs here.
        await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct))
        {
            db.UserOrderActionPreferences.Add(new UserOrderActionPreference { UserId = TenantVisualWebHost.OwnerId, ConfirmRoutineActions = false });
            await db.SaveChangesAsync(ct);
        }

        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", ct);
        await browser.AddScriptBeforePageScriptsAsync("""
            window.__orderActionPosts = 0;
            const realFetch = window.fetch.bind(window);
            window.fetch = (url, options) => {
              if (options && options.method === 'POST' && /\/orders\/[^/]+\/approve/.test(String(url))) window.__orderActionPosts++;
              return realFetch(url, options);
            };
            """, ct);
        await OpenAsync(browser, OrderDetailModalSeed.SecondNewOrderId, ct);
        Assert.True(await browser.WaitForAsync("window.WaslaOrders.actionPreference.confirmsRoutineActions() === false", TimeSpan.FromSeconds(10), ct),
            "The page did not read the stored preference.");

        Assert.True(await browser.EvaluateAsync<bool>("""
            (() => {
              const b = document.querySelector('#ordersLiveDetailModal [data-order-action="approve"]');
              b.click(); b.click();
              return true;
            })()
            """, ct));
        Assert.True(await browser.WaitForAsync(
            "!!document.querySelector('#ordersLiveDetailModal [data-order-action=\"mark-ready\"]')", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + " The modal did not show Mark ready after Approve (approving starts preparation).");
        Assert.Equal(1, await browser.EvaluateAsync<int>("window.__orderActionPosts", ct));
        Assert.True(await browser.EvaluateAsync<bool>(
            "document.querySelector('#ordersLiveDetailModal [data-order-open]').getAttribute('href') === '/orders/details/" + OrderDetailModalSeed.SecondNewOrderId + "'", ct));
    }

    private static async Task<JsonElement> LayoutAsync(HeadlessChromium browser, CancellationToken ct) =>
        await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const m = document.getElementById('ordersLiveDetailModal');
              const box = s => m.querySelector(s).getBoundingClientRect();
              const content = box('.modal-content'), scroll = m.querySelector('[data-od-scroll]');
              const others = ['.modal-content', '.wasla-od-window__body', '.wasla-od-window__content', '[data-od-sheet]', '[data-od-detail]'].map(s => m.querySelector(s));
              return {
                width: content.width, height: content.height, top: content.top, bottomGap: innerHeight - content.bottom,
                offCentre: (content.left + content.right) / 2 - document.documentElement.clientWidth / 2,
                scrolls: scroll.scrollHeight > scroll.clientHeight + 1, scrollTop: scroll.scrollTop,
                othersScroll: m.scrollHeight > m.clientHeight + 1 || others.some(e => e.scrollHeight > e.clientHeight + 1),
                sizes: [m, ...others].map(e => e.scrollHeight + '/' + e.clientHeight + ' ' + e.clientWidth + '/' + e.offsetWidth).join(', '), html: document.documentElement.clientWidth + '/' + innerWidth,
                sideways: Math.max(document.documentElement.scrollWidth - innerWidth, scroll.scrollWidth - scroll.clientWidth, ...others.map(e => e.scrollWidth - e.clientWidth)),
                headTop: box('.wasla-od-sheet__head').top, actionsTop: box('[data-order-details-actions]').top
              };
            })()
            """, ct);

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, int height, string theme, CancellationToken ct, string view = "board")
    {
        var browser = await _host.BrowserAsync(culture, width, height, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the order detail modal checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, ct);
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>(
                $"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); localStorage.setItem('Wasla.liveScreen.viewMode', '{view}'); return true; }})()", ct);
        });
    }

    private async Task LoadLiveScreenAsync(HeadlessChromium browser, CancellationToken ct)
    {
        try { await browser.NavigateAsync(new Uri(_host.BaseAddress, "/orders/live-display"), ct); }
        catch (TimeoutException) { await browser.NavigateAsync(new Uri(_host.BaseAddress, "/orders/live-display"), ct); }
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#ordersLiveScreenHost [data-order-id]')", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + " The Live Screen did not render the seeded orders.");
    }

    private async Task OpenAsync(HeadlessChromium browser, Guid orderId, CancellationToken ct)
    {
        if (!await browser.EvaluateAsync<bool>("!!(window.WaslaOrders && window.WaslaOrders.liveDetailModal)", ct))
            await LoadLiveScreenAsync(browser, ct);
        await browser.EvaluateAsync<bool>($"(() => {{ window.WaslaOrders.liveDetailModal.open('{orderId}', null); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('#ordersLiveDetailModal.show [data-od-sheet][data-order-id=\"{orderId}\"]') && !document.querySelector('#ordersLiveDetailModal.fade:not(.show)')",
            TimeSpan.FromSeconds(10), ct), (_host.ServerErrors ?? "") + $" The detail modal did not open for {orderId}.");
        await Task.Delay(350, ct);
    }

    private static async Task CloseAsync(HeadlessChromium browser, CancellationToken ct)
    {
        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.True(await browser.WaitForAsync("!document.querySelector('.modal.show, .modal-backdrop')", TimeSpan.FromSeconds(5), ct));
    }
}

/// <summary>Fictional orders for the order detail modal checks and screenshots: no real customer data.</summary>
internal static class OrderDetailModalSeed
{
    public static readonly Guid StandardOrderId = Guid.Parse("82000000-0000-4000-8000-0000000000d1");
    public static readonly Guid LongOrderId = Guid.Parse("82000000-0000-4000-8000-0000000000d2");
    public static readonly Guid ApprovedOrderId = Guid.Parse("82000000-0000-4000-8000-0000000000d3");
    public static readonly Guid NoProviderTimeOrderId = Guid.Parse("82000000-0000-4000-8000-0000000000d4");
    public static readonly Guid SecondNewOrderId = Guid.Parse("82000000-0000-4000-8000-0000000000d5");

    /// <summary>
    /// Where the sign stands on screen in the quantity boxes of the order details, the dialog, the side window and the page:
    /// "after" the number (2×), or "before" it (×2) in a page read from the right, as in the Live Screen's List.
    /// </summary>
    public const string QuantitySign = """
        (() => {
          const boxes = [...document.querySelectorAll('.wasla-od-item__qty')].filter(e => e.getClientRects().length);
          const at = (node, i) => { const range = document.createRange(); range.setStart(node, i); range.setEnd(node, i + 1); return range.getBoundingClientRect(); };
          return [...new Set(boxes.map(box => {
            const walker = document.createTreeWalker(box, NodeFilter.SHOW_TEXT);
            let node = walker.nextNode();
            while (node && !node.data.includes('×')) node = walker.nextNode();
            return at(node, node.data.indexOf('×')).left < at(node, node.data.search(/\d/)).left ? 'before' : 'after';
          }))].join();
        })()
        """;

    public static void Add(TenantDbContext db, DateTime now)
    {
        db.Orders.AddRange(
            Order(StandardOrderId, FoodPlatform.Yemeksepeti, "YS-58217", OrderStatus.New, now.AddMinutes(-6), providerTime: true,
                "Elif Demir", "+90 500 000 00 00", "Caferağa Mah. Örnek Sok. No: 12 D: 4, Kadıköy / İstanbul",
                "Zili çalmayın, bebek uyuyor. Kapıya bırakabilirsiniz.", PaymentMethod.OnlinePayment, deliveryFee: 0m, serviceFee: 5m, total: 940m,
                Item("Izgara Köfte Porsiyon", 1, 320m, null, ("Ekstra pilav", 40m)),
                Item("Tavuk Sote", 1, 275m, "Acısız olsun, lütfen."),
                Item("Mercimek Çorbası", 1, 110m, null),
                Item("Ayran", 2, 45m, null),
                Item("Fırın Sütlaç", 1, 140m, null)),
            Order(LongOrderId, FoodPlatform.TrendyolYemek, "TY-48213907", OrderStatus.Preparing, now.AddMinutes(-14), providerTime: true,
                "Kerem Aksoy", "+90 500 000 00 01", "Barbaros Mah. Örnek Cad. No: 48 Kat: 7, Ataşehir / İstanbul",
                "Ofis siparişi. Her menüyü ayrı paketleyip üzerine isim yazar mısınız? Peçete ve çatal-bıçak eklemeyin.",
                PaymentMethod.OnlinePayment, deliveryFee: 29.90m, serviceFee: 5m, total: 3509.90m,
                Item("Adana Dürüm", 3, 235m, "Biri soğansız olsun.", ("Acılı", 0m), ("Közlenmiş biber", 15m), ("Ayran yerine şalgam", 10m)),
                Item("Tavuk Şiş Porsiyon", 2, 290m, null, ("Bulgur pilavı", 0m), ("Ekstra lavaş", 10m)),
                Item("Karışık Izgara (2 kişilik)", 1, 845m, "Etler iyi pişmiş olsun.", ("Pilav yerine patates", 0m), ("Ekstra köz domates", 20m), ("Acı ezme", 25m)),
                Item("Lahmacun", 1, 110m, "Bol limon ve maydanoz."),
                Item("Mercimek Çorbası", 2, 125m, null, ("Kıtır ekmek", 15m)),
                Item("Çoban Salata", 1, 120m, null, ("Sos ayrı", 0m)),
                Item("İçli Köfte (2 adet)", 1, 180m, null),
                Item("Künefe", 1, 290m, "Sıcak gönderilsin.", ("Kaymaklı", 30m), ("Antep fıstığı", 40m)),
                Item("Sütlaç", 2, 130m, null),
                Item("Şalgam (Acılı)", 1, 55m, null),
                Item("Su (0,5 L)", 1, 20m, null),
                Item("Kola (Kutu)", 1, 60m, null)),
            Order(ApprovedOrderId, FoodPlatform.Yemeksepeti, "YS-30418", OrderStatus.Preparing, now.AddMinutes(-3), providerTime: true,
                "Mert Kaya", "+90 500 000 00 02", "Moda Mah. Örnek Sok. No: 3, Kadıköy / İstanbul", null,
                PaymentMethod.Cash, deliveryFee: 15m, serviceFee: 5m, total: 955m,
                Item("Izgara Köfte Porsiyon", 1, 320m, null, ("Ekstra pilav", 40m)),
                Item("Tavuk Sote", 1, 275m, null),
                Item("Ayran", 2, 45m, null),
                Item("Fırın Sütlaç", 1, 140m, null)),
            Order(NoProviderTimeOrderId, FoodPlatform.Yemeksepeti, "YS-58301", OrderStatus.New, now.AddMinutes(-4), providerTime: false,
                "Ayla Tekin", "+90 500 000 00 03", "Fenerbahçe Mah. Örnek Sok. No: 7, Kadıköy / İstanbul", null,
                PaymentMethod.CreditCard, deliveryFee: 0m, serviceFee: 0m, total: 385m,
                Item("Tavuk Sote", 1, 275m, null),
                Item("Mercimek Çorbası", 1, 110m, null)),
            Order(SecondNewOrderId, FoodPlatform.Yemeksepeti, "YS-30422", OrderStatus.New, now.AddMinutes(-1), providerTime: true,
                "Can Yıldız", "+90 500 000 00 04", "Rasimpaşa Mah. Örnek Sok. No: 9, Kadıköy / İstanbul", null,
                PaymentMethod.OnlinePayment, deliveryFee: 0m, serviceFee: 0m, total: 275m,
                Item("Tavuk Sote", 1, 275m, null)));
    }

    private static Order Order(Guid id, FoodPlatform platform, string code, OrderStatus status, DateTime receivedAt, bool providerTime,
        string customer, string phone, string address, string? note, PaymentMethod payment, decimal deliveryFee, decimal serviceFee,
        decimal total, params OrderItem[] items) => new()
    {
        Id = id,
        Platform = platform,
        ExternalOrderId = code,
        ExternalOrderCode = code,
        IdempotencyKey = $"{platform}:{code}",
        StoreId = TenantVisualWebHost.StoreIdOf(platform),
        SupplierId = TenantVisualWebHost.SupplierIdOf(platform),
        InternalStatus = status,
        PlatformStatus = status.ToString(),
        CustomerName = customer,
        CustomerPhone = phone,
        CustomerAddress = address,
        CustomerNote = note,
        TotalAmount = total,
        DeliveryFee = deliveryFee,
        ServiceFee = serviceFee,
        PaymentMethod = payment,
        PaymentStatus = payment == PaymentMethod.Cash ? PaymentStatus.Pending : PaymentStatus.Paid,
        CreatedAtPlatform = providerTime ? receivedAt : null,
        ReceivedAt = receivedAt,
        AcceptedAt = status is OrderStatus.New ? null : receivedAt.AddMinutes(1),
        RawPayloadJson = "{}",
        Items = items.Select((item, index) => { item.Sequence = index; return item; }).ToList()
    };

    private static OrderItem Item(string name, int quantity, decimal unitPrice, string? notes, params (string Name, decimal Price)[] options) => new()
    {
        ProductName = name,
        Quantity = quantity,
        UnitPrice = unitPrice,
        TotalPrice = unitPrice * quantity,
        Notes = notes,
        Options = options.Select((o, index) => new OrderItemOption { Name = o.Name, Price = o.Price, Sequence = index }).ToList()
    };
}
