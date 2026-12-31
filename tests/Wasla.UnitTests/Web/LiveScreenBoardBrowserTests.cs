using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;
using Xunit;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The Live Screen Board in its 3+2 layout and with the approved B2 order card (Figma 2687:10436, 2693:11228,
/// 2692:11351) in a real headless browser, served by <see cref="TenantVisualWebHost"/> with the fictional busy shift of
/// <see cref="LiveScreenBoardSeed"/>: three working columns and the On the way and Completed summaries at 1,440 and
/// 1,920 px, the card's reading order (products with options and notes, the order note after them, the 1 px line when
/// there is none), the card's text one step smaller than the first B2 build (owner, 2026-12-24: product name and order
/// code 16 px, quantity and waiting time 15 px, options 13 px and never under 12 px on a phone, item notes 14 px), the
/// bottom row (a one-line total, Details at 14 px and 44 px, Approve before Reject, a compact Mark ready), the summaries
/// opening and closing and their lines opening the order's details, the New cards' amber tint and a custom highlight
/// colour, the white headings with their status line, the outlined Reject and the summary chevrons
/// (dark mode keeping its bands and soft red Reject), and Arabic, dark and phone widths without sideways overflow. With
/// <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the screens are saved as PNG files. Same browser and CDN prerequisites
/// as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class LiveScreenBoardBrowserTests : IAsyncLifetime
{
    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: LiveScreenBoardSeed.Add);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData(1440, 900)]
    [InlineData(1920, 1080)]
    public async Task Desktop_ShowsThreeWorkingColumns_AndTheTwoSummariesBesideThem(int width, int height)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", width, height, "light", ct);
        await LoadAsync(browser, ct);
        await SaveScreenshotAsync(browser, $"board-{width}-light-tr", ct);

        var layout = await LayoutAsync(browser, ct);
        Assert.True(layout.GetProperty("sideways").GetDouble() <= 0, $"{width}px: horizontal overflow: {layout}");
        var columns = layout.GetProperty("columns");
        Assert.Equal(["new", "preparing", "ready"], columns.EnumerateArray().Select(c => c.GetProperty("key").GetString()!).ToArray());
        foreach (var column in columns.EnumerateArray())
            Assert.True(column.GetProperty("width").GetDouble() >= 288, $"{width}px: a working column is narrower than 18rem: {column}");
        // The summaries stand beside the working columns, after Ready in the reading direction.
        Assert.True(layout.GetProperty("summariesLeft").GetDouble() >= columns[2].GetProperty("right").GetDouble(), $"{width}px: {layout}");
        Assert.True(layout.GetProperty("summariesTop").GetDouble() <= columns[0].GetProperty("top").GetDouble() + 1, $"{width}px: {layout}");
        // On the way is open by default, Completed closed; both keep their name and live count.
        var onTheWay = layout.GetProperty("onTheWay");
        Assert.Equal("true", onTheWay.GetProperty("expanded").GetString());
        Assert.Equal(onTheWay.GetProperty("count").GetString(), onTheWay.GetProperty("rows").GetInt32().ToString());
        var completed = layout.GetProperty("completed");
        Assert.Equal("false", completed.GetProperty("expanded").GetString());
        Assert.Equal(0, completed.GetProperty("visibleRows").GetInt32());
        Assert.NotEqual("0", completed.GetProperty("count").GetString());
    }

    [Theory]
    [InlineData("tr-TR", 1440)]
    [InlineData("ru-RU", 1440)]
    [InlineData("tr-TR", 1920)]
    public async Task Card_ReadsProductsThenTheNote_AndKeepsTheBottomRowUsable(string culture, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, 900, "light", ct);
        await LoadAsync(browser, ct);

        var card = await CardAsync(browser, LiveScreenBoardSeed.NoteAndOptionsId, ct);
        // Products, then the order note, then the bottom row; the option and the item note under their product. Before the
        // bottom row stands the line for the time left to accept the order, unseen until its warning (WAS-367).
        Assert.Equal("wasla-live-card__identity,wasla-live-board-items,wasla-live-board-order-note,wasla-accept-deadline,wasla-live-card__footer", card.GetProperty("regions").GetString());
        Assert.Equal("Acısız · Soğan ve közlenmiş domates ayrı paket", card.GetProperty("firstOptions").GetString());
        Assert.True(card.GetProperty("optionUnderName").GetBoolean(), $"The option is not under its product: {card}");
        Assert.False(card.GetProperty("lineBeforeFooter").GetBoolean(), "A card with an order note draws no extra line.");
        Assert.True(card.GetProperty("approveBeforeReject").GetBoolean(), $"Approve is not before Reject: {card}");
        Assert.True(card.GetProperty("noteVisible").GetBoolean(), $"The order note is cut: {card}");

        var plain = await CardAsync(browser, LiveScreenBoardSeed.ManyItemsPreparingId, ct);
        Assert.True(plain.GetProperty("lineBeforeFooter").GetBoolean(), "Without an order note a 1 px line ends the product list.");
        Assert.Equal(7, plain.GetProperty("items").GetInt32());
        // Mark ready is as wide as its label needs and no wider (a long translation may make it wider).
        Assert.Equal("0", plain.GetProperty("readyGrow").GetString());
        if (culture == "tr-TR")
            Assert.True(plain.GetProperty("readyWidth").GetDouble() < plain.GetProperty("cardWidth").GetDouble() / 2, $"Mark ready is not compact: {plain}");
        Assert.True(plain.GetProperty("readyHeight").GetDouble() >= 44, $"Mark ready is under 44 px: {plain}");

        var capped = await CardAsync(browser, LiveScreenBoardSeed.CappedItemsId, ct);
        Assert.Equal(7, capped.GetProperty("items").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(capped.GetProperty("more").GetString()), $"The capped card does not say how many are left: {capped}");

        // Every card: the approved text sizes, the total on one line, Details at 14 px and at least 44 px, nothing outside
        // the card.
        var all = await browser.EvaluateAsync<JsonElement>("""
            [...document.querySelectorAll('#ordersLiveScreenHost .wasla-live-screen-card[data-live-layout="board"]')].map(card => {
              const total = card.querySelector('[data-total]');
              const details = card.querySelector('.wasla-live-screen-card__details');
              const c = card.getBoundingClientRect();
              const overflow = [...card.querySelectorAll('.btn, [data-total], .wasla-live-screen-card__product')]
                .filter(e => e.getClientRects().length && e.getBoundingClientRect().right > c.right + 0.5).map(e => e.className);
              const sizes = selector => [...new Set([...card.querySelectorAll(selector)].map(e => getComputedStyle(e).fontSize))].join(' ');
              return {
                code: card.querySelector('.wasla-live-screen-card__code').textContent.trim(),
                codeSize: sizes('.wasla-live-screen-card__code'),
                waitSize: sizes('.wasla-live-card__wait .wasla-live-screen-card__elapsed'),
                productSize: sizes('.wasla-live-screen-card__product'),
                qtySize: sizes('.wasla-live-screen-card__qty'),
                optionSize: sizes('.wasla-live-screen-card__options'),
                noteSize: sizes('.wasla-item-note'),
                totalLines: Math.round(total.getBoundingClientRect().height / parseFloat(getComputedStyle(total).lineHeight)),
                detailsSize: details.hidden ? null : getComputedStyle(details).fontSize,
                detailsHeight: details.hidden ? null : details.getBoundingClientRect().height,
                overflow
              };
            })
            """, ct);
        foreach (var entry in all.EnumerateArray())
        {
            Assert.True(entry.GetProperty("totalLines").GetInt32() == 1, $"{culture} {width}px: the total wraps: {entry}");
            Assert.True(entry.GetProperty("codeSize").GetString() == "16px", $"{culture} {width}px: the order code is not 16 px: {entry}");
            Assert.True(entry.GetProperty("waitSize").GetString() == "15px", $"{culture} {width}px: the waiting time is not 15 px: {entry}");
            Assert.True(entry.GetProperty("productSize").GetString() == "16px", $"{culture} {width}px: a product name is not 16 px: {entry}");
            Assert.True(entry.GetProperty("qtySize").GetString() == "15px", $"{culture} {width}px: a quantity is not 15 px: {entry}");
            Assert.True(entry.GetProperty("optionSize").GetString() is "" or "13px", $"{culture} {width}px: an option is not 13 px: {entry}");
            Assert.True(entry.GetProperty("noteSize").GetString() is "" or "16px", $"{culture} {width}px: an item note is not 16 px, as its product: {entry}");
            Assert.True(entry.GetProperty("overflow").GetArrayLength() == 0, $"{culture} {width}px: content outside the card: {entry}");
            if (entry.GetProperty("detailsSize").ValueKind == JsonValueKind.Null) continue;
            Assert.Equal("14px", entry.GetProperty("detailsSize").GetString());
            Assert.True(entry.GetProperty("detailsHeight").GetDouble() >= 44, $"Details is under 44 px: {entry}");
        }
        await SaveScreenshotAsync(browser, $"cards-{width}-{culture}", ct);

        // On a phone the root is 14 px and the card's text scales down with it, item notes included; options keep 12 px.
        await browser.SetViewportAsync(390, 844, mobile: true, ct);
        await Task.Delay(300, ct);
        var phone = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const sizes = selector => [...new Set([...document.querySelectorAll('#ordersLiveScreenHost .wasla-live-screen-card[data-live-layout="board"] ' + selector)]
                .map(e => getComputedStyle(e).fontSize))].join(' ');
              return { root: getComputedStyle(document.documentElement).fontSize, options: sizes('.wasla-live-screen-card__options'), notes: sizes('.wasla-item-note') };
            })()
            """, ct);
        Assert.True(phone.GetProperty("options").GetString() == "12px", $"{culture} 390px: an option is not 12 px: {phone}");
        Assert.True(phone.GetProperty("notes").GetString() == "14px", $"{culture} 390px: an item note is not 14 px: {phone}");
    }

    [Fact]
    public async Task Summaries_OpenAndClose_AndALineOpensTheOrderDetails_ReturningFocus()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", ct);
        await LoadAsync(browser, ct);

        // Completed opens with Enter on its heading button, and the choice is kept for the next visit.
        await browser.EvaluateAsync<bool>("(() => { document.querySelector('[data-board-summary-toggle=\"completed\"]').focus(); return true; })()", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
            "document.querySelector('[data-board-summary-toggle=\"completed\"]').getAttribute('aria-expanded') === 'true' && document.querySelectorAll('[data-board-column=\"completed\"] .wasla-live-summary-row').length > 0",
            TimeSpan.FromSeconds(5), ct), "Completed did not open.");
        await SaveScreenshotAsync(browser, "summaries-open-1440", ct);
        await LoadAsync(browser, ct);
        Assert.Equal("true", await browser.EvaluateAsync<string>("document.querySelector('[data-board-summary-toggle=\"completed\"]').getAttribute('aria-expanded')", ct));

        // A line of On the way opens the order's details; Escape returns focus to that line.
        var id = LiveScreenBoardSeed.OnTheWayId;
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('.wasla-live-summary-row__open[data-order-detail=\"{id}\"]').focus(); return true; }})()", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('#ordersLiveDetailModal.show [data-od-sheet][data-order-id=\"{id}\"]')", TimeSpan.FromSeconds(10), ct),
            (_host.ServerErrors ?? "") + " The summary line did not open the order's details.");
        await Task.Delay(350, ct);
        await SaveScreenshotAsync(browser, "summary-detail-1440", ct);
        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
            $"!document.querySelector('.modal.show, .modal-backdrop') && document.activeElement && document.activeElement.getAttribute('data-order-detail') === '{id}'",
            TimeSpan.FromSeconds(5), ct), "Focus did not return to the summary line.");

        // Closing On the way keeps its name and count and hides its lines.
        await browser.EvaluateAsync<bool>("(() => { document.querySelector('[data-board-summary-toggle=\"on-the-way\"]').click(); return true; })()", ct);
        var closed = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const column = document.querySelector('[data-board-column="on-the-way"]');
              return {
                expanded: column.querySelector('[data-board-summary-toggle]').getAttribute('aria-expanded'),
                count: column.querySelector('[data-board-count]').textContent,
                visibleRows: [...column.querySelectorAll('.wasla-live-summary-row')].filter(r => r.getClientRects().length > 0).length
              };
            })()
            """, ct);
        Assert.Equal("false", closed.GetProperty("expanded").GetString());
        Assert.NotEqual("", closed.GetProperty("count").GetString());
        Assert.Equal(0, closed.GetProperty("visibleRows").GetInt32());
    }

    [Fact]
    public async Task ADetailClosedAfterALiveUpdateDeliveredItsOrder_ReturnsFocusToTheClosedSummarysHeading_OrToTheLineOnThePage()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", ct);
        await LoadAsync(browser, ct);
        const string completedToggle = "[data-board-summary-toggle=\"completed\"]";
        Assert.Equal("false", await browser.EvaluateAsync<string>($"document.querySelector('{completedToggle}').getAttribute('aria-expanded')", ct));

        // Completed closed: the keyboard opens an On the way order's details, a live update delivers the order while
        // they are open, and Escape takes focus to Completed's heading button, not to the line hidden in it.
        var id = LiveScreenBoardSeed.OnTheWayId;
        await OpenDetailWithKeyboardAsync(browser, id, ct);
        await DeliverAndAnnounceAsync(id, ct);
        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('[data-board-column=\"completed\"] [data-order-detail=\"{id}\"]') && !!document.querySelector('#ordersLiveDetailModal.show')",
            TimeSpan.FromSeconds(15), ct), (_host.ServerErrors ?? "") + " The live update did not move the order into Completed while its details were open.");
        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
            $"!document.querySelector('.modal.show, .modal-backdrop') && document.activeElement === document.querySelector('{completedToggle}')",
            TimeSpan.FromSeconds(5), ct),
            "Focus did not return to Completed's heading button: " + await browser.EvaluateAsync<string>(FocusedElement, ct));
        Assert.True(await browser.EvaluateAsync<bool>("document.activeElement.getClientRects().length > 0", ct), "The focused element is not on the page.");
        await SaveScreenshotAsync(browser, "detail-focus-closed-completed-1440", ct);

        // Enter on the heading opens Completed. With it open, the next delivered order's line is on the page, and Escape
        // returns focus to that line.
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
            $"document.querySelector('{completedToggle}').getAttribute('aria-expanded') === 'true' && document.querySelector('[data-board-column=\"completed\"] [data-order-detail=\"{id}\"]').getClientRects().length > 0",
            TimeSpan.FromSeconds(5), ct), "Enter on the heading button did not open Completed.");
        var next = LiveScreenBoardSeed.OnTheWaySecondId;
        await OpenDetailWithKeyboardAsync(browser, next, ct);
        await DeliverAndAnnounceAsync(next, ct);
        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('[data-board-column=\"completed\"] [data-order-detail=\"{next}\"]') && !!document.querySelector('#ordersLiveDetailModal.show')",
            TimeSpan.FromSeconds(15), ct), (_host.ServerErrors ?? "") + " The live update did not move the second order into Completed.");
        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
            $"(() => {{ const line = document.querySelector('[data-board-column=\"completed\"] [data-order-detail=\"{next}\"]'); return !document.querySelector('.modal.show, .modal-backdrop') && document.activeElement === line && line.getClientRects().length > 0; }})()",
            TimeSpan.FromSeconds(5), ct),
            "Focus did not return to the delivered order's line in the open Completed summary: " + await browser.EvaluateAsync<string>(FocusedElement, ct));
    }

    [Fact]
    public async Task NewCards_KeepTheAmberTint_AndACustomColourTintsThem_WithTheEffectStillUnderReducedMotion()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", ct);
        await browser.SetReducedMotionAsync("reduce", ct);
        await LoadAsync(browser, ct);

        // The tint is the layer under the card's content (::before).
        string Tone(Guid id) =>
            $"getComputedStyle(document.querySelector('#ordersLiveScreenHost .wasla-live-screen-card[data-order-id=\"{id}\"]'), '::before').backgroundColor";
        // Orders that were already waiting when the page opened: the soft tint, no effect.
        Assert.Equal("rgb(251, 240, 211)", await browser.EvaluateAsync<string>(Tone(LiveScreenBoardSeed.NoteAndOptionsId), ct));
        Assert.False(await browser.EvaluateAsync<bool>("!!document.querySelector('#ordersLiveScreenHost .order-row-new')", ct));
        Assert.Equal("none", await browser.EvaluateAsync<string>(
            $"getComputedStyle(document.querySelector('#ordersLiveScreenHost .wasla-live-screen-card[data-order-id=\"{LiveScreenBoardSeed.ManyItemsPreparingId}\"]'), '::before').content", ct));

        // A saved custom colour: the soft tint of that colour, from the notification settings.
        await browser.EvaluateAsync<bool>("""
            (() => {
              document.dispatchEvent(new CustomEvent('wasla:notification-settings-applied', { detail: { settings: { newOrderHighlightColor: '#3b6fd8' } } }));
              return true;
            })()
            """, ct);
        var custom = await browser.EvaluateAsync<string>(Tone(LiveScreenBoardSeed.NoteAndOptionsId), ct);
        Assert.NotEqual("rgb(251, 240, 211)", custom);
        await SaveScreenshotAsync(browser, "custom-colour-1440", ct);

        // A new order: the effect's strong tone with its ring, still under reduced motion and without animation.
        var arrived = await AddNewOrderAsync(ct);
        await browser.EvaluateAsync<bool>("WaslaOrders.liveStore.requestRefresh().then(() => true)", ct);
        Assert.True(await browser.WaitForAsync(
            $"(() => {{ const c = document.querySelector('#ordersLiveScreenHost [data-order-id=\"{arrived}\"]'); return !!c && c.classList.contains('order-row-new'); }})()",
            TimeSpan.FromSeconds(15), ct), "The new order was not highlighted.");
        var effect = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const card = document.querySelector('#ordersLiveScreenHost [data-order-id="{{arrived}}"]');
              const style = getComputedStyle(card);
              const layer = getComputedStyle(card, '::before');
              return { background: layer.backgroundColor, ring: style.outlineWidth + ' ' + style.outlineStyle, animation: style.animationName, layerAnimation: layer.animationName };
            })()
            """, ct);
        Assert.Equal("none", effect.GetProperty("animation").GetString());
        Assert.Equal("none", effect.GetProperty("layerAnimation").GetString());
        Assert.NotEqual(custom, effect.GetProperty("background").GetString());
        Assert.Equal("2px solid", effect.GetProperty("ring").GetString());
    }

    // The notification settings preview shows the Board's New card as it is painted: the soft tint and its edge while an
    // order waits, the strong tone and ring of the arrival effect, and the same effect. Compared in both themes for the
    // default B2 amber and for a custom colour the user saved, against a real order arriving on the Board.
    [Theory]
    [InlineData("light", null)]
    [InlineData("dark", null)]
    [InlineData("light", "#3b6fd8")]
    [InlineData("dark", "#3b6fd8")]
    public async Task SettingsPreview_ShowsTheBoardsWaitingTint_AndArrivalEffect(string theme, string? customColour)
    {
        var ct = TestContext.Current.CancellationToken;
        var page = $"{theme} {customColour ?? "default"}";
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, theme, ct);
        // Reduced motion first: the tones are compared still; the effect itself after it.
        await browser.SetReducedMotionAsync("reduce", ct);
        await LoadAsync(browser, ct);

        if (customColour is not null)
        {
            // Saved through the modal, then read back by a new page.
            await OpenSettingsAsync(browser, ct);
            await browser.EvaluateAsync<bool>($$"""
                (() => {
                  const input = document.getElementById('NewOrderHighlightColorCustom');
                  input.value = '{{customColour}}';
                  input.dispatchEvent(new Event('input', { bubbles: true }));
                  document.getElementById('saveNotificationsBtn').click();
                  return true;
                })()
                """, ct);
            Assert.True(await browser.WaitForAsync(
                $"getComputedStyle(document.getElementById('notificationSettingsModal')).display === 'none' && WaslaOrders.state.notificationSettings.newOrderHighlightColor === '{customColour}'",
                TimeSpan.FromSeconds(15), ct), $"{page}: the custom colour was not saved. {_host.ServerErrors}");
            await LoadAsync(browser, ct);
            Assert.True(await browser.WaitForAsync("document.getElementById('ordersLiveScreenHost').getAttribute('data-new-tone') === 'custom'",
                TimeSpan.FromSeconds(10), ct), $"{page}: the saved colour was not applied to the Board.");
        }

        var arrived = await AddNewOrderAsync(ct);
        await browser.EvaluateAsync<bool>("WaslaOrders.liveStore.requestRefresh().then(() => true)", ct);
        Assert.True(await browser.WaitForAsync(
            $"(() => {{ const c = document.querySelector('#ordersLiveScreenHost [data-order-id=\"{arrived}\"]'); return !!c && c.classList.contains('order-row-new'); }})()",
            TimeSpan.FromSeconds(15), ct), $"{page}: the new order was not highlighted.");
        var board = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const waiting = document.querySelector('#ordersLiveScreenHost .wasla-live-screen-card[data-order-id="{{LiveScreenBoardSeed.NoteAndOptionsId}}"]');
              const arrived = document.querySelector('#ordersLiveScreenHost .wasla-live-screen-card[data-order-id="{{arrived}}"]');
              return { pale: getComputedStyle(waiting, '::before').backgroundColor, edge: getComputedStyle(waiting).borderTopColor,
                       strong: getComputedStyle(arrived, '::before').backgroundColor,
                       ring: getComputedStyle(arrived).outlineColor + ' ' + getComputedStyle(arrived).outlineWidth };
            })()
            """, ct);

        await OpenSettingsAsync(browser, ct);
        await SaveScreenshotAsync(browser, $"settings-preview-{theme}-{(customColour is null ? "default" : "custom")}", ct);
        const string ReadPreview = """
            (() => {
              const arrival = document.getElementById('newOrderHighlightPreview');
              const waiting = document.getElementById('newOrderHighlightPreviewWaiting');
              const active = document.querySelector('#notificationSettingsModal .wasla-color-swatch.active');
              return { pale: getComputedStyle(waiting).backgroundColor, edge: getComputedStyle(waiting).borderTopColor,
                       strong: getComputedStyle(arrival).backgroundColor,
                       ring: getComputedStyle(arrival).outlineColor + ' ' + getComputedStyle(arrival).outlineWidth,
                       effect: getComputedStyle(arrival).animationName,
                       swatch: active ? active.getAttribute('data-highlight-color') : '' };
            })()
            """;
        var preview = await browser.EvaluateAsync<JsonElement>(ReadPreview, ct);
        foreach (var tone in new[] { "pale", "edge", "strong", "ring" })
            Assert.True(board.GetProperty(tone).GetString() == preview.GetProperty(tone).GetString(),
                $"{page}: the preview's {tone} differs from the Board's. Board {board}, preview {preview}");
        Assert.Equal("none", preview.GetProperty("effect").GetString());
        Assert.Equal(customColour is null ? "yellow" : "", preview.GetProperty("swatch").GetString());
        if (customColour is null && theme == "light")
        {
            Assert.Equal("rgb(251, 240, 211)", preview.GetProperty("pale").GetString());
            Assert.Equal("rgb(251, 231, 184)", preview.GetProperty("strong").GetString());
        }

        // Without reduced motion the preview plays the effect the Board plays (fade, the default, on the tint layer).
        await browser.SetReducedMotionAsync("no-preference", ct);
        var effects = await browser.EvaluateAsync<JsonElement>($$"""
            (() => ({ board: getComputedStyle(document.querySelector('#ordersLiveScreenHost .wasla-live-screen-card[data-order-id="{{arrived}}"]'), '::before').animationName,
                      preview: getComputedStyle(document.getElementById('newOrderHighlightPreview')).animationName }))()
            """, ct);
        Assert.Equal("lvNewOrderFade", effects.GetProperty("board").GetString());
        Assert.Equal("lvNewOrderFade", effects.GetProperty("preview").GetString());
    }

    /// <summary>
    /// WAS-318: the pickup's "Gel Al" marker has its own line under the Board card's head (a narrow column has no room for
    /// a word beside the platform), in every culture, in both reading directions and on a phone. The order code keeps its
    /// width, and the marker stays inside the card. No other card carries it.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1440, 900, "light")]
    [InlineData("en-US", 1440, 900, "light")]
    [InlineData("ru-RU", 1024, 768, "dark")]
    [InlineData("ar-SA", 1440, 900, "light")]
    [InlineData("ar-SA", 390, 844, "dark")]
    public async Task APickupCard_ShowsItsMarker_OnItsOwnLineUnderTheHead(string culture, int width, int height, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, height, theme, ct);
        await LoadAsync(browser, ct);
        await browser.EvaluateAsync<bool>(
            $"(() => {{ document.querySelector('#ordersLiveScreenHost [data-order-id=\"{LiveScreenBoardSeed.PickupPreparingId}\"]').scrollIntoView({{ block: 'center' }}); return true; }})()", ct);
        await Task.Delay(200, ct);
        await SaveScreenshotAsync(browser, $"pickup-{width}-{theme}-{culture}", ct);

        var marker = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const card = document.querySelector('#ordersLiveScreenHost .wasla-live-screen-card[data-order-id="{{LiveScreenBoardSeed.PickupPreparingId}}"]');
              const badge = card && card.querySelector('[data-fulfillment-badge]');
              const head = card && card.querySelector('.wasla-live-card__head');
              const code = card && card.querySelector('.wasla-live-screen-card__code');
              if (!badge) return { found: false, cards: document.querySelectorAll('[data-fulfillment-badge]').length };
              const b = badge.getBoundingClientRect(), h = head.getBoundingClientRect(), c = code.getBoundingClientRect(), k = card.getBoundingClientRect();
              return {
                found: true,
                cards: document.querySelectorAll('#ordersLiveScreenHost [data-fulfillment-badge]').length,
                text: badge.querySelector('.wasla-fulfillment-badge__text').textContent,
                visible: b.width > 0 && b.height > 0,
                insideCard: b.left >= k.left - 0.5 && b.right <= k.right + 0.5,
                underHead: b.top >= h.bottom - 0.5,
                codeWidth: c.width,
                codeCut: code.scrollWidth > code.clientWidth + 1,
                // The marker line also holds a receipt problem's marker (WAS-340); a line with neither takes no space.
                emptyLines: [...document.querySelectorAll('#ordersLiveScreenHost [data-fulfillment-host]')]
                  .filter(e => !e.querySelector('[data-fulfillment-badge], [data-receipt-badge]') && e.getBoundingClientRect().height > 0).length,
                rtl: getComputedStyle(card).direction === 'rtl'
              };
            })()
            """, ct);

        Assert.True(marker.GetProperty("found").GetBoolean(), $"{culture} {width}px: the pickup card has no marker: {marker}");
        Assert.Equal(1, marker.GetProperty("cards").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(marker.GetProperty("text").GetString()));
        Assert.True(marker.GetProperty("visible").GetBoolean(), $"{culture} {width}px: the marker is not visible: {marker}");
        Assert.True(marker.GetProperty("insideCard").GetBoolean(), $"{culture} {width}px {theme}: the marker leaves the card: {marker}");
        Assert.True(marker.GetProperty("underHead").GetBoolean(), $"{culture} {width}px: the marker is not under the head: {marker}");
        Assert.True(marker.GetProperty("codeWidth").GetDouble() > 0, $"{culture} {width}px: the order code is squeezed out: {marker}");
        Assert.False(marker.GetProperty("codeCut").GetBoolean(), $"{culture} {width}px: the pickup's order code is cut: {marker}");
        Assert.Equal(0, marker.GetProperty("emptyLines").GetInt32());
        Assert.Equal(culture == "ar-SA", marker.GetProperty("rtl").GetBoolean());
    }

    [Theory]
    [InlineData("ar-SA", 1440, 900, "light")]
    [InlineData("tr-TR", 1440, 900, "dark")]
    [InlineData("ar-SA", 390, 844, "dark")]
    [InlineData("tr-TR", 1024, 768, "light")]
    public async Task ArabicDarkAndNarrowScreens_StayInsideTheScreen(string culture, int width, int height, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, height, theme, ct);
        await LoadAsync(browser, ct);
        await SaveScreenshotAsync(browser, $"board-{width}-{theme}-{culture}", ct);

        var layout = await LayoutAsync(browser, ct);
        Assert.True(layout.GetProperty("pageSideways").GetDouble() <= 0, $"{culture} {width}px {theme}: the page scrolls sideways: {layout}");
        var card = await CardAsync(browser, LiveScreenBoardSeed.NoteAndOptionsId, ct);
        if (culture == "ar-SA")
            Assert.True(card.GetProperty("platformLeftOfCode").GetBoolean(), $"Arabic is not mirrored: {card}");
        if (theme == "dark")
            Assert.NotEqual("rgb(251, 240, 211)", card.GetProperty("background").GetString());
    }

    [Theory]
    [InlineData("tr-TR", "light")]
    [InlineData("ar-SA", "light")]
    [InlineData("tr-TR", "dark")]
    public async Task HeadingsRejectAndSummaryChevrons_FollowTheApprovedBoard(string culture, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, 1440, 900, theme, ct);
        await LoadAsync(browser, ct);

        var look = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const host = document.getElementById('ordersLiveScreenHost');
              const probe = document.createElement('span');
              host.appendChild(probe);
              const colourOf = value => { probe.style.color = value; return getComputedStyle(probe).color; };
              const headings = ['new', 'preparing', 'ready', 'on-the-way', 'completed'].map(key => {
                const heading = host.querySelector('[data-board-column="' + key + '"] > .wasla-live-board__heading');
                const style = getComputedStyle(heading);
                const count = getComputedStyle(heading.querySelector('[data-board-count]'));
                return {
                  key, background: style.backgroundColor, line: style.borderTopWidth + ' ' + style.borderTopStyle,
                  lineColour: style.borderTopColor, statusColour: colourOf('var(--wasla-status-' + key + ')'),
                  count: count.backgroundColor, countInk: count.color
                };
              });
              const reject = getComputedStyle(host.querySelector('.wasla-live-screen-card[data-order-id="{{LiveScreenBoardSeed.NoteAndOptionsId}}"] [data-order-action="reject"]'));
              const result = {
                surface: colourOf('var(--lv-surface)'), danger: colourOf('var(--color-danger)'), headings,
                reject: { background: reject.backgroundColor, border: reject.borderTopWidth + ' ' + reject.borderTopColor, ink: reject.color }
              };
              probe.remove();
              return result;
            })()
            """, ct);
        var surface = look.GetProperty("surface").GetString();
        var reject = look.GetProperty("reject");
        foreach (var heading in look.GetProperty("headings").EnumerateArray())
        {
            var key = heading.GetProperty("key").GetString();
            if (theme == "light")
            {
                // White, with the column's status colour (its cards' stripes) as a 3 px line on top.
                Assert.True(heading.GetProperty("background").GetString() == surface, $"{culture} {key}: the heading is not white: {heading}");
                Assert.Equal("3px solid", heading.GetProperty("line").GetString());
                Assert.Equal(heading.GetProperty("statusColour").GetString(), heading.GetProperty("lineColour").GetString());
                Assert.Equal(key == "new" ? "rgb(246, 231, 196)" : "rgb(235, 230, 219)", heading.GetProperty("count").GetString());
                Assert.Equal(key == "new" ? "rgb(107, 74, 0)" : "rgb(29, 29, 27)", heading.GetProperty("countInk").GetString());
            }
            else
            {
                // The night palette keeps its status bands, with no line on top.
                Assert.True(heading.GetProperty("background").GetString() != surface, $"{key}: the dark heading lost its band: {heading}");
                Assert.Equal("0px", heading.GetProperty("line").GetString().Split(' ')[0]);
            }
        }
        if (theme == "light")
        {
            // Reject is outlined like Details: no fill of its own, a grey 1 px line and red text.
            Assert.Equal("rgba(0, 0, 0, 0)", reject.GetProperty("background").GetString());
            Assert.Equal("1px rgb(211, 204, 191)", reject.GetProperty("border").GetString());
            Assert.Equal("rgb(163, 48, 43)", reject.GetProperty("ink").GetString());
        }
        else
        {
            Assert.NotEqual("rgba(0, 0, 0, 0)", reject.GetProperty("background").GetString());
            Assert.Equal(look.GetProperty("danger").GetString(), reject.GetProperty("ink").GetString());
        }
        await SaveScreenshotAsync(browser, $"headings-1440-{theme}-{culture}", ct);

        // The heading's chevron points down while the summary is closed and up while it is open, in every direction.
        Assert.Equal(180, await ChevronAngleAsync(browser, "on-the-way", ct));
        Assert.Equal(0, await ChevronAngleAsync(browser, "completed", ct));
        await browser.EvaluateAsync<bool>("(() => { document.querySelectorAll('[data-board-summary-toggle]').forEach(t => t.click()); return true; })()", ct);
        await Task.Delay(400, ct);
        Assert.Equal("false", await browser.EvaluateAsync<string>("document.querySelector('[data-board-summary-toggle=\"on-the-way\"]').getAttribute('aria-expanded')", ct));
        Assert.Equal(0, await ChevronAngleAsync(browser, "on-the-way", ct));
        Assert.Equal(180, await ChevronAngleAsync(browser, "completed", ct));
    }

    /// <summary>The turn of a summary heading's chevron in whole degrees: 0 is the glyph's own downward point.</summary>
    private static async Task<int> ChevronAngleAsync(HeadlessChromium browser, string key, CancellationToken ct) =>
        await browser.EvaluateAsync<int>($$"""
            (() => {
              const t = getComputedStyle(document.querySelector('[data-board-summary-toggle="{{key}}"] .wasla-live-board__chevron')).transform;
              const m = t === 'none' ? new DOMMatrix() : new DOMMatrix(t);
              return Math.abs(Math.round(Math.atan2(m.b, m.a) * 180 / Math.PI));
            })()
            """, ct);

    private static async Task<JsonElement> LayoutAsync(HeadlessChromium browser, CancellationToken ct) =>
        await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const host = document.getElementById('ordersLiveScreenHost');
              const columns = [...host.querySelectorAll('.wasla-live-board > .wasla-live-board__column')].map(c => {
                const r = c.getBoundingClientRect();
                return { key: c.getAttribute('data-board-column'), width: r.width, left: r.left, right: r.right, top: r.top };
              });
              const summaries = host.querySelector('.wasla-live-board__summaries').getBoundingClientRect();
              const summary = key => {
                const column = host.querySelector('[data-board-column="' + key + '"]');
                const rows = [...column.querySelectorAll('.wasla-live-summary-row')];
                return {
                  expanded: column.querySelector('[data-board-summary-toggle]').getAttribute('aria-expanded'),
                  count: column.querySelector('[data-board-count]').textContent,
                  rows: rows.length,
                  visibleRows: rows.filter(r => r.getClientRects().length > 0).length
                };
              };
              return {
                columns, summariesLeft: summaries.left, summariesTop: summaries.top,
                onTheWay: summary('on-the-way'), completed: summary('completed'),
                sideways: Math.max(document.documentElement.scrollWidth - window.innerWidth, host.scrollWidth - host.clientWidth),
                pageSideways: document.documentElement.scrollWidth - window.innerWidth
              };
            })()
            """, ct);

    private static async Task<JsonElement> CardAsync(HeadlessChromium browser, Guid id, CancellationToken ct) =>
        await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const card = document.querySelector('#ordersLiveScreenHost .wasla-live-screen-card[data-order-id="{{id}}"]');
              const body = card.querySelector('.orders-card-body');
              const r = s => card.querySelector(s) && card.querySelector(s).getBoundingClientRect();
              const firstProduct = card.querySelector('.wasla-live-screen-card__product');
              const firstOptions = card.querySelector('.wasla-live-screen-card__options');
              const footer = card.querySelector('.wasla-live-card__footer');
              const approve = card.querySelector('[data-order-action="approve"]');
              const reject = card.querySelector('[data-order-action="reject"]');
              const ready = card.querySelector('[data-order-action="mark-ready"]');
              const note = card.querySelector('[data-order-note-text]');
              const rtl = document.documentElement.dir === 'rtl';
              return {
                regions: [...body.children].map(e => e.className.split(' ')[0]).join(','),
                firstOptions: firstOptions ? firstOptions.textContent : null,
                optionUnderName: !!firstOptions && firstOptions.getBoundingClientRect().top >= firstProduct.getBoundingClientRect().bottom - 1
                  && Math.abs(firstOptions.getBoundingClientRect()[rtl ? 'right' : 'left'] - firstProduct.getBoundingClientRect()[rtl ? 'right' : 'left']) < 1,
                lineBeforeFooter: parseFloat(getComputedStyle(footer).borderTopWidth) >= 1,
                approveBeforeReject: !!approve && !!reject && (rtl ? approve.getBoundingClientRect().left > reject.getBoundingClientRect().left : approve.getBoundingClientRect().right <= reject.getBoundingClientRect().left),
                noteVisible: !!note && note.scrollHeight <= note.clientHeight + 1,
                items: card.querySelectorAll('.wasla-live-screen-card__item').length,
                more: (card.querySelector('[data-items-more]:not([hidden])') || {}).textContent || '',
                cardWidth: card.getBoundingClientRect().width,
                readyWidth: ready ? ready.getBoundingClientRect().width : 0,
                readyHeight: ready ? ready.getBoundingClientRect().height : 0,
                readyGrow: ready ? getComputedStyle(ready).flexGrow : null,
                platformLeftOfCode: r('.orders-card-platform').right <= r('.wasla-live-screen-card__code').left + 1,
                background: getComputedStyle(card, '::before').backgroundColor
              };
            })()
            """, ct);

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, int height, string theme, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync(culture, width, height, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the Live Screen Board checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, ct);
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>(
                $"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); localStorage.setItem('Wasla.liveScreen.viewMode', 'board'); return true; }})()", ct);
        });
    }

    private async Task LoadAsync(HeadlessChromium browser, CancellationToken ct)
    {
        try { await browser.NavigateAsync(new Uri(_host.BaseAddress, "/orders/live-display"), ct); }
        catch (TimeoutException) { await browser.NavigateAsync(new Uri(_host.BaseAddress, "/orders/live-display"), ct); }
        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('#ordersLiveScreenHost .wasla-live-screen-card[data-order-id=\"{LiveScreenBoardSeed.NoteAndOptionsId}\"]')",
            TimeSpan.FromSeconds(15), ct), (_host.ServerErrors ?? "") + " The Live Screen did not render the seeded orders.");
        await Task.Delay(300, ct);
    }

    /// <summary>Opens the notification settings modal from the Live Screen's settings menu and shows its preview.</summary>
    private async Task OpenSettingsAsync(HeadlessChromium browser, CancellationToken ct)
    {
        await browser.EvaluateAsync<bool>("(() => { document.getElementById('ordersLiveDisplayNotificationSettings').click(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync(
            "(() => { const m = document.getElementById('notificationSettingsModal'); return !!m && m.classList.contains('show') && !!m.querySelector('#newOrderHighlightPreview'); })()",
            TimeSpan.FromSeconds(15), ct), $"The notification settings modal did not open. {_host.ServerErrors}");
        await browser.EvaluateAsync<bool>("(() => { document.getElementById('newOrderHighlightPreview').scrollIntoView({ block: 'center', behavior: 'instant' }); return true; })()", ct);
        await Task.Delay(400, ct);
    }

    private const string FocusedElement =
        "(() => { const e = document.activeElement; return e ? e.tagName + ' ' + (e.className || '') + ' ' + (e.getAttribute('data-order-detail') || e.getAttribute('data-board-summary-toggle') || '') + ' shown=' + (e.getClientRects().length > 0) : 'none'; })()";

    /// <summary>Opens an On the way order's details from its summary line with Enter, and waits for them.</summary>
    private async Task OpenDetailWithKeyboardAsync(HeadlessChromium browser, Guid id, CancellationToken ct)
    {
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('[data-board-column=\"on-the-way\"] [data-order-detail=\"{id}\"]').focus(); return true; }})()", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('#ordersLiveDetailModal.show [data-od-sheet][data-order-id=\"{id}\"]')", TimeSpan.FromSeconds(10), ct),
            (_host.ServerErrors ?? "") + " The summary line did not open the order's details.");
        // Bootstrap ignores Escape until the dialog's opening transition has finished.
        await Task.Delay(350, ct);
    }

    /// <summary>Stores the order as delivered and announces it at its new version, as synchronization does after its save.</summary>
    private async Task DeliverAndAnnounceAsync(Guid id, CancellationToken ct)
    {
        long version;
        await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct))
        {
            var order = await db.Orders.SingleAsync(o => o.Id == id, ct);
            order.InternalStatus = OrderStatus.Delivered;
            order.PlatformStatus = nameof(OrderStatus.Delivered);
            order.DeliveredAt = DateTime.UtcNow;
            order.ChangeVersion += 1;
            await db.SaveChangesAsync(ct);
            version = order.ChangeVersion;
        }
        await _host.Services.GetRequiredService<ITenantChangeNotifier>().NotifyAsync(TenantVisualWebHost.TenantId, new OrderChanged(id, version), ct);
    }

    private async Task<Guid> AddNewOrderAsync(CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        db.Orders.Add(LiveScreenBoardSeed.Order(id, FoodPlatform.Yemeksepeti, "YS-77460", OrderStatus.New, now, null, 280m,
            LiveScreenBoardSeed.Item("Tavuk Döner Dürüm", 2, null, "Acısız")));
        await db.SaveChangesAsync(ct);
        return id;
    }

    /// <summary>Saves the viewport as a PNG when WASLA_TEST_SCREENSHOTS names a folder; otherwise does nothing.</summary>
    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"live-board-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }
}

