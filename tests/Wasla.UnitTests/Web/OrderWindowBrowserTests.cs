using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Admin;
using Xunit;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The side window of the Orders list in a real headless browser against <see cref="TenantVisualWebHost"/> in Mock provider
/// mode with fictional orders (<see cref="OrderDetailsPageSeed"/>): opening with a real click, every way out, the address,
/// focus, an action and a reprint from the window, a late answer, a list refresh behind it, the history, the live
/// connection, sizes, right to left and the colours. Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrderWindowBrowserTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: OrderDetailsPageSeed.Add);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("escape")]
    [InlineData("button")]
    [InlineData("outside")]
    [InlineData("back")]
    public async Task AClickOpensTheOrderBesideTheList_AndEveryWayOutGivesTheListAndTheFocusBack(string way)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadListAsync(browser, ct, "&sortBy=orderedAt&sortDirection=desc");
        var before = await browser.EvaluateAsync<JsonElement>(ListState, ct);

        await OpenAsync(browser, OrderDetailsPageSeed.PreparingOrderId, ct);
        var open = await browser.EvaluateAsync<JsonElement>("""
            (() => ({
              path: location.pathname,
              focus: document.activeElement === document.querySelector('#orderSheetCode'),
              marked: [...document.querySelectorAll('.wasla-orders-row.is-open')].map(r => r.getAttribute('data-order-id')),
              dialog: document.querySelector('[data-order-window]').getAttribute('role') + ' ' + document.querySelector('[data-order-window]').getAttribute('aria-modal'),
              rows: document.querySelectorAll('.wasla-orders-row').length
            }))()
            """, ct);
        // A reload or a copied address shows the order's own page.
        Assert.Equal($"/orders/details/{OrderDetailsPageSeed.PreparingOrderId}", open.GetProperty("path").GetString());
        Assert.True(open.GetProperty("focus").GetBoolean(), "The focus did not go into the window.");
        Assert.Equal([OrderDetailsPageSeed.PreparingOrderId.ToString()], open.GetProperty("marked").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal("dialog true", open.GetProperty("dialog").GetString());
        Assert.Equal(before.GetProperty("rows").GetInt32(), open.GetProperty("rows").GetInt32());

        switch (way)
        {
            case "escape": await browser.PressKeyAsync("Escape", shift: false, ct); break;
            case "button": await ClickAsync(browser, ".wasla-od-window__close", ct); break;
            case "outside": await browser.ClickAtAsync(400, 500, ct); break;
            default: await browser.EvaluateAsync<bool>("(() => { history.back(); return true; })()", ct); break;
        }

        await WaitClosedAsync(browser, ct);
        Assert.True(await browser.WaitForAsync($"document.activeElement === {RowLink(OrderDetailsPageSeed.PreparingOrderId)}", Wait, ct), $"{way}: the focus did not return to the order's row.");
        Assert.Equal(before.GetRawText(), (await browser.EvaluateAsync<JsonElement>(ListState, ct)).GetRawText());
        Assert.True(await browser.EvaluateAsync<bool>("window.__samePage === true && !document.querySelector('.offcanvas-backdrop') && document.body.style.overflow === '' && getComputedStyle(document.documentElement).overflowY !== 'hidden'", ct), $"{way}: the page was reloaded or stays locked.");
        Assert.Null(_host.ServerErrors);
    }

    [Fact]
    public async Task OnAPhone_TheWindowFillsTheScreen_AndBackReturnsToTheSamePlaceInTheList()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 390, 844, ct);
        await LoadListAsync(browser, ct);
        await browser.EvaluateAsync<bool>($"(() => {{ {RowLink(OrderDetailsPageSeed.LongOrderId)}.scrollIntoView({{ block: 'center', behavior: 'instant' }}); return true; }})()", ct);
        var before = await browser.EvaluateAsync<JsonElement>(ListState, ct);
        Assert.True(before.GetProperty("scroll").GetDouble() > 0, "The list is not scrolled before the test.");

        await OpenAsync(browser, OrderDetailsPageSeed.LongOrderId, ct);
        var open = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const panel = document.querySelector('[data-order-window]').getBoundingClientRect();
              const bar = document.querySelector('[data-order-window] [data-order-details-actions]').getBoundingClientRect();
              const back = document.querySelector('.wasla-od-window__close-text').getBoundingClientRect();
              return { left: Math.round(panel.left), width: Math.round(panel.width), height: Math.round(panel.height), gap: window.innerHeight - bar.bottom, back: back.width > 40 && back.top < 60 };
            })()
            """, ct);
        Assert.Equal((0, 390, 844), (open.GetProperty("left").GetInt32(), open.GetProperty("width").GetInt32(), open.GetProperty("height").GetInt32()));
        Assert.InRange(open.GetProperty("gap").GetDouble(), -1, 1);
        Assert.True(open.GetProperty("back").GetBoolean(), "\"Siparişlere dön\" is not at the top.");

        await browser.EvaluateAsync<bool>("(() => { history.back(); return true; })()", ct);
        await WaitClosedAsync(browser, ct);
        Assert.Equal(before.GetRawText(), (await browser.EvaluateAsync<JsonElement>(ListState, ct)).GetRawText());
        Assert.Null(_host.ServerErrors);
    }

    [Fact]
    public async Task ForwardOpensItAgain_AReloadShowsTheOrdersPage_AndBackFromThereReturnsToTheList()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadListAsync(browser, ct, "&platform=TrendyolYemek");
        await OpenAsync(browser, OrderDetailsPageSeed.NewOrderId, ct);
        await browser.PressKeyAsync("Escape", shift: false, ct);
        await WaitClosedAsync(browser, ct);

        await browser.EvaluateAsync<bool>("(() => { history.forward(); return true; })()", ct);
        await WaitOpenAsync(browser, OrderDetailsPageSeed.NewOrderId, ct);

        await browser.EvaluateAsync<bool>("(() => { document.documentElement.setAttribute('data-old', ''); setTimeout(() => location.reload()); return true; })()", ct);
        Assert.True(await browser.WaitForAsync(
            $"!document.documentElement.hasAttribute('data-old') && !!document.querySelector('[data-order-details-root][data-order-id=\"{OrderDetailsPageSeed.NewOrderId}\"]')", Wait, ct),
            "A reload did not show the order's page.");
        Assert.Contains("platform=TrendyolYemek", await browser.EvaluateAsync<string>("document.querySelector('[data-order-details-back]').getAttribute('href')", ct), StringComparison.Ordinal);

        // The page after the reload shares its history with the list: Back brings the list itself, and Forward the window.
        await browser.EvaluateAsync<bool>("(() => { history.back(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync(
            "location.pathname === '/orders' && location.search.includes('platform=TrendyolYemek') && !!document.querySelector('.wasla-orders-row') && !document.querySelector('[data-order-details-root]') && !!window.WaslaOrders?.orderWindow && document.readyState === 'complete'", Wait, ct),
            "Back after a reload did not show the list.");
        await browser.EvaluateAsync<bool>("(() => { history.forward(); return true; })()", ct);
        await WaitOpenAsync(browser, OrderDetailsPageSeed.NewOrderId, ct);
        await browser.PressKeyAsync("Escape", shift: false, ct);
        await WaitClosedAsync(browser, ct);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// Back pressed while the reloaded page still loads: its script, held here until the address has changed, comes too late
    /// to hear it and must notice it by itself. Otherwise the order stays under the list's address.
    /// </summary>
    [Fact]
    public async Task BackWhileTheReloadedPageStillLoads_ReturnsToTheList()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadListAsync(browser, ct, "&platform=TrendyolYemek");
        await OpenAsync(browser, OrderDetailsPageSeed.NewOrderId, ct);

        var script = _host.HoldNextRequest("GET", "/js/orders/orders-detail-page.js");
        await browser.EvaluateAsync<bool>("(() => { setTimeout(() => location.reload()); return true; })()", ct);
        await script.Reached.WaitAsync(Wait, ct);
        Assert.True(await browser.WaitForAsync("document.readyState === 'loading' && !!document.querySelector('[data-order-details-root]')", Wait, ct), "The order's page did not wait for its script.");
        await browser.EvaluateAsync<bool>("(() => { history.back(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync("location.pathname === '/orders' && !window.WaslaOrders?.detailPage", Wait, ct), "Back did not change the address while the page loads.");
        script.Release();

        Assert.True(await browser.WaitForAsync(
            "location.pathname === '/orders' && location.search.includes('platform=TrendyolYemek') && !!document.querySelector('.wasla-orders-row') && !document.querySelector('[data-order-details-root]') && !!window.WaslaOrders?.orderWindow && document.readyState === 'complete'", Wait, ct),
            "The order's page stayed under the list's address.");
        await browser.EvaluateAsync<bool>("(() => { history.forward(); return true; })()", ct);
        await WaitOpenAsync(browser, OrderDetailsPageSeed.NewOrderId, ct);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// The order's page loads once, also where its address is not written as the page knows it: an id in capitals, and the
    /// mark of a save that was lost, which the shared request script takes out of the address before the page's own runs.
    /// </summary>
    [Fact]
    public async Task TheOrdersPage_LoadsOnce_HoweverItsAddressIsWritten()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        var id = OrderDetailsPageSeed.NewOrderId.ToString();
        // The browser reports a reload the moment a script asks for it.
        await browser.AddScriptBeforePageScriptsAsync("navigation.addEventListener('navigate', e => { if (e.navigationType === 'reload') sessionStorage.setItem('reloaded', location.href); });", ct);
        await LoadListAsync(browser, ct);

        foreach (var address in new[] { id, id.ToUpperInvariant(), id + "?notSaved=1" })
        {
            await browser.EvaluateAsync<bool>($"(() => {{ document.documentElement.setAttribute('data-old', ''); setTimeout(() => location.assign('/orders/details/{address}')); return true; }})()", ct);
            Assert.True(await browser.WaitForAsync("!document.documentElement.hasAttribute('data-old') && document.readyState === 'complete' && !!window.WaslaOrders?.detailPage", Wait, ct), $"{address} did not load.");
            Assert.Equal(string.Empty, await browser.EvaluateAsync<string>("location.search", ct));
            Assert.Null(await browser.EvaluateAsync<string?>("sessionStorage.getItem('reloaded')", ct));
        }

        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The second press of a double click reaches the backdrop, while the window opens or just after it has.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADoubleClickOnARow_LeavesTheWindowOpen(bool secondAfterItOpened)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadListAsync(browser, ct);
        var at = await browser.EvaluateAsync<double[]>(
            $"(() => {{ const r = {RowLink(OrderDetailsPageSeed.PreparingOrderId)}.getBoundingClientRect(); return [r.left + r.width / 2, r.top + r.height / 2]; }})()", ct);

        await browser.ClickAtAsync(at[0], at[1], ct);
        if (secondAfterItOpened)
            await WaitOpenAsync(browser, OrderDetailsPageSeed.PreparingOrderId, ct);
        await browser.ClickAtAsync(at[0], at[1], ct, clickCount: 2);

        await WaitOpenAsync(browser, OrderDetailsPageSeed.PreparingOrderId, ct);
        await Task.Delay(600, ct);
        await WaitOpenAsync(browser, OrderDetailsPageSeed.PreparingOrderId, ct);
        // One click outside still closes it.
        await browser.ClickAtAsync(at[0], at[1], ct);
        await WaitClosedAsync(browser, ct);
    }

    [Theory]
    [InlineData("button")]
    [InlineData("escape")]
    public async Task ClosingItWhileItOpens_Works(string way)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadListAsync(browser, ct);

        await ClickAsync(browser, $"#order-{OrderDetailsPageSeed.PreparingOrderId} a.wasla-orders-row__link", ct);
        var opening = await browser.EvaluateAsync<bool>($$"""
            (() => {
              const opening = document.querySelector('[data-order-window]').classList.contains('showing');
              if ('{{way}}' === 'button') document.querySelector('.wasla-od-window__close').click();
              else document.activeElement.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
              return opening;
            })()
            """, ct);
        await WaitClosedAsync(browser, ct);
        Assert.True(opening, "The window had already opened, so this run did not check its opening.");
    }

    /// <summary>Back with a question over the window closes the question; the next Back closes the window.</summary>
    [Theory]
    [InlineData("approve", "#waslaConfirmDialog")]
    [InlineData("reject", ".modal")]
    public async Task BackUnderADialog_ClosesTheDialogFirst(string action, string dialog)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadListAsync(browser, ct);
        await OpenAsync(browser, OrderDetailsPageSeed.NewOrderId, ct);
        var button = $"[data-order-window] [data-order-action=\"{action}\"]";
        await ClickAsync(browser, button, ct);
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{dialog}.show')", Wait, ct), $"{action} did not ask.");
        await Task.Delay(400, ct);

        await browser.EvaluateAsync<bool>("(() => { history.back(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync($"!document.querySelector('.modal.show') && !document.body.classList.contains('modal-open') && document.activeElement === document.querySelector('{button}')", Wait, ct),
            "Back did not close the dialog and return to its button.");
        await WaitOpenAsync(browser, OrderDetailsPageSeed.NewOrderId, ct);
        Assert.Equal($"/orders/details/{OrderDetailsPageSeed.NewOrderId}", await browser.EvaluateAsync<string>("location.pathname", ct));
        Assert.Empty(await browser.EvaluateAsync<string[]>("window.__posts", ct));

        await browser.EvaluateAsync<bool>("(() => { history.back(); return true; })()", ct);
        await WaitClosedAsync(browser, ct);
        Assert.True(await browser.WaitForAsync($"document.activeElement === {RowLink(OrderDetailsPageSeed.NewOrderId)}", Wait, ct), "The focus did not return to the row.");
    }

    /// <summary>A receipt created while the window's read is under way: its notification finds nothing on screen.</summary>
    [Fact]
    public async Task AReceiptCreatedDuringTheRead_IsShownOnceTheOrderIs()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadListAsync(browser, ct);
        await browser.EvaluateAsync<bool>("(() => { window.__hold = ['/detail-panel']; return true; })()", ct);
        await ClickAsync(browser, $"#order-{OrderDetailsPageSeed.OnTheWayOrderId} a.wasla-orders-row__link", ct);
        Assert.True(await browser.WaitForAsync("window.__held.length === 1 && window.WaslaRealtime?.get()?.state() === 'connected'", Wait, ct), "The read is not held, or the window did not connect.");

        await browser.EvaluateAsync<bool>("(() => { window.__notified = 0; window.WaslaRealtime.get().on('PrintJobChanged', () => { window.__notified++; }); return true; })()", ct);
        using (var scope = _host.Services.CreateScope())
        {
            var receipts = scope.ServiceProvider.GetRequiredService<IReceiptPrintJobService>();
            Assert.True(await receipts.TryCreateReceiptJobAsync(TenantVisualWebHost.TenantId, OrderDetailsPageSeed.OnTheWayOrderId, 1, "Visual Test Restaurant", ct));
        }
        Assert.True(await browser.WaitForAsync("window.__notified > 0", Wait, ct), "The notification did not arrive.");

        await browser.EvaluateAsync<bool>("(() => { window.__held.forEach(release => release()); return true; })()", ct);
        await WaitOpenAsync(browser, OrderDetailsPageSeed.OnTheWayOrderId, ct);
        Assert.True(await browser.WaitForAsync("document.querySelector('[data-order-window] [data-order-print]')?.getAttribute('data-print-mode') === 'queued'", TimeSpan.FromSeconds(5), ct),
            "The window keeps the state from before the receipt.");
    }

    /// <summary>The row's link stays a link: a new tab keeps working, and the window leaves those clicks alone.</summary>
    [Fact]
    public async Task AModifiedOrMiddleClick_IsLeftToTheBrowser()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadListAsync(browser, ct);

        var handled = await browser.EvaluateAsync<string>($$"""
            (() => {
              const link = {{RowLink(OrderDetailsPageSeed.NewOrderId)}};
              const taken = [];
              window.addEventListener('click', ev => { if (ev.defaultPrevented) taken.push(ev.detail); ev.preventDefault(); });
              [{ ctrlKey: true }, { metaKey: true }, { shiftKey: true }, { altKey: true }, { button: 1 }].forEach((kind, i) =>
                link.dispatchEvent(new MouseEvent('click', Object.assign({ bubbles: true, cancelable: true, detail: i + 1 }, kind))));
              return taken.join(',') + '|' + link.getAttribute('href').split('?')[0] + '|' + location.pathname;
            })()
            """, ct);
        Assert.Equal($"|/orders/details/{OrderDetailsPageSeed.NewOrderId}|/orders", handled);
        Assert.False(await browser.EvaluateAsync<bool>("document.querySelector('[data-order-window]').classList.contains('show')", ct));
    }

    [Fact]
    public async Task Approve_FromTheWindow_ShowsTheNewStateInTheWindowAndTheRow_AndALateAnswerDoesNotUndoIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadListAsync(browser, ct);
        await OpenAsync(browser, OrderDetailsPageSeed.NewOrderId, ct);

        // Reads of the still new order, of the window and of the list, whose answers arrive only after the approval's own.
        await browser.EvaluateAsync<bool>($$"""
            (() => {
              window.__hold = ['/detail-panel', '/orders/table'];
              window.__late = Promise.all([window.WaslaOrders.orderWindow.refresh('{{OrderDetailsPageSeed.NewOrderId}}'), window.WaslaOrders.table.refreshOrdersTable()]);
              return true;
            })()
            """, ct);
        Assert.True(await browser.WaitForAsync("window.__held.length === 2", Wait, ct), "The earlier reads got no answers to hold.");

        await ClickAsync(browser, "[data-order-window] [data-order-action=\"approve\"]", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#waslaConfirmDialog.show')", Wait, ct), "Approve did not ask first.");
        Assert.True(await browser.EvaluateAsync<bool>(OnTop("#waslaConfirmDialog .modal-content"), ct), "The confirmation is not on top of the window.");
        await AcceptAsync(browser, ct);

        await WaitStatusAsync(OrderDetailsPageSeed.NewOrderId, OrderStatus.Preparing, ct);
        var preparing = $$"""
            (() => {
              const sheet = document.querySelector('[data-order-window].show [data-od-sheet]');
              const row = document.querySelector('#order-{{OrderDetailsPageSeed.NewOrderId}}');
              return !!sheet && sheet.getAttribute('data-order-status') === 'Preparing' && !!sheet.querySelector('[data-order-action="mark-ready"]')
                && sheet.querySelector('[aria-current="step"]').getAttribute('data-od-step') === 'Preparing'
                && row.getAttribute('data-order-status') === 'Preparing' && row.classList.contains('is-open');
            })()
            """;
        Assert.True(await browser.WaitForAsync(preparing, Wait, ct), "The window and the row do not both show the new state.");
        Assert.Equal([$"/orders/{OrderDetailsPageSeed.NewOrderId}/approve"], (await browser.EvaluateAsync<string[]>("window.__posts", ct)));
        Assert.True(await browser.WaitForAsync("document.activeElement?.getAttribute('data-order-action') === 'mark-ready' && !!document.activeElement.closest('[data-order-window]')", Wait, ct),
            "The focus did not move to the window's next action.");

        await browser.EvaluateAsync<bool>("(async () => { window.__held.splice(0).forEach(release => release()); await window.__late; return true; })()", ct);
        Assert.True(await browser.EvaluateAsync<bool>(preparing, ct), "A late answer put the old state back.");
        Assert.Null(_host.ServerErrors);
    }

    [Fact]
    public async Task AListRefreshBehindTheWindow_KeepsTheListsFilters_TheWindowAndTheFocus()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadListAsync(browser, ct, "&status=Preparing");
        var rows = await browser.EvaluateAsync<int>("document.querySelectorAll('.wasla-orders-row').length", ct);
        await OpenAsync(browser, OrderDetailsPageSeed.PreparingOrderId, ct);

        var after = await browser.EvaluateAsync<JsonElement>($$"""
            (async () => {
              const button = document.querySelector('[data-order-window] [data-order-action="mark-ready"]');
              button.focus();
              const old = document.querySelector('.wasla-orders-row');
              const read = await window.WaslaOrders.table.refreshOrdersTable();
              return {
                read, replaced: !old.isConnected, focus: document.activeElement === button,
                open: document.querySelector('[data-order-window]').classList.contains('show'),
                rows: document.querySelectorAll('.wasla-orders-row').length,
                statuses: [...new Set([...document.querySelectorAll('.wasla-orders-row')].map(r => r.getAttribute('data-order-status')))].join(),
                marked: document.querySelector('.wasla-orders-row.is-open')?.getAttribute('data-order-id')
              };
            })()
            """, ct);
        Assert.True(after.GetProperty("read").GetBoolean() && after.GetProperty("replaced").GetBoolean(), $"The list was not read again: {after}");
        Assert.True(after.GetProperty("focus").GetBoolean() && after.GetProperty("open").GetBoolean(), $"The refresh disturbed the window: {after}");
        Assert.Equal((rows, "Preparing"), (after.GetProperty("rows").GetInt32(), after.GetProperty("statuses").GetString()));
        Assert.Equal(OrderDetailsPageSeed.PreparingOrderId.ToString(), after.GetProperty("marked").GetString());

        // The order leaves the filtered list: closing gives the focus to the list itself.
        await ClickAsync(browser, "[data-order-window] [data-order-action=\"mark-ready\"]", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#waslaConfirmDialog.show')", Wait, ct), "Mark ready did not ask first.");
        await AcceptAsync(browser, ct);
        Assert.True(await browser.WaitForAsync(
            $"!document.querySelector('#order-{OrderDetailsPageSeed.PreparingOrderId}') && document.querySelector('[data-od-sheet]')?.getAttribute('data-order-status') === 'ReadyForPickup'", Wait, ct),
            "The window does not show the order that left the filtered list.");
        await browser.PressKeyAsync("Escape", shift: false, ct);
        await WaitClosedAsync(browser, ct);
        Assert.True(await browser.WaitForAsync("document.activeElement?.closest('#ordersTableHost') !== null && document.activeElement !== document.body", Wait, ct), "The focus is lost.");
        Assert.Null(_host.ServerErrors);
    }

    [Fact]
    public async Task TheHistory_TakesTheWindowsPlace_AndEscapeStepsBackToTheOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadListAsync(browser, ct);
        await OpenAsync(browser, OrderDetailsPageSeed.PreparingOrderId, ct);

        await ClickAsync(browser, "[data-order-window] [data-od-history-open]", ct);
        Assert.True(await browser.WaitForAsync("document.activeElement?.id === 'orderSheetHistoryTitle'", Wait, ct), "The history did not open with the focus on its title.");
        var kinds = "[...document.querySelectorAll('[data-order-window] [data-od-history-kind]')].filter(e => e.getClientRects().length).map(e => e.getAttribute('data-od-history-kind')).join()";
        Assert.Contains("order", await browser.EvaluateAsync<string>(kinds, ct), StringComparison.Ordinal);
        await ClickAsync(browser, "[data-order-window] [data-od-history-filter=\"receipt\"]", ct);
        Assert.Equal("receipt,receipt", await browser.EvaluateAsync<string>(kinds, ct));

        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.True(await browser.WaitForAsync("document.activeElement?.hasAttribute('data-od-history-open') && document.querySelector('[data-order-window]').classList.contains('show')", Wait, ct),
            "Escape did not step back to the order.");
        await browser.PressKeyAsync("Escape", shift: false, ct);
        await WaitClosedAsync(browser, ct);
    }

    /// <summary>
    /// The Orders list has no live connection of its own; the window's runs only while the window is open. A reprint asks
    /// first, is posted once, and the window follows the receipt; the history then lists it.
    /// </summary>
    [Fact]
    public async Task AReprint_FromTheWindow_AsksFirst_AndTheReceiptIsFollowedOnlyWhileTheWindowIsOpen()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadListAsync(browser, ct);
        const string running = "!!(window.WaslaRealtime && window.WaslaRealtime.get() && window.WaslaRealtime.get().isRunning())";
        Assert.False(await browser.EvaluateAsync<bool>(running, ct), "The list opened a live connection of its own.");

        await OpenAsync(browser, OrderDetailsPageSeed.OnTheWayOrderId, ct);
        Assert.True(await browser.WaitForAsync(running + " && window.WaslaRealtime.get().state() === 'connected'", Wait, ct), "The window did not connect.");

        const string print = "[data-order-window] [data-order-print]";
        await ClickAsync(browser, print, ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#waslaConfirmDialog.show')", Wait, ct), "A reprint did not ask first.");
        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.True(await browser.WaitForAsync($"!document.querySelector('#waslaConfirmDialog.show') && document.activeElement === document.querySelector('{print}')", Wait, ct),
            "Escape on the confirmation did not return to the print button.");
        Assert.True(await browser.EvaluateAsync<bool>("document.querySelector('[data-order-window]').classList.contains('show')", ct), "Escape on the confirmation closed the window too.");
        Assert.Empty(await browser.EvaluateAsync<string[]>("window.__posts", ct));

        await ClickAsync(browser, print, ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#waslaConfirmDialog.show')", Wait, ct), "The second reprint did not ask first.");
        await AcceptAsync(browser, ct);
        Assert.True(await browser.WaitForAsync($"document.querySelector('{print}')?.getAttribute('data-print-mode') === 'queued'", Wait, ct), "The window does not show the queued receipt.");
        Assert.Equal([$"/orders/{OrderDetailsPageSeed.OnTheWayOrderId}/print"], await browser.EvaluateAsync<string[]>("window.__posts", ct));

        // The history was rendered before this receipt: it is read again when it opens.
        await ClickAsync(browser, "[data-order-window] [data-od-history-open]", ct);
        Assert.True(await browser.WaitForAsync("document.querySelectorAll('[data-order-window] [data-od-history-kind=\"receipt\"]').length === 2 && document.activeElement?.id === 'orderSheetHistoryTitle'", Wait, ct),
            "The open history does not list the new receipt.");

        // The receipt moves on under the open history, which keeps the chosen kind and the focus.
        await ClickAsync(browser, "[data-order-window] [data-od-history-filter=\"receipt\"]", ct);
        await FinishReceiptAsync(OrderDetailsPageSeed.OnTheWayOrderId, ct);
        Assert.True(await browser.WaitForAsync("""
            (() => {
              const shown = [...document.querySelectorAll('[data-order-window] [data-od-history-kind]')].filter(e => !e.hidden);
              return shown.length === 2 && shown.every(e => e.getAttribute('data-od-history-kind') === 'receipt' && e.textContent.includes('Fiş yazıcıya gönderildi'))
                && document.activeElement?.getAttribute('data-od-history-filter') === 'receipt' && document.activeElement.getAttribute('aria-pressed') === 'true';
            })()
            """, Wait, ct), "The open history does not follow the receipt.");

        await browser.EvaluateAsync<bool>("(() => { history.back(); return true; })()", ct);
        await WaitClosedAsync(browser, ct);
        Assert.False(await browser.EvaluateAsync<bool>(running, ct), "The live connection outlives the window.");
        Assert.Null(_host.ServerErrors);
    }

    [Fact]
    public async Task AFailedRead_OffersARetryAndTheOrdersPage_AndAnOrderOnScreenStays()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadListAsync(browser, ct);
        await browser.EvaluateAsync<bool>("(() => { window.__failReads = true; return true; })()", ct);

        await ClickAsync(browser, $"#order-{OrderDetailsPageSeed.NewOrderId} a.wasla-orders-row__link", ct);
        Assert.True(await browser.WaitForAsync("document.activeElement?.hasAttribute('data-order-window-retry') && !!document.querySelector('[data-order-window].show:not(.showing)')", Wait, ct), "A failed read does not offer a retry.");
        Assert.StartsWith($"/orders/details/{OrderDetailsPageSeed.NewOrderId}", await browser.EvaluateAsync<string>("document.querySelector('[data-order-window-page]').getAttribute('href').replace(location.origin, '')", ct), StringComparison.Ordinal);

        await browser.EvaluateAsync<bool>("(() => { window.__failReads = false; return true; })()", ct);
        await ClickAsync(browser, "[data-order-window-retry]", ct);
        await WaitOpenAsync(browser, OrderDetailsPageSeed.NewOrderId, ct);
        Assert.True(await browser.WaitForAsync("document.activeElement?.id === 'orderSheetCode'", Wait, ct), "The focus is not on the order after the retry.");

        await browser.EvaluateAsync<bool>($"(async () => {{ window.__failReads = true; await window.WaslaOrders.orderWindow.refresh('{OrderDetailsPageSeed.NewOrderId}'); return true; }})()", ct);
        Assert.True(await browser.EvaluateAsync<bool>("document.querySelector('[data-order-window] [data-order-action=\"approve\"]').getClientRects().length > 0 && !!document.querySelector('.wasla-toast--warning')", ct),
            "A failed refresh took the order away or said nothing.");
    }

    /// <summary>A retry cannot help without a session: the window offers the sign-in, which leads back to the order.</summary>
    [Fact]
    public async Task AnEndedSession_OffersTheSignIn_NotARetry()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadListAsync(browser, ct);
        await browser.EvaluateAsync<bool>("(window.__failReads = 401, true)", ct);
        await ClickAsync(browser, $"#order-{OrderDetailsPageSeed.NewOrderId} a.wasla-orders-row__link", ct);

        Assert.True(await browser.WaitForAsync("document.activeElement?.textContent.trim() === 'Giriş Yap' && !!document.querySelector('[data-order-window].show:not(.showing)')", Wait, ct), "The window does not offer the sign-in.");
        var state = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const shown = [...document.querySelectorAll('[data-order-window-part]')].filter(e => !e.hidden);
              return { text: shown.map(e => e.innerText).join(), href: document.activeElement.pathname, retry: shown.some(e => e.querySelector('[data-order-window-retry]')) };
            })()
            """, ct);
        Assert.StartsWith("Oturum süresi doldu.", state.GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal($"/orders/details/{OrderDetailsPageSeed.NewOrderId}", state.GetProperty("href").GetString());
        Assert.False(state.GetProperty("retry").GetBoolean());

        // An order that is on screen stays, with the same reason.
        await browser.EvaluateAsync<bool>("(window.__failReads = false, true)", ct);
        await browser.PressKeyAsync("Escape", shift: false, ct);
        await WaitClosedAsync(browser, ct);
        await OpenAsync(browser, OrderDetailsPageSeed.NewOrderId, ct);
        await browser.EvaluateAsync<bool>($"(async () => {{ window.__failReads = 401; await window.WaslaOrders.orderWindow.refresh('{OrderDetailsPageSeed.NewOrderId}'); return true; }})()", ct);
        Assert.Contains("Oturum süresi doldu.", await browser.EvaluateAsync<string>("document.querySelector('.wasla-toast--warning')?.textContent ?? ''", ct), StringComparison.Ordinal);
        Assert.True(await browser.EvaluateAsync<bool>("document.querySelector('[data-order-window] [data-order-action=\"approve\"]').getClientRects().length > 0", ct), "The order left the screen.");
    }

    /// <summary>Another order clicked while the window still closes opens after it.</summary>
    [Fact]
    public async Task AClickOnAnotherOrderWhileItCloses_OpensThatOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadListAsync(browser, ct);
        var at = await browser.EvaluateAsync<double[]>(
            $"(() => {{ const r = {RowLink(OrderDetailsPageSeed.PreparingOrderId)}.getBoundingClientRect(); return [r.left + r.width / 2, r.top + r.height / 2]; }})()", ct);
        await OpenAsync(browser, OrderDetailsPageSeed.NewOrderId, ct);

        await browser.PressKeyAsync("Escape", shift: false, ct);
        await browser.ClickAtAsync(at[0], at[1], ct);

        await WaitOpenAsync(browser, OrderDetailsPageSeed.PreparingOrderId, ct);
        Assert.Equal($"/orders/details/{OrderDetailsPageSeed.PreparingOrderId}", await browser.EvaluateAsync<string>("location.pathname", ct));
        await browser.PressKeyAsync("Escape", shift: false, ct);
        await WaitClosedAsync(browser, ct);
    }

    /// <summary>Tab stays inside the window, also after a confirmation on top of it took Bootstrap's focus trap away.</summary>
    [Fact]
    public async Task TheFocusStaysInTheWindow_AlsoAfterAConfirmation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadListAsync(browser, ct);
        await OpenAsync(browser, OrderDetailsPageSeed.NewOrderId, ct);
        await ClickAsync(browser, "[data-order-window] [data-order-action=\"approve\"]", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#waslaConfirmDialog.show')", Wait, ct));
        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.True(await browser.WaitForAsync("!document.querySelector('.modal.show') && document.activeElement?.getAttribute('data-order-action') === 'approve'", Wait, ct), "The focus did not return to Approve.");

        // Past the last control the browser's own controls have their turn (the page then has no focused element); the page
        // behind the window never does.
        foreach (var shift in new[] { false, true })
        {
            var visited = new List<string>();
            for (var i = 0; i < 14; i++)
            {
                await browser.PressKeyAsync("Tab", shift, ct);
                visited.Add(await browser.EvaluateAsync<string>("""
                    (() => {
                      const at = document.activeElement;
                      if (!at || at === document.body) return 'browser';
                      return document.querySelector('[data-order-window]').contains(at) ? at.className.split(' ').slice(0, 2).join('.') + '#' + (at.getAttribute('data-order-action') || '') : 'page: ' + at.outerHTML.slice(0, 120);
                    })()
                    """, ct));
            }

            Assert.DoesNotContain(visited, v => v.StartsWith("page", StringComparison.Ordinal));
            // Close, the sold-out action, the phone number, the history, Approve, Reject and Print.
            Assert.Equal(7, visited.Where(v => v != "browser").Distinct().Count());
        }
    }

    [Theory]
    [InlineData("tr-TR", "light", 1440, 900, 640)]
    [InlineData("tr-TR", "dark", 1440, 900, 640)]
    [InlineData("ar-SA", "light", 1440, 900, 640)]
    [InlineData("tr-TR", "light", 1366, 768, 600)]
    [InlineData("tr-TR", "dark", 390, 844, 390)]
    [InlineData("ar-SA", "light", 390, 844, 390)]
    public async Task TheWindow_HasItsSizeAndColours(string culture, string theme, int width, int height, int expected)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, height, ct, theme: theme);
        await LoadListAsync(browser, ct);
        await OpenAsync(browser, OrderDetailsPageSeed.PreparingOrderId, ct);

        var look = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const panel = document.querySelector('[data-order-window]');
              const box = panel.getBoundingClientRect();
              const colour = value => { const probe = document.createElement('i'); probe.style.color = value; panel.appendChild(probe); const rgb = getComputedStyle(probe).color; probe.remove(); return rgb; };
              const token = name => colour(`var(${name})`);
              const button = panel.querySelector('[data-order-action="mark-ready"]');
              const row = document.querySelector('.wasla-orders-row [data-order-action="mark-ready"]');
              const step = panel.querySelector('[aria-current="step"]');
              const buttons = [...panel.querySelectorAll('[data-order-details-actions] button')].map(b => b.getBoundingClientRect());
              return {
                left: Math.round(box.left), right: Math.round(window.innerWidth - box.right), width: Math.round(box.width), height: Math.round(box.height),
                sideways: panel.scrollWidth > panel.clientWidth + 1 || document.documentElement.scrollWidth > window.innerWidth + 1,
                buttonsInside: buttons.length === 2 && buttons.every(b => b.left >= box.left && b.right <= box.right && b.bottom <= window.innerHeight && b.height >= 44),
                ready: getComputedStyle(button).backgroundColor, rowReady: getComputedStyle(row).backgroundColor, action: token('--wasla-action'),
                dot: getComputedStyle(step, '::before').backgroundColor,
                pill: getComputedStyle(panel.querySelector('[data-od-status]')).color, pillToken: token('--wasla-order-preparing-ink')
              };
            })()
            """, ct);

        Assert.Equal((expected, height), (look.GetProperty("width").GetInt32(), look.GetProperty("height").GetInt32()));
        // From the end of the reading direction: the right, in Arabic the left.
        Assert.Equal(0, look.GetProperty(culture == "ar-SA" ? "left" : "right").GetInt32());
        Assert.Equal(culture == "ar-SA" ? "before" : "after", await browser.EvaluateAsync<string>(OrderDetailModalSeed.QuantitySign, ct));
        Assert.False(look.GetProperty("sideways").GetBoolean(), $"Something scrolls sideways: {look}");
        Assert.True(look.GetProperty("buttonsInside").GetBoolean(), $"The buttons are not whole at the bottom: {look}");

        // The owner's colours of 2026-12-26: Mark ready is black, at night orange, here and in the list's rows; in the
        // window only the current step's dot is orange, and the status keeps its own colour.
        var ready = theme == "dark" ? look.GetProperty("action").GetString() : "rgb(42, 42, 40)";
        Assert.Equal(ready, look.GetProperty("ready").GetString());
        Assert.Equal(ready, look.GetProperty("rowReady").GetString());
        Assert.Equal(look.GetProperty("pillToken").GetString(), look.GetProperty("pill").GetString());
        if (width >= 768)
        {
            var dot = look.GetProperty("dot").GetString()!.Split('(', ')')[1].Split(',').Select(v => double.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            Assert.True(dot[0] > dot[1] + 60 && dot[1] > dot[2], $"The current step's dot is not orange: {look}");
        }
        Assert.Null(_host.ServerErrors);
    }

    [Fact]
    public async Task AUserWhoMayActButNotPrint_SeesNoReceipts_AndOpensNoConnection()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct, signInAs: "kitchen");
        await LoadListAsync(browser, ct);
        await OpenAsync(browser, OrderDetailsPageSeed.PreparingOrderId, ct);

        var sheet = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const panel = document.querySelector('[data-order-window]');
              return {
                actions: panel.querySelectorAll('[data-order-action]').length,
                receipts: panel.querySelectorAll('[data-order-print], [data-print-outcome], [data-od-history-kind="receipt"]').length,
                connection: !!window.WaslaRealtime
              };
            })()
            """, ct);
        Assert.Equal((1, 0, false), (sheet.GetProperty("actions").GetInt32(), sheet.GetProperty("receipts").GetInt32(), sheet.GetProperty("connection").GetBoolean()));
    }

    /// <summary>A Viewer has no action and no print button on a new order, and so no empty bar, in the window or on a phone.</summary>
    [Fact]
    public async Task AUserWhoMayNeitherActNorPrint_SeesNoEmptyBar()
    {
        var ct = TestContext.Current.CancellationToken;
        const string bars = "[...document.querySelectorAll('[data-order-details-actions]')].filter(e => e.getClientRects().length > 0).length";
        await using (var browser = await BrowserAsync("tr-TR", 1440, 900, ct, signInAs: "viewer"))
        {
            await LoadListAsync(browser, ct);
            await OpenAsync(browser, OrderDetailsPageSeed.NewOrderId, ct);
            Assert.Equal(0, await browser.EvaluateAsync<int>(bars, ct));
            await browser.NavigateAsync(new Uri(_host.BaseAddress, $"/orders/details/{OrderDetailsPageSeed.NewOrderId}"), ct);
            Assert.Equal(0, await browser.EvaluateAsync<int>(bars, ct));
        }

        await using var phone = await BrowserAsync("tr-TR", 390, 844, ct, signInAs: "viewer");
        await phone.NavigateAsync(new Uri(_host.BaseAddress, $"/orders/details/{OrderDetailsPageSeed.NewOrderId}"), ct);
        Assert.Equal((0, 0), (await phone.EvaluateAsync<int>(bars, ct), await phone.EvaluateAsync<int>("document.querySelectorAll('[data-order-action], [data-order-print]').length", ct)));
        Assert.Null(_host.ServerErrors);
    }

    private static string RowLink(Guid orderId) => $"document.querySelector('#order-{orderId} a.wasla-orders-row__link')";

    /// <summary>The element is what a click at its centre reaches.</summary>
    private static string OnTop(string selector) => $$"""
        (() => {
          const el = document.querySelector('{{selector}}'), r = el.getBoundingClientRect();
          return el.contains(document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2));
        })()
        """;

    private const string ListState = """
        (() => ({ address: location.pathname + location.search, scroll: Math.round(window.scrollY), rows: document.querySelectorAll('.wasla-orders-row').length }))()
        """;

    /// <summary>
    /// Records the posts' paths; can keep back the answers of the next reads (window.__hold lists parts of their addresses)
    /// and fail the reads of the window.
    /// </summary>
    private const string Recorder = """
        window.__posts = [];
        window.__held = [];
        window.__hold = [];
        const realFetch = window.fetch.bind(window);
        window.fetch = async (url, options) => {
          const text = String((url && url.url) || url);
          if (options && options.method === 'POST' && !text.includes('/hubs/')) window.__posts.push(new URL(text, location.href).pathname);
          if (window.__failReads && text.includes('/detail-panel')) return new Response('', { status: window.__failReads === true ? 503 : window.__failReads });
          const held = window.__hold.findIndex(part => text.includes(part));
          if (held < 0) return realFetch(url, options);
          window.__hold.splice(held, 1);
          const response = await realFetch(url, { headers: options && options.headers });
          const body = await response.text();
          await new Promise(resolve => window.__held.push(resolve));
          return new Response(body, { status: response.status, headers: response.headers });
        };
        """;

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, int height, CancellationToken ct, string? signInAs = null, string theme = "light")
    {
        var browser = await _host.BrowserAsync(culture, width, height, mobile: width < 992, ct, signInAs);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the order window checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); return true; }})()", ct);
            await started.AddScriptBeforePageScriptsAsync(Recorder, ct);
        });
    }

    /// <summary>The list of the last two days, so the seed is on it whatever the hour in Türkiye.</summary>
    private async Task LoadListAsync(HeadlessChromium browser, CancellationToken ct, string more = "")
    {
        var today = Wasla.Application.Orders.OrdersReceivedAtQueryRange.GetTurkeyLocalToday();
        await browser.NavigateAsync(new Uri(_host.BaseAddress, $"/orders?startDate={today.AddDays(-1):yyyy-MM-dd}&endDate={today:yyyy-MM-dd}&pageSize=50{more}"), ct);
        Assert.True(await browser.WaitForAsync(
            "!!document.querySelector('.wasla-orders-row') && document.readyState === 'complete' && !!window.bootstrap && !!window.WaslaOrders?.orderWindow",
            TimeSpan.FromSeconds(15), ct), (_host.ServerErrors ?? "") + " The Orders list did not load.");
        await browser.EvaluateAsync<bool>("(window.__samePage = true)", ct);
    }

    /// <summary>A real click, as a user makes it: the browser counts it as one, which its Back button depends on.</summary>
    private static async Task ClickAsync(HeadlessChromium browser, string selector, CancellationToken ct)
    {
        var at = await browser.EvaluateAsync<double[]>($$"""
            (() => {
              const el = document.querySelector('{{selector}}');
              if (!el) return [];
              let r = el.getBoundingClientRect();
              if (r.top < 0 || r.bottom > window.innerHeight) { el.scrollIntoView({ block: 'center', behavior: 'instant' }); r = el.getBoundingClientRect(); }
              return [r.left + r.width / 2, r.top + r.height / 2];
            })()
            """, ct);
        Assert.True(at.Length == 2, $"{selector} is not on the page.");
        await browser.ClickAtAsync(at[0], at[1], ct);
    }

    private async Task OpenAsync(HeadlessChromium browser, Guid orderId, CancellationToken ct)
    {
        await ClickAsync(browser, $"#order-{orderId} a.wasla-orders-row__link", ct);
        await WaitOpenAsync(browser, orderId, ct);
    }

    private async Task WaitOpenAsync(HeadlessChromium browser, Guid orderId, CancellationToken ct) =>
        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('[data-order-window].show:not(.showing) [data-order-window-part=\"content\"]:not([hidden]) [data-od-sheet][data-order-id=\"{orderId}\"]')", Wait, ct),
            $"{_host.ServerErrors} The window did not open with {orderId}: {await browser.EvaluateAsync<string>("document.querySelector('[data-order-window]').className + ' ' + location.pathname", ct)}");

    private static async Task WaitClosedAsync(HeadlessChromium browser, CancellationToken ct) =>
        Assert.True(await browser.WaitForAsync(
            "(() => { const c = document.querySelector('[data-order-window]').classList; return !c.contains('show') && !c.contains('hiding') && location.pathname === '/orders' && !document.querySelector('.offcanvas-backdrop'); })()", Wait, ct),
            "The window did not close.");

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

    /// <summary>The order's waiting receipt as Print Bridge reports it: taken, then handed to the printer.</summary>
    private async Task FinishReceiptAsync(Guid orderId, CancellationToken ct)
    {
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        var jobId = await db.PrintJobs.Where(j => j.OrderId == orderId && j.Status == PrintJobStatus.Pending).Select(j => j.Id).SingleAsync(ct);
        using var scope = _host.Services.CreateScope();
        var bridge = scope.ServiceProvider.GetRequiredService<IPrintBridgeJobService>();
        Assert.Equal(PrintJobClaimResult.Claimed, (await bridge.TryMarkPrintingAsync(TenantVisualWebHost.TenantId, jobId, "Kitchen", null, ct)).Result);
        Assert.Equal(PrintJobClaimResult.Claimed, (await bridge.TryMarkPrintedAsync(TenantVisualWebHost.TenantId, jobId, ct)).Result);
    }

    private async Task WaitStatusAsync(Guid orderId, OrderStatus expected, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.Add(Wait);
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