/// <summary>A fictional busy shift for the Board checks and screenshots: no real customer data.</summary>
internal static class LiveScreenBoardSeed
{
    public static readonly Guid NoteAndOptionsId = Guid.Parse("83000000-0000-4000-8000-0000000000b2");
    public static readonly Guid CappedItemsId = Guid.Parse("83000000-0000-4000-8000-0000000000b3");
    public static readonly Guid ManyItemsPreparingId = Guid.Parse("83000000-0000-4000-8000-0000000000c2");
    public static readonly Guid OnTheWayId = Guid.Parse("83000000-0000-4000-8000-0000000000e2");
    public static readonly Guid OnTheWaySecondId = Guid.Parse("83000000-0000-4000-8000-0000000000e1");

    /// <summary>A customer pickup ("Gel Al", WAS-318) in Preparing, with a long product name.</summary>
    public static readonly Guid PickupPreparingId = Guid.Parse("83000000-0000-4000-8000-0000000000c3");

    /// <summary>A Yemeksepeti courier order in Preparing, beside the pickup: the same platform logo in its head.</summary>
    public static readonly Guid YemeksepetiPreparingId = Guid.Parse("83000000-0000-4000-8000-0000000000c1");

    private const string LongNote = "Kapıda zil çalmayın, bebek uyuyor. Lütfen telefonla arayın; 3. kattayız, asansör çalışmıyor. Poşetleri kapının önüne bırakabilirsiniz.";
    private const string LongDish = "Karışık Izgara Tabağı (Adana, Kuzu Şiş, Tavuk Kanat)";

    public static void Add(TenantDbContext db, DateTime now)
    {
        db.Orders.AddRange(
            Order(Guid.Parse("83000000-0000-4000-8000-0000000000b1"), FoodPlatform.TrendyolYemek, "TG-48241", OrderStatus.New, now.AddMinutes(-1), null, 345m,
                Item("Tavuk Şiş Dürüm", 1, null, "Soğansız"), Item("Ayran", 1)),
            Order(NoteAndOptionsId, FoodPlatform.Yemeksepeti, "YS-50941", OrderStatus.New, now.AddMinutes(-3), LongNote, 1240m,
                Item("Adana Kebap", 2, null, "Acısız", "Soğan ve közlenmiş domates ayrı paket"), Item("Mercimek Çorbası", 1), Item("Ayran", 2)),
            Order(CappedItemsId, FoodPlatform.TrendyolYemek, "TG-48233", OrderStatus.New, now.AddMinutes(-6), null, 2180m,
                Item(LongDish, 1), Item("Lahmacun", 2, "Bol limonlu"), Item("Çoban Salata", 1), Item("Ayran", 3), Item("Künefe", 1),
                Item("Şalgam", 2, null, "Acılı"), Item("Gavurdağı Salata", 1), Item("İçli Köfte", 2), Item("Su (0,5 L)", 1)),
            Order(Guid.Parse("83000000-0000-4000-8000-0000000000b4"), FoodPlatform.Yemeksepeti, "YS-77452", OrderStatus.New, now.AddMinutes(-9), "Çatal bıçak istemiyorum.", 465m,
                Item("İskender (Tereyağlı, Yoğurtlu)", 1), Item("Şalgam", 1)),
            Order(Guid.Parse("83000000-0000-4000-8000-0000000000b5"), FoodPlatform.Yemeksepeti, "YS-50938", OrderStatus.New, now.AddMinutes(-11), null, 24980.50m,
                Item("Kuzu Tandır Porsiyon", 12), Item("Pirinç Pilavı", 12), Item("Ayran", 12)),

            Order(YemeksepetiPreparingId, FoodPlatform.Yemeksepeti, "YS-77448", OrderStatus.Preparing, now.AddMinutes(-7), "Zile basmayın, telefonla arayın.", 320m,
                Item("Tavuk Haşlama", 1), Item("Bulgur Pilavı", 1)),
            Order(ManyItemsPreparingId, FoodPlatform.TrendyolYemek, "TG-48219", OrderStatus.Preparing, now.AddMinutes(-10), null, 1865m,
                Item("Izgara Köfte Porsiyon", 2, "Az pişmiş"), Item(LongDish, 1), Item("Lahmacun", 2, "Bol limonlu, maydanoz ayrı"),
                Item("Közlenmiş Biber", 1), Item("Çoban Salata", 1, null, "Soğansız"), Item("Ayran", 3), Item("Fırın Sütlaç", 1)),
            Pickup(Order(PickupPreparingId, FoodPlatform.Yemeksepeti, "YS-50927", OrderStatus.Preparing, now.AddMinutes(-13), null, 705m,
                Item("Mengen Kuzu Güveç", 1, "Et biraz iyi pişsin."), Item("Fırın Sütlaç", 1), Item("Kola", 1))),
            Order(Guid.Parse("83000000-0000-4000-8000-0000000000c4"), FoodPlatform.TrendyolYemek, "TG-48211", OrderStatus.Preparing, now.AddMinutes(-16), null, 455m,
                Item("Hünkâr Beğendi", 1), Item("Ayran", 1)),

            Order(Guid.Parse("83000000-0000-4000-8000-0000000000d1"), FoodPlatform.Yemeksepeti, "YS-50914", OrderStatus.ReadyForPickup, now.AddMinutes(-17), null, 410m,
                Item("Tavuk Şiş", 1), Item("Pirinç Pilavı", 1)),
            Order(Guid.Parse("83000000-0000-4000-8000-0000000000d2"), FoodPlatform.TrendyolYemek, "TG-48205", OrderStatus.ReadyForPickup, now.AddMinutes(-21), null, 520m,
                Item("Kıymalı Pide", 2), Item("Ayran", 1)),
            Order(Guid.Parse("83000000-0000-4000-8000-0000000000d3"), FoodPlatform.Yemeksepeti, "YS-77425", OrderStatus.ReadyForPickup, now.AddMinutes(-25), null, 385m,
                Item("Karnıyarık", 1), Item("Cacık", 1)),

            Order(OnTheWaySecondId, FoodPlatform.TrendyolYemek, "TG-48190", OrderStatus.OnTheWay, now.AddMinutes(-31), null, 430m,
                Item("Tavuk Kanat", 1), Item("Ayran", 1)),
            Order(OnTheWayId, FoodPlatform.Yemeksepeti, "YS-50890", OrderStatus.OnTheWay, now.AddMinutes(-36), null, 607m,
                Item("Kuzu Şiş", 1, null, "Ekstra pilav"), Item("Bulgur Pilavı", 1), Item("Şalgam", 1)),
            Order(Guid.Parse("83000000-0000-4000-8000-0000000000e3"), FoodPlatform.Yemeksepeti, "YS-77410", OrderStatus.OnTheWay, now.AddMinutes(-42), null, 290m,
                Item("Mercimek Çorbası", 2)),

            Order(Guid.Parse("83000000-0000-4000-8000-0000000000f1"), FoodPlatform.Yemeksepeti, "YS-50871", OrderStatus.Delivered, now.AddMinutes(-48), null, 365m,
                Item("Etli Ekmek", 1), deliveredAt: now.AddMinutes(-1)),
            Order(Guid.Parse("83000000-0000-4000-8000-0000000000f2"), FoodPlatform.TrendyolYemek, "TG-48160", OrderStatus.Delivered, now.AddMinutes(-52), null, 240m,
                Item("Lahmacun", 2), deliveredAt: now.AddMinutes(-1)));
    }

    private static Order Pickup(Order order)
    {
        order.FulfillmentMode = OrderFulfillmentMode.CustomerPickup;
        order.CustomerAddress = string.Empty;
        return order;
    }

    public static Order Order(Guid id, FoodPlatform platform, string code, OrderStatus status, DateTime orderedAt, string? note, decimal total,
        params OrderItem[] items) => Order(id, platform, code, status, orderedAt, note, total, items, deliveredAt: null);

    public static Order Order(Guid id, FoodPlatform platform, string code, OrderStatus status, DateTime orderedAt, string? note, decimal total,
        OrderItem item, DateTime deliveredAt) => Order(id, platform, code, status, orderedAt, note, total, [item], deliveredAt);

    private static Order Order(Guid id, FoodPlatform platform, string code, OrderStatus status, DateTime orderedAt, string? note, decimal total,
        OrderItem[] items, DateTime? deliveredAt) => new()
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
        CustomerName = "Örnek Müşteri",
        CustomerPhone = "+90 500 000 00 00",
        CustomerAddress = "Örnek Mah. Örnek Sok. No: 1, Kadıköy / İstanbul",
        CustomerNote = note,
        TotalAmount = total,
        PaymentMethod = PaymentMethod.OnlinePayment,
        PaymentStatus = PaymentStatus.Paid,
        CreatedAtPlatform = orderedAt,
        ReceivedAt = orderedAt,
        AcceptedAt = status is OrderStatus.New ? null : orderedAt.AddMinutes(1),
        DeliveredAt = deliveredAt,
        RawPayloadJson = "{}",
        Items = items.Select((item, index) => { item.Sequence = index; return item; }).ToList()
    };

    public static OrderItem Item(string name, int quantity, string? notes = null, params string[] options) => new()
    {
        ProductName = name,
        Quantity = quantity,
        UnitPrice = 100m,
        TotalPrice = 100m * quantity,
        Notes = notes,
        Options = options.Select((o, index) => new OrderItemOption { Name = o, Price = 0m, Sequence = index }).ToList()
    };
}
