using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.PlatformManagement;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-274 in a real headless Chromium browser against <see cref="TenantVisualWebHost"/> (real controller, view, script,
/// stylesheets, command service and menu query over seeded SQLite), with a scripted <see cref="IPlatformMenuClient"/> in
/// place of Trendyol GO. Operated by keyboard: search narrows the sections and announces the count; Take off sale asks
/// first (Escape sends nothing) and names the required choice it may break; the confirmed change shows the platform's
/// read-back and is announced; Put on sale sends at once; a write without a confirming read shows "Result uncertain",
/// also when the menu is opened again from the entry page's link. The sidebar's "Menu and products" opens the same
/// screen, with a link to each menu when several connections offer one and an empty state when none does. Checked in
/// Turkish, English, Arabic (right to left) and Russian, light and dark, desktop and phone widths. Skips only when no
/// Chromium browser is installed or Bootstrap cannot be loaded from its CDN. No provider is called.
/// </summary>
[Trait("Category", "Browser")]
public sealed class PlatformMenuBrowserTests
{
    private const string TenantThemeKey = "Wasla.tenant.theme";
    private const string Store = "TY-2002";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    // Dialogs shown and hidden, and every check of a command under way (WAS-280, Wasla's database only).
    private const string Instrumentation = """
        window.__shown = 0;
        window.__hidden = 0;
        window.__checks = 0;
        window.__checksDone = 0;
        document.addEventListener('shown.bs.modal', function () { window.__shown++; });
        document.addEventListener('hidden.bs.modal', function () { window.__hidden++; });
        const realFetch = window.fetch.bind(window);
        window.fetch = (url, options) => {
          const text = String((url && url.url) || url);
          if ((!options || !options.method || options.method === 'GET') && text.indexOf('/menu/product-status?') !== -1) {
            window.__checks++;
            return realFetch(url, options).finally(() => { window.__checksDone++; });
          }
          return realFetch(url, options);
        };
        """;

    // Makes the page stop following a command 1.5 s after it started (the page's own limit is ten minutes), so a test can
    // let the following run out while the tab is hidden.
    private const string ShortFollowing = """
        Object.defineProperty(window, 'waslaPlatformMenuOptions', {
          configurable: true,
          get() { return window.__menuOptions; },
          set(value) { if (value) value.followMaxMs = 1500; window.__menuOptions = value; }
        });
        """;

    private static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>
    {
        ["p-ayran"] = "Ayran",
        ["p-cola"] = "Cola",
        ["p-soup"] = "Mercimek Çorbası",
        ["p-icli"] = "İçli Köfte"
    };

    public static TheoryData<string, string, string, int> Layouts() => new()
    {
        { "tr-TR", "ltr", "light", 1280 },
        { "en-US", "ltr", "dark", 1280 },
        { "ar-SA", "rtl", "dark", 390 },
        { "ru-RU", "ltr", "light", 390 }
    };

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TakeOffSale_PutOnSale_AwaitingVerification_AndResultUncertain_ByKeyboard_WithLabelsAndAnnouncements(
        string culture, string direction, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px";
        var menu = Menu();
        await using var host = await TenantVisualWebHost.StartAsync(
            configuration: new Dictionary<string, string?>
            {
                ["Wasla:PlatformManagement:Enabled"] = "true",
                ["Wasla:PlatformManagement:TenantIds:0"] = TenantVisualWebHost.TenantId.ToString()
            },
            configureServices: services =>
            {
                // Trendyol GO's branch client only: these tests follow the Trendyol GO card and menu, and the Mock
                // Yemeksepeti branch client (WAS-334) would add a second card to the entry page.
                services.RemoveAll<IPlatformStoreClient>();
                services.AddSingleton<IPlatformStoreClient, Wasla.Integrations.Platform.Mock.MockTrendyolYemekStoreClient>();
                services.RemoveAll<IPlatformMenuClient>();
                services.AddSingleton<IPlatformMenuClient>(menu);
            });
        var path = $"/platform-management/connections/{await ConnectionIdAsync(host, ct):D}/menu";
        await using var browser = await OpenAsync(host, path, culture, width, theme, ct);

        // ---- Layout, names and labels -------------------------------------------------------------------------------
        var page = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              const width = document.documentElement.clientWidth;
              const contrast = el => ratio(parse(getComputedStyle(el).color), behind(el));
              return {
                dir: document.documentElement.getAttribute('dir') || 'ltr',
                overflow: document.documentElement.scrollWidth > width,
                // The platform's text starts where the page's lines start, whatever its own language: at the start of its
                // parent's content (a category's button carries the heading's inset as its padding).
                startGap: Math.max(...[...document.querySelectorAll('[data-menu-section] bdi')].map(text => {
                  const box = text.parentElement.getBoundingClientRect(), s = getComputedStyle(text.parentElement);
                  const t = text.getBoundingClientRect();
                  return document.documentElement.dir === 'rtl'
                    ? box.right - parseFloat(s.borderRightWidth) - parseFloat(s.paddingRight) - t.right
                    : t.left - box.left - parseFloat(s.borderLeftWidth) - parseFloat(s.paddingLeft);
                })),
                sections: [...document.querySelectorAll('[data-menu-section] h2 bdi')].map(h => h.textContent.trim()),
                count: document.querySelector('[data-menu-count]').textContent.trim(),
                statuses: [...document.querySelectorAll('[data-menu-product]')].map(r => r.getAttribute('data-product-id') + ':' + r.querySelector('[data-product-status-label]').textContent.trim()),
                warning: document.querySelector('[data-product-id="p-ayran"] .wasla-menu__warning').textContent.trim(),
                statusContrast: Math.min(...[...document.querySelectorAll('[data-product-status]')].map(contrast)),
                warningContrast: contrast(document.querySelector('.wasla-menu__warning')),
                actionsOnScreen: [...document.querySelectorAll('[data-product-action]:not([hidden])')].every(b => {
                  const r = b.getBoundingClientRect();
                  return r.left >= 0 && r.right <= width;
                }),
                html: document.documentElement.outerHTML
              };
            })()
            """, ct);

        Assert.Equal(direction, page.GetProperty("dir").GetString());
        Assert.False(page.GetProperty("overflow").GetBoolean(), $"{label}: the page scrolls sideways.");
        Assert.True(page.GetProperty("startGap").GetDouble() < 1, $"{label}: a name starts {page.GetProperty("startGap").GetDouble():0} px from its line's start.");
        Assert.Equal(["Soğuk İçecekler", "Çorbalar"], page.GetProperty("sections").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal(Format(culture, "PlatformMenu.SearchCount", 4, 4), page.GetProperty("count").GetString());
        Assert.Equal(
            [
                $"p-ayran:{Resource(culture, "PlatformMenu.Status.Active")}",
                $"p-cola:{Resource(culture, "PlatformMenu.Status.Passive")}",
                $"p-soup:{Resource(culture, "PlatformMenu.Status.Active")}",
                $"p-icli:{Resource(culture, "PlatformMenu.Status.Active")}"
            ],
            page.GetProperty("statuses").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal(Resource(culture, "PlatformMenu.FreeOptionWarningShort"), page.GetProperty("warning").GetString());
        Assert.True(page.GetProperty("statusContrast").GetDouble() >= 4.5, $"{label}: status text contrast {page.GetProperty("statusContrast").GetDouble():0.00}.");
        Assert.True(page.GetProperty("warningContrast").GetDouble() >= 4.5, $"{label}: warning text contrast {page.GetProperty("warningContrast").GetDouble():0.00}.");
        Assert.True(page.GetProperty("actionsOnScreen").GetBoolean(), $"{label}: an action button is off screen.");
        Assert.DoesNotContain(Store, page.GetProperty("html").GetString());

        // Accessible names from the browser's accessibility tree: the search field by its label, every action by the
        // product it acts on.
        var search = Assert.Single(await browser.AccessibleNodesAsync("#platformMenuSearch", ct));
        Assert.Equal(Format(culture, "PlatformMenu.Search", Resource(culture, "Orders.PlatformTrendyolGo")), search.Name);
        var actions = (await browser.AccessibleNodesAsync("[data-product-action]:not([hidden])", ct)).Select(n => n.Name).ToList();
        Assert.Equal(
            [
                Format(culture, "PlatformMenu.TakeOffSaleLabel", "Ayran"),
                Format(culture, "PlatformMenu.PutOnSaleLabel", "Cola"),
                Format(culture, "PlatformMenu.TakeOffSaleLabel", "Mercimek Çorbası"),
                Format(culture, "PlatformMenu.TakeOffSaleLabel", "İçli Köfte")
            ],
            actions);
        // Label in name (WCAG 2.5.3): each name starts with the text the button shows.
        var visible = (await browser.EvaluateAsync<JsonElement>(
                "[...document.querySelectorAll('[data-product-action]:not([hidden])')].map(b => b.textContent.trim())", ct))
            .EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.All(actions.Zip(visible), pair => Assert.StartsWith(pair.Second, pair.First, StringComparison.Ordinal));

        // ---- Search: narrows rows and sections, and announces the count -------------------------------------------
        await browser.EvaluateAsync<bool>("(document.querySelector('#platformMenuSearch').focus(), true)", ct);
        await browser.InsertTextAsync(culture == "tr-TR" ? "içli" : "cola", ct);
        var expectedVisible = culture == "tr-TR" ? "p-icli" : "p-cola";
        var countText = Format(culture, "PlatformMenu.SearchCount", 1, 4);
        Assert.True(await browser.WaitForAsync(
                $"[...document.querySelectorAll('[data-menu-product]:not([hidden])')].map(r => r.dataset.productId).join() === '{expectedVisible}'",
                Wait, ct),
            $"{label}: search did not narrow the menu to {expectedVisible}.");
        Assert.Equal(
            culture == "tr-TR" ? [true, false] : [false, true],
            (await browser.EvaluateAsync<JsonElement>("[...document.querySelectorAll('[data-menu-section]')].map(s => s.hidden)", ct))
                .EnumerateArray().Select(e => e.GetBoolean()));
        Assert.True(await browser.WaitForAsync($"document.querySelector('[data-menu-announcer]').textContent === {Js(countText)}", Wait, ct),
            $"{label}: the search count was not announced.");
        await browser.PressSelectAllAsync(ct);
        await browser.PressKeyAsync("Backspace", shift: false, ct);
        Assert.True(await browser.WaitForAsync("document.querySelectorAll('[data-menu-product]:not([hidden])').length === 4", Wait, ct),
            $"{label}: clearing the search did not show every product again.");

        // ---- Show: one choice by keyboard narrows the rows to the products off sale, and announces the count -----------
        Assert.Equal(
            [
                Format(culture, "PlatformMenu.Filter.All", 4), Format(culture, "PlatformMenu.Filter.Passive", 1), Format(culture, "PlatformMenu.Filter.InProgress", 0),
                Format(culture, "PlatformMenu.Filter.Uncertain", 0), Format(culture, "PlatformMenu.Filter.Drifted", 0)
            ],
            await ChoiceLabelsAsync(browser, ct));
        // Nothing is followed yet: the requests' list is not shown (Figma Ö1-D1).
        Assert.True(await browser.EvaluateAsync<bool>("document.querySelector('[data-menu-requests]').hidden", ct),
            $"{label}: the requests' list shows with nothing followed.");
        await FocusAsync(browser, "#platformMenuFilter-all", ct);
        await browser.PressKeyAsync("ArrowDown", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
                "document.querySelector('#platformMenuFilter-passive').checked && [...document.querySelectorAll('[data-menu-product]:not([hidden])')].map(r => r.dataset.productId).join() === 'p-cola'",
                Wait, ct),
            $"{label}: Off sale did not narrow the menu to p-cola.");
        Assert.True(await browser.WaitForAsync($"document.querySelector('[data-menu-announcer]').textContent === {Js(Format(culture, "PlatformMenu.SearchCount", 1, 4))}", Wait, ct),
            $"{label}: the choice's count was not announced.");
        await browser.PressKeyAsync("ArrowDown", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
                "document.querySelector('#platformMenuFilter-in-progress').checked && !!document.querySelector('[data-menu-table]').hidden && !document.querySelector('[data-menu-no-matches]').hidden",
                Wait, ct),
            $"{label}: Request under way did not show that no product matches.");
        Assert.Equal(Resource(culture, "PlatformMenu.NoFilterMatches"),
            await browser.EvaluateAsync<string>("document.querySelector('[data-menu-no-matches]').textContent", ct));
        await FocusAsync(browser, "#platformMenuFilter-all", ct);
        await browser.EvaluateAsync<bool>("(document.querySelector('#platformMenuFilter-all').click(), true)", ct);
        Assert.True(await browser.WaitForAsync("document.querySelectorAll('[data-menu-product]:not([hidden])').length === 4 && !document.querySelector('[data-menu-table]').hidden", Wait, ct),
            $"{label}: All did not show every product again.");

        // ---- Take off sale: asks first, Escape sends nothing ---------------------------------------------------------
        const string ayranOff = "[data-product-id=\"p-ayran\"] [data-product-action=\"passive\"]";
        const string ayranOn = "[data-product-id=\"p-ayran\"] [data-product-action=\"active\"]";
        await FocusAsync(browser, ayranOff, ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync("window.__shown === 1", Wait, ct), $"{label}: Take off sale did not ask first.");
        var dialog = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const d = document.querySelector('[data-wasla-confirm-dialog]');
              return {
                title: d.querySelector('[data-wasla-confirm-title]').textContent,
                identity: d.querySelector('[data-wasla-confirm-identity]').textContent,
                hint: d.querySelector('[data-wasla-confirm-hint]').textContent,
                focusInside: d.contains(document.activeElement),
                focusOnCancel: document.activeElement === d.querySelector('[data-wasla-confirm-cancel]')
              };
            })()
            """, ct);
        Assert.Equal(Resource(culture, "PlatformMenu.ConfirmTakeOffTitle"), dialog.GetProperty("title").GetString());
        Assert.Contains("Ayran", dialog.GetProperty("identity").GetString());
        Assert.Equal(Format(culture, "PlatformMenu.FreeOptionWarning", "Sos"), dialog.GetProperty("hint").GetString());
        Assert.True(dialog.GetProperty("focusOnCancel").GetBoolean(), $"{label}: the dialog does not start on Cancel.");
        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.True(await browser.WaitForAsync("window.__hidden === 1 && !document.body.classList.contains('modal-open')", Wait, ct), $"{label}: Escape did not close the dialog.");
        Assert.True(await browser.WaitForAsync($"document.activeElement === document.querySelector({Js(ayranOff)})", Wait, ct), $"{label}: focus did not return to Take off sale.");
        Assert.Equal(0, menu.Writes);

        // Confirmed with the keyboard: one write, the read-back's status, the message and its announcement, and focus
        // on the row's remaining action.
        await browser.PressKeyAsync("Enter", shift: false, ct);
        await ConfirmByKeyboardAsync(browser, shownBefore: 1, label, ct);
        var verifiedOff = Resource(culture, "PlatformManagement.Command.VerifiedPassive");
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector('[data-product-id=\"p-ayran\"]').dataset.status === 'passive' && document.querySelector('[data-product-id=\"p-ayran\"] [data-product-message]').textContent === {Js(verifiedOff)}",
                Wait, ct),
            $"{label}: the row did not show the confirmed change. {host.ServerErrors}");
        Assert.Equal(Resource(culture, "PlatformMenu.Status.Passive"),
            await browser.EvaluateAsync<string>("document.querySelector('[data-product-id=\"p-ayran\"] [data-product-status-label]').textContent", ct));
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector('[data-menu-announcer]').textContent === {Js(Format(culture, "PlatformMenu.ProductAnnouncement", "Ayran", verifiedOff))}", Wait, ct),
            $"{label}: the change was not announced.");
        Assert.True(await browser.WaitForAsync($"document.activeElement === document.querySelector({Js(ayranOn)})", Wait, ct),
            $"{label}: focus did not move to Put on sale.");
        Assert.Equal(["p-ayran:Passive"], Writes(menu));
        // The choice's counts follow the row at once; the rows shown change only with the choice or the search.
        Assert.Equal(Format(culture, "PlatformMenu.Filter.Passive", 2), (await ChoiceLabelsAsync(browser, ct))[1]);

        // ---- Put on sale: sends at once ----------------------------------------------------------------------------
        await browser.PressKeyAsync("Enter", shift: false, ct);
        var verifiedOn = Resource(culture, "PlatformManagement.Command.VerifiedActive");
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector('[data-product-id=\"p-ayran\"]').dataset.status === 'active' && document.querySelector('[data-product-id=\"p-ayran\"] [data-product-message]').textContent === {Js(verifiedOn)}",
                Wait, ct),
            $"{label}: Put on sale did not show the confirmed change. {host.ServerErrors}");
        Assert.Equal(2, await browser.EvaluateAsync<int>("window.__shown", ct));
        Assert.True(await browser.WaitForAsync($"document.activeElement === document.querySelector({Js(ayranOff)})", Wait, ct),
            $"{label}: focus did not move back to Take off sale.");
        Assert.Equal(["p-ayran:Passive", "p-ayran:Active"], Writes(menu));

        // ---- Awaiting verification: the write times out and the read-back still shows the product on sale ----------------
        menu.OnWrite = (_, _, _) => Task.FromResult(PlatformCommandTestKit.TimedOut);
        const string soupOff = "[data-product-id=\"p-soup\"] [data-product-action=\"passive\"]";
        await FocusAsync(browser, soupOff, ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        await ConfirmByKeyboardAsync(browser, shownBefore: 2, label, ct);
        var awaiting = Resource(culture, "PlatformManagement.Command.AwaitingVerification");
        var awaitingBadge = Resource(culture, "PlatformManagement.Command.Badge.AwaitingVerification");
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector('[data-product-id=\"p-soup\"] [data-product-message]').textContent === {Js(awaiting)}"
                + $" && document.querySelector('[data-product-id=\"p-soup\"] [data-command-badge=\"AwaitingVerification\"]')?.textContent === {Js(awaitingBadge)}",
                Wait, ct),
            $"{label}: awaiting verification was not shown. {host.ServerErrors}");
        Assert.Equal(Format(culture, "PlatformMenu.Filter.InProgress", 1), (await ChoiceLabelsAsync(browser, ct))[2]);
        // The request joins the requests' list, which stays closed and counts it.
        var followed = await RequestsAsync(browser, ct);
        Assert.False(followed.GetProperty("hidden").GetBoolean(), $"{label}: the requests' list did not show the request.");
        Assert.False(followed.GetProperty("open").GetBoolean(), $"{label}: the requests' list opened by itself.");
        Assert.Equal(Format(culture, "PlatformMenu.Requests.Count", 1), followed.GetProperty("count").GetString());
        Assert.Equal(["p-soup"], followed.GetProperty("products").EnumerateArray().Select(p => p.GetString()));
        Assert.StartsWith(awaitingBadge, followed.GetProperty("states")[0].GetString());
        // By keyboard: Enter opens the list, Tab reaches the request, Enter takes focus to the product's row, in view.
        await FocusAsync(browser, ".wasla-menu__requests-summary", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync("document.querySelector('[data-menu-requests]').open", Wait, ct), $"{label}: Enter did not open the requests' list.");
        await browser.PressKeyAsync("Tab", shift: false, ct);
        Assert.True(await browser.EvaluateAsync<bool>("document.activeElement.hasAttribute('data-request-link')", ct), $"{label}: Tab did not reach the request.");
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
                "(e => e.getAttribute('data-product-id') === 'p-soup' && e.getBoundingClientRect().top >= 0 && e.getBoundingClientRect().top < innerHeight)(document.activeElement)",
                Wait, ct),
            $"{label}: the request's link did not take focus to its row in view.");
        Assert.Equal(["p-ayran:Passive", "p-ayran:Active", "p-soup:Passive"], Writes(menu));
        // The status is still the one the platform last showed, never the request.
        Assert.Equal("active", await browser.EvaluateAsync<string>("document.querySelector('[data-product-id=\"p-soup\"]').dataset.status", ct));
        Assert.StartsWith(Resource(culture, "PlatformMenu.Request.Passive").Split('{')[0],
            await browser.EvaluateAsync<string>("document.querySelector('[data-product-id=\"p-soup\"] [data-command-request]').textContent", ct));
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector('[data-menu-announcer]').textContent === {Js(Format(culture, "PlatformMenu.ProductAnnouncement", "Mercimek Çorbası", awaiting))}", Wait, ct),
            $"{label}: awaiting verification was not announced.");
        // Both of the product's actions wait, described by the row's message; another product's do not.
        var soupActions = await SoupActionsAsync(browser, ct);
        Assert.All(soupActions, a =>
        {
            Assert.True(a.Disabled, $"{label}: an action of the product under way is not disabled.");
            Assert.Equal(awaiting, a.DescribedBy);
        });
        Assert.False(await browser.EvaluateAsync<bool>("document.querySelector('[data-product-id=\"p-icli\"] [data-product-action=\"passive\"]').getAttribute('aria-disabled') === 'true'", ct),
            $"{label}: another product's action is disabled.");
        // The disabled action does nothing: no confirmation, no second write.
        await FocusAsync(browser, soupOff, ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.False(await browser.WaitForAsync("window.__shown === 4", TimeSpan.FromSeconds(1), ct), $"{label}: a disabled action asked to confirm.");
        Assert.Equal(["p-ayran:Passive", "p-ayran:Active", "p-soup:Passive"], Writes(menu));

        // ---- Result uncertain: no Worker read it, so once its next read is overdue the row says so by itself ----------
        var reads = menu.Reads;
        await OverdueAsWithoutAWorkerAsync(host, "p-soup", ct);
        var uncertain = Resource(culture, "PlatformManagement.Command.ResultUncertain");
        var badge = Resource(culture, "PlatformManagement.Command.Badge.ResultUncertain");
        // Short in the row, beside its badge; the full message stays with the row for its details, and is announced.
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector('[data-product-id=\"p-soup\"] [data-product-message]').textContent === {Js(Resource(culture, "PlatformMenu.UncertainShort"))}"
                + $" && document.querySelector('[data-product-id=\"p-soup\"] [data-product-message]').getAttribute('data-full-message') === {Js(uncertain)}"
                + $" && document.querySelector('[data-product-id=\"p-soup\"] [data-command-badge=\"ResultUncertain\"]')?.textContent === {Js(badge)}",
                Wait, ct),
            $"{label}: the uncertain result was not shown. {host.ServerErrors}");
        Assert.Equal("active", await browser.EvaluateAsync<string>("document.querySelector('[data-product-id=\"p-soup\"]').dataset.status", ct));
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector('[data-menu-announcer]').textContent === {Js(Format(culture, "PlatformMenu.ProductAnnouncement", "Mercimek Çorbası", uncertain))}", Wait, ct),
            $"{label}: the uncertain result was not announced.");
        Assert.All(await SoupActionsAsync(browser, ct), a => Assert.False(a.Disabled, $"{label}: an action stayed disabled after the result."));
        Assert.Equal(reads, menu.Reads);
        Assert.Equal(["p-ayran:Passive", "p-ayran:Active", "p-soup:Passive"], Writes(menu));
        // Separate from awaiting verification: its own choice, its own line in the requests' list, which still counts it,
        // and Read again beside the row's action.
        Assert.Equal(
            [Format(culture, "PlatformMenu.Filter.InProgress", 0), Format(culture, "PlatformMenu.Filter.Uncertain", 1)],
            (await ChoiceLabelsAsync(browser, ct)).Skip(2).Take(2));
        followed = await RequestsAsync(browser, ct);
        Assert.Equal(Format(culture, "PlatformMenu.Requests.Count", 1), followed.GetProperty("count").GetString());
        Assert.StartsWith(badge, followed.GetProperty("states")[0].GetString());
        const string soupReread = "[data-product-id=\"p-soup\"] [data-product-reread]";
        Assert.False(await browser.EvaluateAsync<bool>($"document.querySelector({Js(soupReread)}).hidden", ct),
            $"{label}: Read again is not offered after the uncertain result.");
        var reread = Assert.Single(await browser.AccessibleNodesAsync(soupReread, ct));
        Assert.Equal(Format(culture, "PlatformMenu.RereadLabel", "Mercimek Çorbası"), reread.Name);
        Assert.True(await browser.EvaluateAsync<bool>(
                "[...document.querySelectorAll('[data-product-reread]')].filter(a => !a.hidden).length === 1", ct),
            $"{label}: Read again is offered on a row without an uncertain result.");
        Assert.True(await browser.EvaluateAsync<bool>(
                $"(() => {{ {TenantDarkModeBrowserTests.Library} const m = document.querySelector('[data-product-id=\"p-soup\"] [data-product-message]'); return ratio(parse(getComputedStyle(m).color), behind(m)) >= 4.5; }})()", ct),
            $"{label}: the uncertain message has too little contrast.");

        // ---- Read again, by keyboard: one menu read from the platform, no write; the result stays uncertain, and the
        // page's context comes back: the search, the choice, the product looked at and the focus on Read again --------
        await browser.EvaluateAsync<bool>("(document.querySelector('#platformMenuSearch').focus(), true)", ct);
        await browser.InsertTextAsync("mercimek", ct);
        await browser.EvaluateAsync<bool>("(document.querySelector('#platformMenuFilter-uncertain').click(), true)", ct);
        await browser.EvaluateAsync<bool>("""
            (() => {
              const select = document.querySelector('[data-menu-category]');
              select.value = 'Çorbalar';
              select.dispatchEvent(new Event('change', { bubbles: true }));
              document.querySelector('[data-section-title="Soğuk İçecekler"] [data-section-toggle]').click();
              return true;
            })()
            """, ct);
        Assert.True(await browser.WaitForAsync(
                "[...document.querySelectorAll('[data-menu-product]:not([hidden])')].map(r => r.dataset.productId).join() === 'p-soup'", Wait, ct),
            $"{label}: the search and the choice did not narrow the menu to p-soup.");
        await FocusAsync(browser, soupReread, ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
                $"location.search === '?refresh=true' && document.readyState === 'complete' && !!document.querySelector('[data-product-id=\"p-soup\"] [data-command-badge=\"ResultUncertain\"]')",
                Wait, ct),
            $"{label}: Read again did not read the menu again. {host.ServerErrors}");
        Assert.Equal(reads + 1, menu.Reads);
        Assert.Equal(["p-ayran:Passive", "p-ayran:Active", "p-soup:Passive"], Writes(menu));
        Assert.Equal(Format(culture, "PlatformMenu.Requests.Count", 1), (await RequestsAsync(browser, ct)).GetProperty("count").GetString());
        var context = await browser.EvaluateAsync<JsonElement>("""
            (() => ({
              search: document.querySelector('#platformMenuSearch').value,
              choice: document.querySelector('[data-menu-filter]:checked').value,
              shown: [...document.querySelectorAll('[data-menu-product]:not([hidden])')].map(r => r.dataset.productId).join(),
              selected: document.querySelector('[data-menu-product][aria-current="true"]')?.dataset.productId || '',
              category: document.querySelector('[data-menu-category]').value,
              open: [...document.querySelectorAll('[data-section-toggle]')].map(b => b.getAttribute('aria-expanded')).join(),
              details: document.querySelector('[data-detail-name]').textContent,
              focus: (e => e.hasAttribute('data-product-reread') ? e.closest('[data-menu-product]').dataset.productId : e.outerHTML.slice(0, 80))(document.activeElement)
            }))()
            """, ct);
        Assert.Equal("mercimek", context.GetProperty("search").GetString());
        Assert.Equal("uncertain", context.GetProperty("choice").GetString());
        Assert.Equal("Çorbalar", context.GetProperty("category").GetString());
        Assert.Equal("false,true", context.GetProperty("open").GetString());
        Assert.Equal("p-soup", context.GetProperty("shown").GetString());
        Assert.Equal("p-soup", context.GetProperty("selected").GetString());
        Assert.Equal("Mercimek Çorbası", context.GetProperty("details").GetString());
        Assert.Equal("p-soup", context.GetProperty("focus").GetString());

        // ---- Opened again from the entry page's link: the provider's status beside the stored request's badge --------
        await browser.NavigateAsync(new Uri(host.BaseAddress, "/platform-management"), ct);
        var menuLink = $"a[data-menu-link][href={Js(path)}]";
        var entryLoaded = await browser.WaitForAsync(
            $"document.readyState === 'complete' && !!document.querySelector({Js(menuLink)}) && !!document.querySelector('[data-branch-status]')", Wait, ct);
        // Only when the wait fails: what the page showed, so the message says which of the two was missing.
        var entryState = entryLoaded ? null : await EntryPageStateAsync(browser, menuLink, ct);
        Assert.True(entryLoaded, $"{label}: the entry page has no link to the menu, or its branch card did not load. {host.ServerErrors} {entryState}");
        var link = Assert.Single(await browser.AccessibleNodesAsync(menuLink, ct));
        Assert.Equal(Format(culture, "PlatformMenu.OpenLinkLabel", Resource(culture, "Orders.PlatformTrendyolGo")), link.Name);
        Assert.StartsWith(Resource(culture, "PlatformMenu.OpenLink"), link.Name, StringComparison.Ordinal);
        await FocusAsync(browser, menuLink, ct);
        // A branch card that is read again while the link has focus leaves the focus there.
        await browser.EvaluateAsync<bool>(
            "(window.__card = document.querySelector('[data-branch-status]'), document.querySelector('[data-branch-action=\"refresh\"]').click(), true)", ct);
        Assert.True(await browser.WaitForAsync("!window.__card.isConnected && !!document.querySelector('[data-branch-status]')", Wait, ct),
            $"{label}: the branch card was not read again. {host.ServerErrors}");
        Assert.True(await browser.EvaluateAsync<bool>($"document.activeElement === document.querySelector({Js(menuLink)})", ct),
            $"{label}: the branch card's read took the focus from the menu link.");
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
                $"location.pathname === {Js(path)} && document.readyState === 'complete' && !!window.waslaPlatformMenuOptions", Wait, ct),
            $"{label}: the link did not open the menu. {host.ServerErrors}");
        var reloaded = await browser.EvaluateAsync<JsonElement>("""
            (() => ({
              soupStatus: document.querySelector('[data-product-id="p-soup"]').dataset.status,
              soupBadge: document.querySelector('[data-product-id="p-soup"] [data-command-badge]')?.dataset.commandBadge || null,
              badges: document.querySelectorAll('[data-command-badge]').length
            }))()
            """, ct);
        Assert.Equal("active", reloaded.GetProperty("soupStatus").GetString());
        Assert.Equal("ResultUncertain", reloaded.GetProperty("soupBadge").GetString());
        Assert.Equal(1, reloaded.GetProperty("badges").GetInt32());
        Assert.Equal(3, menu.Writes);
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task AProductAwaitingVerification_IsFollowedAgainAfterAReload_AndUpdatedInPlaceWhenTheWorkerVerifies()
    {
        var ct = TestContext.Current.CancellationToken;
        var menu = Menu();
        menu.OnWrite = (_, _, _) => Task.FromResult(PlatformCommandTestKit.TimedOut);
        await using var host = await TenantVisualWebHost.StartAsync(
            configuration: new Dictionary<string, string?>
            {
                ["Wasla:PlatformManagement:Enabled"] = "true",
                ["Wasla:PlatformManagement:TenantIds:0"] = TenantVisualWebHost.TenantId.ToString()
            },
            configureServices: services =>
            {
                // Trendyol GO's branch client only: these tests follow the Trendyol GO card and menu, and the Mock
                // Yemeksepeti branch client (WAS-334) would add a second card to the entry page.
                services.RemoveAll<IPlatformStoreClient>();
                services.AddSingleton<IPlatformStoreClient, Wasla.Integrations.Platform.Mock.MockTrendyolYemekStoreClient>();
                services.RemoveAll<IPlatformMenuClient>();
                services.AddSingleton<IPlatformMenuClient>(menu);
            });
        var path = $"/platform-management/connections/{await ConnectionIdAsync(host, ct):D}/menu";
        await using var browser = await OpenAsync(host, path, "tr-TR", 1280, "light", ct);
        const string soupOff = "[data-product-id=\"p-soup\"] [data-product-action=\"passive\"]";
        await FocusAsync(browser, soupOff, ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        await ConfirmByKeyboardAsync(browser, shownBefore: 0, "tr-TR", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-product-id=\"p-soup\"] [data-command-badge=\"AwaitingVerification\"]')", Wait, ct),
            $"Awaiting verification was not shown. {host.ServerErrors}");

        // A reload follows the command under way again: the row says so and both actions wait.
        await browser.NavigateAsync(new Uri(host.BaseAddress, path), ct);
        Assert.True(await browser.WaitForAsync("document.readyState === 'complete' && !!window.waslaPlatformMenuOptions", Wait, ct),
            $"The menu did not load again. {host.ServerErrors}");
        var awaiting = Resource("tr-TR", "PlatformManagement.Command.AwaitingVerification");
        Assert.Equal("true", await browser.EvaluateAsync<string>("document.querySelector('[data-product-id=\"p-soup\"]').dataset.inProgress", ct));
        Assert.Equal(awaiting, await browser.EvaluateAsync<string>("document.querySelector('[data-product-id=\"p-soup\"] [data-product-message]').textContent", ct));
        Assert.All(await SoupActionsAsync(browser, ct), a => Assert.True(a.Disabled, "An action of the product under way is not disabled after the reload."));
        Assert.True(await browser.WaitForAsync("window.__checks >= 1", Wait, ct), $"The reloaded page did not check the command. {host.ServerErrors}");
        var reads = menu.Reads;

        // The operator looks at it: Awaiting verification chosen, its details opened. The requests being followed count it.
        await browser.EvaluateAsync<bool>("(document.querySelector('#platformMenuFilter-in-progress').click(), true)", ct);
        await browser.EvaluateAsync<bool>("(document.querySelector('[data-product-id=\"p-soup\"] [data-product-open]').click(), true)", ct);
        Assert.True(await browser.WaitForAsync(
                "[...document.querySelectorAll('[data-menu-product]:not([hidden])')].map(r => r.dataset.productId).join() === 'p-soup'"
                + " && document.querySelector('[data-detail-name]').textContent === 'Mercimek Çorbası'",
                Wait, ct),
            "Awaiting verification did not narrow the menu to p-soup, or its details did not open.");
        Assert.Equal(Format("tr-TR", "PlatformMenu.Requests.Count", 1), (await RequestsAsync(browser, ct)).GetProperty("count").GetString());

        // The Worker's verification read shows the product off sale; the page is not reloaded.
        menu.AddProduct(Store, "p-soup", PlatformSaleStatus.Passive);
        await VerifyAsTheWorkerAsync(host, "p-soup", PlatformTargetStatus.Passive, ct);
        var verified = Resource("tr-TR", "PlatformManagement.Command.VerifiedPassive");
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector('[data-product-id=\"p-soup\"]').dataset.status === 'passive' && document.querySelector('[data-product-id=\"p-soup\"] [data-product-message]').textContent === {Js(verified)}",
                Wait, ct),
            $"The row did not update itself to the verified change. {host.ServerErrors}");
        Assert.Equal(Resource("tr-TR", "PlatformMenu.Status.Passive"),
            await browser.EvaluateAsync<string>("document.querySelector('[data-product-id=\"p-soup\"] [data-product-status-label]').textContent", ct));
        Assert.Equal(0, await browser.EvaluateAsync<int>("document.querySelectorAll('[data-product-id=\"p-soup\"] [data-command-badge]').length", ct));
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector('[data-menu-announcer]').textContent === {Js(Format("tr-TR", "PlatformMenu.ProductAnnouncement", "Mercimek Çorbası", verified))}", Wait, ct),
            "The verified change was not announced.");
        Assert.All(await SoupActionsAsync(browser, ct), a => Assert.False(a.Disabled, "An action stayed disabled after the result."));
        Assert.Equal("false", await browser.EvaluateAsync<string>("String(document.querySelector('[data-product-id=\"p-soup\"] [data-product-action=\"active\"]').hidden)", ct));
        Assert.Equal(reads, menu.Reads);
        Assert.Equal(["p-soup:Passive"], Writes(menu));

        // Verified: the count drops to none, the request stays listed with its result, and the row the operator looks at
        // stays in view with its details, though Awaiting verification no longer matches it.
        var afterVerify = await RequestsAsync(browser, ct);
        Assert.Equal(Format("tr-TR", "PlatformMenu.Requests.Count", 0), afterVerify.GetProperty("count").GetString());
        Assert.Equal(["p-soup"], afterVerify.GetProperty("products").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(verified, afterVerify.GetProperty("states")[0].GetString());
        Assert.Equal(Format("tr-TR", "PlatformMenu.Filter.InProgress", 0), (await ChoiceLabelsAsync(browser, ct))[2]);
        var kept = await browser.EvaluateAsync<JsonElement>("""
            (() => ({
              shown: [...document.querySelectorAll('[data-menu-product]:not([hidden])')].map(r => r.dataset.productId).join(),
              details: document.querySelector('[data-detail-name]').textContent,
              detailStatus: document.querySelector('[data-detail-status-label]').textContent,
              detailMessage: document.querySelector('[data-detail-message]').textContent
            }))()
            """, ct);
        Assert.Equal("p-soup", kept.GetProperty("shown").GetString());
        Assert.Equal("Mercimek Çorbası", kept.GetProperty("details").GetString());
        Assert.Equal(Resource("tr-TR", "PlatformMenu.Status.Passive"), kept.GetProperty("detailStatus").GetString());
        Assert.Equal(verified, kept.GetProperty("detailMessage").GetString());
        // Only a change of the choice applies it again: then the product no longer matches.
        await browser.EvaluateAsync<bool>("(document.querySelector('#platformMenuFilter-all').click(), document.querySelector('#platformMenuFilter-in-progress').click(), true)", ct);
        Assert.True(await browser.WaitForAsync(
                "document.querySelectorAll('[data-menu-product]:not([hidden])').length === 0 && !document.querySelector('[data-menu-no-matches]').hidden", Wait, ct),
            "Changing the choice did not apply it again.");

        // Once the result is final the page stops checking.
        var checks = await browser.EvaluateAsync<int>("window.__checks", ct);
        Assert.False(await browser.WaitForAsync($"window.__checks > {checks}", TimeSpan.FromSeconds(7), ct), "The page kept checking after the result.");
        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// WAS-280: the Worker's verification commits between the two reads of one check, forced here by
    /// <see cref="WriteBetweenTheCheckReads"/>. That check may show the product off sale while its command still awaits
    /// verification, but it never ends the following with the product still on sale: the next check shows the result and
    /// ends it.
    /// </summary>
    [Fact]
    public async Task TheWorkersVerification_CommittedBetweenTheTwoReadsOfACheck_DoesNotLeaveTheRowOnTheOldStatus()
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, menu, browser) = await StartAwaitingSoupAsync("tr-TR", 1280, extraScript: null, ct);
        await using var _h = host;
        await using var _b = browser;
        var statusPath = await browser.EvaluateAsync<string>("window.waslaPlatformMenuOptions.statusUrl", ct);
        const string Soup = "document.querySelector('[data-product-id=\"p-soup\"]')";

        // The page's next check meets the Worker's verification between its two reads. The check after it waits at the
        // server, so the row keeps what that check answered until the test lets the next one go on.
        var between = new WriteBetweenTheCheckReads(async () =>
        {
            menu.AddProduct(Store, "p-soup", PlatformSaleStatus.Passive);
            await VerifyAsTheWorkerAsync(host, "p-soup", PlatformTargetStatus.Passive, CancellationToken.None);
        });
        host.InterceptTenantDatabase(between);
        between.Arm();
        await between.Ran.Task.WaitAsync(Wait, ct);
        var next = host.HoldNextRequest("GET", statusPath);
        Assert.True(await browser.WaitForAsync($"{Soup}.dataset.status === 'passive' || {Soup}.dataset.inProgress !== 'true'", Wait, ct),
            $"The row did not take the answer of the check that met the verification. {host.ServerErrors}");

        // That check shows the product off sale, still awaiting verification, and keeps following.
        var met = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const row = {{Soup}};
              return {
                inProgress: row.dataset.inProgress === 'true',
                status: row.dataset.status,
                message: row.querySelector('[data-product-message]').textContent,
                badges: [...row.querySelectorAll('[data-command-badge]')].map(b => b.getAttribute('data-command-badge'))
              };
            })()
            """, ct);
        Assert.True(met.GetProperty("inProgress").GetBoolean(), $"The check that met the verification ended the following: {met}");
        Assert.Equal("passive", met.GetProperty("status").GetString());
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Command.AwaitingVerification"), met.GetProperty("message").GetString());
        Assert.Equal(["AwaitingVerification"], met.GetProperty("badges").EnumerateArray().Select(b => b.GetString()!).ToArray());
        Assert.All(await SoupActionsAsync(browser, ct), a => Assert.True(a.Disabled, "An action opened before the result."));

        // The next check reads the result: the row shows it and the page ends the following.
        await next.Reached.WaitAsync(Wait, ct);
        next.Release();
        var verified = Resource("tr-TR", "PlatformManagement.Command.VerifiedPassive");
        Assert.True(await browser.WaitForAsync(
                $"{Soup}.dataset.status === 'passive' && {Soup}.dataset.inProgress !== 'true' && {Soup}.querySelector('[data-product-message]').textContent === {Js(verified)}",
                Wait, ct),
            $"The row did not show the verified change with the command finished. {host.ServerErrors}");
        Assert.Equal(0, await browser.EvaluateAsync<int>($"{Soup}.querySelectorAll('[data-command-badge]').length", ct));
        Assert.All(await SoupActionsAsync(browser, ct), a => Assert.False(a.Disabled, "An action stayed disabled after the result."));
        var checks = await browser.EvaluateAsync<int>("window.__checks", ct);
        Assert.False(await browser.WaitForAsync($"window.__checks > {checks}", TimeSpan.FromSeconds(7), ct), "The page kept checking after the result.");
        Assert.Equal(["p-soup:Passive"], Writes(menu));
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task BackInTheTab_AfterTheFollowingRanOutWhileHidden_TheRowReadsWaslaAgain_AndShowsTheResult()
    {
        var ct = TestContext.Current.CancellationToken;
        var menu = Menu();
        menu.OnWrite = (_, _, _) => Task.FromResult(PlatformCommandTestKit.TimedOut);
        await using var host = await TenantVisualWebHost.StartAsync(
            configuration: new Dictionary<string, string?>
            {
                ["Wasla:PlatformManagement:Enabled"] = "true",
                ["Wasla:PlatformManagement:TenantIds:0"] = TenantVisualWebHost.TenantId.ToString()
            },
            configureServices: services =>
            {
                // Trendyol GO's branch client only: these tests follow the Trendyol GO card and menu, and the Mock
                // Yemeksepeti branch client (WAS-334) would add a second card to the entry page.
                services.RemoveAll<IPlatformStoreClient>();
                services.AddSingleton<IPlatformStoreClient, Wasla.Integrations.Platform.Mock.MockTrendyolYemekStoreClient>();
                services.RemoveAll<IPlatformMenuClient>();
                services.AddSingleton<IPlatformMenuClient>(menu);
            });
        var path = $"/platform-management/connections/{await ConnectionIdAsync(host, ct):D}/menu";
        await using var browser = await OpenAsync(host, path, "tr-TR", 1280, "light", ct, ShortFollowing);
        const string soupOff = "[data-product-id=\"p-soup\"] [data-product-action=\"passive\"]";
        await FocusAsync(browser, soupOff, ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        await ConfirmByKeyboardAsync(browser, shownBefore: 0, "tr-TR", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-product-id=\"p-soup\"] [data-command-badge=\"AwaitingVerification\"]')", Wait, ct),
            $"Awaiting verification was not shown. {host.ServerErrors}");

        // The tab is hidden: nothing is checked, and the following runs out (1.5 s here) at its first due check. A check
        // that started before the tab was hidden finishes first, so it reads the command before it became overdue.
        await SetTabHiddenAsync(browser, hidden: true, ct);
        await WaitChecksSettledAsync(browser, ct);
        var checks = await browser.EvaluateAsync<int>("window.__checks", ct);

        // Meanwhile no Worker reads the command, so its next read becomes overdue.
        await OverdueAsWithoutAWorkerAsync(host, "p-soup", ct);
        Assert.False(await browser.WaitForAsync($"window.__checks > {checks}", TimeSpan.FromSeconds(7), ct), "A hidden tab checked the command.");
        Assert.Equal(1, await browser.EvaluateAsync<int>("document.querySelectorAll('[data-product-id=\"p-soup\"] [data-command-badge=\"AwaitingVerification\"]').length", ct));
        Assert.All(await SoupActionsAsync(browser, ct), a => Assert.True(a.Disabled, "An action of the product under way is not disabled while hidden."));
        var reads = menu.Reads;

        // Back in the tab: the row reads Wasla at once and shows the result, without a reload or a provider read.
        await SetTabHiddenAsync(browser, hidden: false, ct);
        var uncertain = Resource("tr-TR", "PlatformManagement.Command.ResultUncertain");
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector('[data-product-id=\"p-soup\"] [data-product-message]').getAttribute('data-full-message') === {Js(uncertain)}"
                + " && !!document.querySelector('[data-product-id=\"p-soup\"] [data-command-badge=\"ResultUncertain\"]')",
                Wait, ct),
            $"The row did not read Wasla again when the tab came back. {host.ServerErrors}");
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector('[data-menu-announcer]').textContent === {Js(Format("tr-TR", "PlatformMenu.ProductAnnouncement", "Mercimek Çorbası", uncertain))}", Wait, ct),
            "The uncertain result was not announced.");
        Assert.All(await SoupActionsAsync(browser, ct), a => Assert.False(a.Disabled, "An action stayed disabled after the result."));
        Assert.Equal(checks + 1, await browser.EvaluateAsync<int>("window.__checks", ct));
        Assert.Equal(reads, menu.Reads);
        Assert.Equal(["p-soup:Passive"], Writes(menu));
        Assert.Null(host.ServerErrors);
    }

    // ---- WAS-280 night checks: network outage, tab return, Arabic phone and keyboard ---------------------------------

    [Fact]
    public async Task NetworkOutage_WhileAwaitingVerification_TheRowShowsTheResultByItselfOnceTheNetworkIsBack()
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, menu, browser) = await StartAwaitingSoupAsync("tr-TR", 1280, extraScript: null, ct);
        await using var _h = host;
        await using var _b = browser;

        await browser.SetOfflineAsync(true, ct);
        await WaitChecksSettledAsync(browser, ct);
        var checks = await browser.EvaluateAsync<int>("window.__checks", ct);
        Assert.True(await browser.WaitForAsync($"window.__checks > {checks} && window.__checksDone === window.__checks", Wait, ct),
            "No check was tried while offline.");
        menu.AddProduct(Store, "p-soup", PlatformSaleStatus.Passive);
        await VerifyAsTheWorkerAsync(host, "p-soup", PlatformTargetStatus.Passive, ct);
        Assert.All(await SoupActionsAsync(browser, ct), a => Assert.True(a.Disabled, "An action opened while offline."));

        await browser.SetOfflineAsync(false, ct);
        var verified = Resource("tr-TR", "PlatformManagement.Command.VerifiedPassive");
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector('[data-product-id=\"p-soup\"]').dataset.status === 'passive' && document.querySelector('[data-product-id=\"p-soup\"] [data-product-message]').textContent === {Js(verified)}",
                Wait, ct),
            $"The row did not show the result once the network was back. {host.ServerErrors}");
        Assert.All(await SoupActionsAsync(browser, ct), a => Assert.False(a.Disabled, "An action stayed disabled after the result."));
        var after = await browser.EvaluateAsync<int>("window.__checks", ct);
        Assert.False(await browser.WaitForAsync($"window.__checks > {after}", TimeSpan.FromSeconds(7), ct), "The page kept checking after the result.");
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task NetworkOutage_LongerThanTheFollowing_TheRowReadsWaslaAgainWhenTheNetworkIsBack()
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, menu, browser) = await StartAwaitingSoupAsync("tr-TR", 1280, ShortFollowing, ct);
        await using var _h = host;
        await using var _b = browser;

        // Offline past the following's limit (1.5 s here, ten minutes on a real page): the following ends at its next due
        // check, which fails. Then the Worker verifies the command.
        var reads = menu.Reads;
        await browser.SetOfflineAsync(true, ct);
        await WaitFollowingStoppedAsync(browser, ct);
        menu.AddProduct(Store, "p-soup", PlatformSaleStatus.Passive);
        await VerifyAsTheWorkerAsync(host, "p-soup", PlatformTargetStatus.Passive, ct);
        Assert.All(await SoupActionsAsync(browser, ct), a => Assert.True(a.Disabled, "An action opened while offline."));

        // Back online, tab visible all along: the row should read Wasla again and show the result without a reload.
        await browser.SetOfflineAsync(false, ct);
        var verified = Resource("tr-TR", "PlatformManagement.Command.VerifiedPassive");
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector('[data-product-id=\"p-soup\"]').dataset.status === 'passive' && document.querySelector('[data-product-id=\"p-soup\"] [data-product-message]').textContent === {Js(verified)}",
                Wait, ct),
            $"After the network came back the row still showed the command under way (no reload). {host.ServerErrors}");
        Assert.All(await SoupActionsAsync(browser, ct), a => Assert.False(a.Disabled, "An action stayed disabled after the result."));
        var after = await browser.EvaluateAsync<int>("window.__checks", ct);
        Assert.False(await browser.WaitForAsync($"window.__checks > {after}", TimeSpan.FromSeconds(7), ct), "The page kept checking after the result.");
        Assert.Equal(reads, menu.Reads);
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task TabReturn_TheRowsResultIsAnnouncedOnce_AndTheChecksStop()
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, menu, browser) = await StartAwaitingSoupAsync("tr-TR", 1280, extraScript: null, ct);
        await using var _h = host;
        await using var _b = browser;
        await RecordMenuAnnouncementsAsync(browser, ct);

        await SetTabHiddenAsync(browser, hidden: true, ct);
        await WaitChecksSettledAsync(browser, ct);
        var checks = await browser.EvaluateAsync<int>("window.__checks", ct);
        menu.AddProduct(Store, "p-soup", PlatformSaleStatus.Passive);
        await VerifyAsTheWorkerAsync(host, "p-soup", PlatformTargetStatus.Passive, ct);
        Assert.False(await browser.WaitForAsync($"window.__checks > {checks}", TimeSpan.FromSeconds(7), ct), "A hidden tab checked the command.");

        await SetTabHiddenAsync(browser, hidden: false, ct);
        var verified = Resource("tr-TR", "PlatformManagement.Command.VerifiedPassive");
        var announcement = Format("tr-TR", "PlatformMenu.ProductAnnouncement", "Mercimek Çorbası", verified);
        Assert.True(await browser.WaitForAsync($"document.querySelector('[data-menu-announcer]').textContent === {Js(announcement)}", Wait, ct),
            $"The result was not announced. {host.ServerErrors}");
        Assert.False(await browser.WaitForAsync($"window.__checks > {checks + 1}", TimeSpan.FromSeconds(7), ct), "The page kept checking after the result.");
        Assert.Equal(checks + 1, await browser.EvaluateAsync<int>("window.__checks", ct));
        Assert.Equal(1, await browser.EvaluateAsync<int>($"window.__said.filter(t => t === {Js(announcement)}).length", ct));
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task Arabic_AtPhoneWidth_APendingProductSendsNothingByKeyboard_AndOtherProductsStayUsable()
    {
        var ct = TestContext.Current.CancellationToken;
        var menu = Menu();
        menu.OnWrite = (_, _, _) => Task.FromResult(PlatformCommandTestKit.TimedOut);
        await using var host = await StartHostAsync(menu, ct);
        var path = $"/platform-management/connections/{await ConnectionIdAsync(host, ct):D}/menu";
        await using var browser = await OpenAsync(host, path, "ar-SA", 390, "dark", ct);

        // Put on sale sends at once: Cola's write times out and its read-back still shows it off sale.
        const string colaOn = "[data-product-id=\"p-cola\"] [data-product-action=\"active\"]";
        await FocusAsync(browser, colaOn, ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        var awaiting = Resource("ar-SA", "PlatformManagement.Command.AwaitingVerification");
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector('[data-product-id=\"p-cola\"] [data-product-message]').textContent === {Js(awaiting)}", Wait, ct),
            $"Awaiting verification was not shown. {host.ServerErrors}");
        var layout = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const width = document.documentElement.clientWidth;
              const message = document.querySelector('[data-product-id="p-cola"] [data-product-message]').getBoundingClientRect();
              return {
                dir: document.documentElement.getAttribute('dir'),
                overflow: document.documentElement.scrollWidth > width,
                messageInside: message.left >= 0 && message.right <= width && message.width > 0
              };
            })()
            """, ct);
        Assert.Equal("rtl", layout.GetProperty("dir").GetString());
        Assert.False(layout.GetProperty("overflow").GetBoolean(), "The page scrolls sideways while awaiting verification.");
        Assert.True(layout.GetProperty("messageInside").GetBoolean(), "The awaiting message runs off the screen.");

        // Enter and Space on Cola's disabled Put on sale send nothing.
        await FocusAsync(browser, colaOn, ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        await browser.PressKeyAsync(" ", shift: false, ct);
        await Task.Delay(1500, ct);
        Assert.Equal(["p-cola:Active"], Writes(menu));

        // Another product works by keyboard meanwhile; once its press is done, Cola's actions are still disabled.
        menu.OnWrite = null;
        const string icliOff = "[data-product-id=\"p-icli\"] [data-product-action=\"passive\"]";
        await FocusAsync(browser, icliOff, ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        await ConfirmByKeyboardAsync(browser, shownBefore: 0, "ar-SA", ct);
        var verifiedOff = Resource("ar-SA", "PlatformManagement.Command.VerifiedPassive");
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector('[data-product-id=\"p-icli\"]').dataset.status === 'passive' && document.querySelector('[data-product-id=\"p-icli\"] [data-product-message]').textContent === {Js(verifiedOff)}",
                Wait, ct),
            $"Another product could not be changed while Cola was awaiting verification. {host.ServerErrors}");
        Assert.Equal(["p-cola:Active", "p-icli:Passive"], Writes(menu));
        Assert.Equal("true", await browser.EvaluateAsync<string>($"document.querySelector({Js(colaOn)}).getAttribute('aria-disabled')", ct));
        Assert.Equal("true", await browser.EvaluateAsync<string>("document.querySelector('[data-product-id=\"p-cola\"]').dataset.inProgress", ct));
        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// Figma Ö1-D1: a product's details, beside the list on a wide screen and as a sheet from the bottom on a phone. Opened
    /// from the product's name by keyboard, they say what the row says and offer the row's action with its rules: Take off
    /// sale asks first and Cancel sends nothing; Put on sale sends at once. From the sheet, Take off sale asks from the row.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", "light", 1280)]
    [InlineData("ar-SA", "dark", 390)]
    public async Task TheProductDetails_BesideTheListOrAsASheet_SayWhatTheRowSays_AndKeepItsRules(string culture, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px";
        var sheet = width < 1200;
        var menu = Menu();
        await using var host = await StartHostAsync(menu, ct);
        var path = $"/platform-management/connections/{await ConnectionIdAsync(host, ct):D}/menu";
        await using var browser = await OpenAsync(host, path, culture, width, theme, ct);

        const string colaName = "[data-product-id=\"p-cola\"] [data-product-open]";
        var open = Assert.Single(await browser.AccessibleNodesAsync(colaName, ct));
        Assert.Equal(Format(culture, "PlatformMenu.Detail.OpenLabel", "Cola"), open.Name);
        await FocusAsync(browser, colaName, ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
                "document.activeElement && document.activeElement.hasAttribute('data-detail-name-heading')"
                + " && getComputedStyle(document.querySelector('[data-menu-detail]')).visibility === 'visible'",
                Wait, ct),
            $"{label}: the details did not open with the focus on the product's name. {host.ServerErrors}");

        var shown = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const width = document.documentElement.clientWidth;
              const detail = document.querySelector('[data-menu-detail]').getBoundingClientRect();
              const list = document.querySelector('[data-menu-table]').getBoundingClientRect();
              const row = document.querySelector('[data-product-id="p-cola"]');
              return {
                overflow: document.documentElement.scrollWidth > width,
                inside: detail.left >= 0 && detail.right <= width + 1,
                beside: detail.top < list.bottom && (document.documentElement.dir === 'rtl' ? detail.right <= list.left + 1 : detail.left >= list.right - 1),
                name: document.querySelector('[data-detail-name]').textContent,
                section: document.querySelector('[data-detail-section]').textContent,
                status: document.querySelector('[data-detail-status-label]').textContent,
                rowStatus: row.querySelector('[data-product-status-label]').textContent,
                current: row.getAttribute('aria-current'),
                actions: [...document.querySelectorAll('[data-detail-action]:not([hidden])')].map(b => b.dataset.detailAction),
                commandBadges: document.querySelectorAll('[data-menu-detail] [data-command-badge]').length
              };
            })()
            """, ct);
        Assert.False(shown.GetProperty("overflow").GetBoolean(), $"{label}: the page scrolls sideways with the details open.");
        Assert.True(shown.GetProperty("inside").GetBoolean(), $"{label}: the details run off the screen.");
        Assert.Equal(!sheet, shown.GetProperty("beside").GetBoolean());
        Assert.Equal("Cola", shown.GetProperty("name").GetString());
        Assert.Equal("Soğuk İçecekler", shown.GetProperty("section").GetString());
        Assert.Equal(shown.GetProperty("rowStatus").GetString(), shown.GetProperty("status").GetString());
        Assert.Equal("true", shown.GetProperty("current").GetString());
        Assert.Equal(["active"], shown.GetProperty("actions").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal(0, shown.GetProperty("commandBadges").GetInt32());

        if (sheet)
        {
            // Escape closes the sheet and gives the focus back to the name that opened it; nothing was sent.
            await browser.PressKeyAsync("Escape", shift: false, ct);
            Assert.True(await browser.WaitForAsync(
                    $"getComputedStyle(document.querySelector('[data-menu-detail]')).visibility === 'hidden' && document.activeElement === document.querySelector({Js(colaName)})",
                    Wait, ct),
                $"{label}: Escape did not close the sheet and give the focus back.");

            // Take off sale from the sheet: the sheet closes and the row asks; Cancel sends nothing.
            const string ayranName = "[data-product-id=\"p-ayran\"] [data-product-open]";
            await FocusAsync(browser, ayranName, ct);
            await browser.PressKeyAsync("Enter", shift: false, ct);
            Assert.True(await browser.WaitForAsync("getComputedStyle(document.querySelector('[data-menu-detail]')).visibility === 'visible'", Wait, ct),
                $"{label}: the sheet did not open for Ayran.");
            await FocusAsync(browser, "[data-detail-action=\"passive\"]", ct);
            await browser.PressKeyAsync("Enter", shift: false, ct);
            Assert.True(await browser.WaitForAsync("window.__shown === 1", Wait, ct), $"{label}: Take off sale from the sheet did not ask first.");
            Assert.Equal("hidden", await browser.EvaluateAsync<string>("getComputedStyle(document.querySelector('[data-menu-detail]')).visibility", ct));
            Assert.Equal(Format(culture, "PlatformMenu.FreeOptionWarning", "Sos"),
                await browser.EvaluateAsync<string>("document.querySelector('[data-wasla-confirm-hint]').textContent", ct));
            await browser.PressKeyAsync("Escape", shift: false, ct);
            Assert.True(await browser.WaitForAsync(
                    "window.__hidden === 1 && document.activeElement === document.querySelector('[data-product-id=\"p-ayran\"] [data-product-action=\"passive\"]')", Wait, ct),
                $"{label}: Cancel did not give the focus to the row's Take off sale.");
            Assert.Equal(0, menu.Writes);
            Assert.Null(host.ServerErrors);
            return;
        }

        // Beside the list: Put on sale from the details sends at once; the row and the details show the read-back, and
        // the focus stays in the details, on Take off sale.
        await FocusAsync(browser, "[data-detail-action=\"active\"]", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        var verifiedOn = Resource(culture, "PlatformManagement.Command.VerifiedActive");
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector('[data-product-id=\"p-cola\"]').dataset.status === 'active' && document.querySelector('[data-detail-message]').textContent === {Js(verifiedOn)}",
                Wait, ct),
            $"{label}: Put on sale from the details did not show the confirmed change. {host.ServerErrors}");
        Assert.Equal(Resource(culture, "PlatformMenu.Status.Active"), await browser.EvaluateAsync<string>("document.querySelector('[data-detail-status-label]').textContent", ct));
        Assert.True(await browser.WaitForAsync("document.activeElement === document.querySelector('[data-detail-action=\"passive\"]')", Wait, ct),
            $"{label}: the focus left the details after Put on sale.");
        Assert.Equal(0, await browser.EvaluateAsync<int>("window.__shown", ct));
        Assert.Equal(["p-cola:Active"], Writes(menu));

        // Take off sale from the details asks first, names the product, and Cancel sends nothing.
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync("window.__shown === 1", Wait, ct), $"{label}: Take off sale from the details did not ask first.");
        Assert.Contains("Cola", await browser.EvaluateAsync<string>("document.querySelector('[data-wasla-confirm-identity]').textContent", ct));
        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
                "window.__hidden === 1 && document.activeElement === document.querySelector('[data-detail-action=\"passive\"]')", Wait, ct),
            $"{label}: Cancel did not give the focus back to the details' Take off sale.");
        Assert.Equal(["p-cola:Active"], Writes(menu));
        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// Figma Ö1-D1: each category opens and closes by its heading, on its own and by keyboard; the category choice works
    /// together with the search and the "Show" choice. Prices: the platform's price in its column on a wide screen and under
    /// the name on a phone, and in the details; no price reported reads as a dash; a reported ₺0,00 is a price.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", "light", 1440)]
    [InlineData("ru-RU", "light", 390)]
    [InlineData("ar-SA", "dark", 390)]
    public async Task Categories_OpenAndCloseByKeyboard_FilterWithSearchAndShow_AndPricesShowAsThePlatformReports(string culture, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px";
        var phone = width < 600;
        var menu = Menu();
        await using var host = await StartHostAsync(menu, ct);
        var path = $"/platform-management/connections/{await ConnectionIdAsync(host, ct):D}/menu";
        await using var browser = await OpenAsync(host, path, culture, width, theme, ct);

        const string Open = "[...document.querySelectorAll('[data-section-toggle]')].map(b => b.getAttribute('aria-expanded')).join()";
        const string Shown = "[...document.querySelectorAll('[data-menu-product]:not([hidden])')].map(r => r.dataset.productId).join()";
        const string Listed = "[...document.querySelectorAll('[data-section-products]')].map(l => l.hidden ? 'closed' : 'open').join()";

        // ---- Categories: open at first; Enter closes one, the other stays open; Space opens it again ----------------
        Assert.Equal("true,true", await browser.EvaluateAsync<string>(Open, ct));
        var drinks = Assert.Single(await browser.AccessibleNodesAsync("[data-section-title=\"Soğuk İçecekler\"] [data-section-toggle]", ct));
        Assert.StartsWith("Soğuk İçecekler", drinks.Name, StringComparison.Ordinal);
        await FocusAsync(browser, "[data-section-title=\"Soğuk İçecekler\"] [data-section-toggle]", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync($"{Open} === 'false,true' && {Listed} === 'closed,open'", Wait, ct),
            $"{label}: Enter did not close only its own category.");
        await browser.PressKeyAsync(" ", shift: false, ct);
        Assert.True(await browser.WaitForAsync($"{Open} === 'true,true' && {Listed} === 'open,open'", Wait, ct),
            $"{label}: Space did not open the category again.");

        // ---- The category choice, the search and the Show choice together -------------------------------------------
        await browser.EvaluateAsync<bool>("""
            (() => { const s = document.querySelector('[data-menu-category]'); s.value = 'Çorbalar'; s.dispatchEvent(new Event('change', { bubbles: true })); return true; })()
            """, ct);
        Assert.True(await browser.WaitForAsync($"{Shown} === 'p-soup,p-icli'", Wait, ct), $"{label}: the category did not narrow the menu to its products.");
        // The options and the chosen value are the values only; "Category" is the field's name, from its label.
        Assert.Equal("Çorbalar",
            await browser.EvaluateAsync<string>("document.querySelector('[data-menu-category]').selectedOptions[0].textContent.trim()", ct));
        Assert.Equal(Format(culture, "PlatformMenu.Category.All") + "|Soğuk İçecekler|Çorbalar",
            await browser.EvaluateAsync<string>("[...document.querySelector('[data-menu-category]').options].map(o => o.textContent.trim()).join('|')", ct));
        var categoryField = Assert.Single(await browser.AccessibleNodesAsync("[data-menu-category]", ct));
        Assert.Equal(Format(culture, "PlatformMenu.Category"), categoryField.Name);
        await browser.EvaluateAsync<bool>("(document.querySelector('#platformMenuSearch').focus(), true)", ct);
        await browser.InsertTextAsync("mercimek", ct);
        Assert.True(await browser.WaitForAsync($"{Shown} === 'p-soup'", Wait, ct), $"{label}: the search did not narrow the category.");
        await browser.EvaluateAsync<bool>("(document.querySelector('#platformMenuFilter-passive').click(), true)", ct);
        Assert.True(await browser.WaitForAsync(
                $"{Shown} === '' && !document.querySelector('[data-menu-no-matches]').hidden", Wait, ct),
            $"{label}: Off sale did not combine with the category and the search.");
        await browser.EvaluateAsync<bool>("(document.querySelector('#platformMenuFilter-all').click(), true)", ct);
        await browser.EvaluateAsync<bool>("""
            (() => { const s = document.querySelector('[data-menu-category]'); s.value = 'Soğuk İçecekler'; s.dispatchEvent(new Event('change', { bubbles: true })); return true; })()
            """, ct);
        Assert.True(await browser.WaitForAsync($"{Shown} === ''", Wait, ct), $"{label}: the search did not apply to the other category.");
        await FocusAsync(browser, "#platformMenuSearch", ct);
        await browser.PressSelectAllAsync(ct);
        await browser.PressKeyAsync("Backspace", shift: false, ct);
        Assert.True(await browser.WaitForAsync($"{Shown} === 'p-ayran,p-cola'", Wait, ct), $"{label}: clearing the search did not show the category's products.");
        await browser.EvaluateAsync<bool>("""
            (() => { const s = document.querySelector('[data-menu-category]'); s.value = ''; s.dispatchEvent(new Event('change', { bubbles: true })); return true; })()
            """, ct);
        Assert.True(await browser.WaitForAsync($"{Shown} === 'p-ayran,p-cola,p-soup,p-icli'", Wait, ct), $"{label}: All did not show every product again.");

        // ---- Prices: as the platform reports them, in the column or under the name, and in the details ---------------
        var prices = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const out = {};
              for (const row of document.querySelectorAll('[data-menu-product]')) {
                const price = row.querySelector('[data-product-price]');
                const name = row.querySelector('[data-product-open]').getBoundingClientRect();
                const status = row.querySelector('[data-product-status]').getBoundingClientRect();
                const p = price.getBoundingClientRect();
                out[row.dataset.productId] = {
                  kind: price.dataset.price,
                  shown: [...price.childNodes].filter(n => n.nodeType === 3 || !n.classList.contains('visually-hidden')).map(n => n.textContent).join('').trim(),
                  read: price.textContent.replace(/\s+/g, ' ').trim(),
                  visible: p.width > 0 && p.height > 0,
                  underName: p.top >= name.bottom - 1 && Math.abs((document.documentElement.dir === 'rtl' ? p.right - name.right : p.left - name.left)) < 2,
                  column: Math.abs(p.top - name.top) < 6 && (document.documentElement.dir === 'rtl' ? p.left > status.right - 1 || p.right < name.left : p.left > name.right && p.right <= status.left + 1)
                };
              }
              return out;
            })()
            """, ct);
        foreach (var id in new[] { "p-ayran", "p-cola", "p-soup", "p-icli" })
        {
            var price = prices.GetProperty(id);
            Assert.True(price.GetProperty("visible").GetBoolean(), $"{label}: {id}'s price is not shown.");
            Assert.True(phone ? price.GetProperty("underName").GetBoolean() : price.GetProperty("column").GetBoolean(),
                $"{label}: {id}'s price is not {(phone ? "under its name" : "in the price column")}: {price}");
        }
        Assert.Equal("set", prices.GetProperty("p-ayran").GetProperty("kind").GetString());
        Assert.Equal("zero", prices.GetProperty("p-cola").GetProperty("kind").GetString());
        Assert.Equal("none", prices.GetProperty("p-icli").GetProperty("kind").GetString());
        Assert.Equal("—", prices.GetProperty("p-icli").GetProperty("shown").GetString());
        Assert.Contains(Resource(culture, "PlatformMenu.PriceUnknown"), prices.GetProperty("p-icli").GetProperty("read").GetString());
        // A reported 0 is a price: its digits, never the dash.
        Assert.Contains("0", prices.GetProperty("p-cola").GetProperty("shown").GetString());
        Assert.DoesNotContain("—", prices.GetProperty("p-cola").GetProperty("shown").GetString());
        if (culture == "tr-TR")
        {
            Assert.Equal("₺25,00", prices.GetProperty("p-ayran").GetProperty("shown").GetString());
            Assert.Equal("₺0,00", prices.GetProperty("p-cola").GetProperty("shown").GetString());
        }

        foreach (var id in new[] { "p-ayran", "p-cola", "p-icli" })
        {
            await browser.EvaluateAsync<bool>($"(document.querySelector('[data-product-id=\"{id}\"] [data-product-open]').click(), true)", ct);
            Assert.True(await browser.WaitForAsync(
                    $"document.querySelector('[data-detail-name]').textContent === {Js(Names[id])}"
                    + $" && document.querySelector('[data-detail-price]').textContent === document.querySelector('[data-product-id=\"{id}\"] [data-product-price]').textContent"
                    + $" && document.querySelector('[data-detail-price]').dataset.price === {Js(prices.GetProperty(id).GetProperty("kind").GetString()!)}"
                    + " && document.querySelector('[data-detail-price]').getBoundingClientRect().height > 0",
                    Wait, ct),
                $"{label}: {id}'s price is not in its details.");
            if (phone)
            {
                Assert.True(await browser.WaitForAsync(
                        "getComputedStyle(document.querySelector('[data-menu-detail]')).visibility === 'visible' && document.activeElement && document.activeElement.hasAttribute('data-detail-name-heading')",
                        Wait, ct),
                    $"{label}: the sheet did not open for {id}.");
                await browser.PressKeyAsync("Escape", shift: false, ct);
                Assert.True(await browser.WaitForAsync("getComputedStyle(document.querySelector('[data-menu-detail]')).visibility === 'hidden'", Wait, ct),
                    $"{label}: the sheet did not close.");
            }
        }

        // The 0 TL warning is the modifier option's, unchanged by the product's price.
        Assert.Equal(Resource(culture, "PlatformMenu.FreeOptionWarningShort"),
            await browser.EvaluateAsync<string>("document.querySelector('[data-product-id=\"p-ayran\"] .wasla-menu__warning').textContent.trim()", ct));
        Assert.False(await browser.EvaluateAsync<bool>("document.documentElement.scrollWidth > document.documentElement.clientWidth", ct),
            $"{label}: the page scrolls sideways.");
        Assert.Equal(0, menu.Writes);
        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// A product is chosen from anywhere on its row or card: the space between its parts, its name, its price or its
    /// status, by mouse; by keyboard its name still takes Enter and Space. On a wide screen the details beside the list
    /// follow; on a phone the sheet opens. The row's own actions only do their own work: Put on sale sends, Take off sale
    /// asks, Read again reads, and none of them chooses the product or opens the details.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", "light", 1440)]
    [InlineData("ar-SA", "dark", 390)]
    public async Task AProductIsChosenFromAnywhereOnItsRow_AndItsActionsOnlyDoTheirOwnWork(string culture, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px";
        var sheet = width < 1200;
        var menu = Menu();
        await using var host = await StartHostAsync(menu, ct);
        var path = $"/platform-management/connections/{await ConnectionIdAsync(host, ct):D}/menu";
        await using var browser = await OpenAsync(host, path, culture, width, theme, ct,
            extraScript: "window.__sheets = 0; document.addEventListener('show.bs.offcanvas', function () { window.__sheets++; });");

        static string Row(string id) => $"[data-product-id=\"{id}\"]";
        const string Chosen = "[document.querySelector('[data-menu-product][aria-current=\"true\"]')?.dataset.productId, document.querySelector('[data-detail-name]').textContent].join('|')";
        const string SheetShown = "getComputedStyle(document.querySelector('[data-menu-detail]')).visibility === 'visible'";

        async Task ChooseAsync(string id, string part, bool keyboard = false)
        {
            var target = part.Length == 0 ? Row(id) : $"{Row(id)} {part}";
            if (keyboard)
            {
                await FocusAsync(browser, target, ct);
                await browser.PressKeyAsync(" ", shift: false, ct);
            }
            else
            {
                await ClickOnAsync(browser, target, emptySpace: part.Length == 0, label, ct);
            }

            Assert.True(await browser.WaitForAsync($"{Chosen} === {Js($"{id}|{Names[id]}")}" + (sheet ? $" && {SheetShown} && document.activeElement && document.activeElement.hasAttribute('data-detail-name-heading')" : string.Empty), Wait, ct),
                $"{label}: {(part.Length == 0 ? "the row's empty space" : part)} did not choose {id}: {await browser.EvaluateAsync<string>(Chosen, ct)}. {host.ServerErrors}");
            if (!sheet)
            {
                // Beside the list, the keyboard takes the focus to the details; a mouse click leaves it where it was.
                Assert.Equal(keyboard, await browser.EvaluateAsync<bool>(
                    "!!document.activeElement && document.activeElement.hasAttribute('data-detail-name-heading')", ct));
                return;
            }

            await browser.PressKeyAsync("Escape", shift: false, ct);
            Assert.True(await browser.WaitForAsync(
                    $"!({SheetShown}) && document.activeElement === document.querySelector({Js($"{Row(id)} [data-product-open]")})", Wait, ct),
                $"{label}: the sheet for {id} did not close and give the focus to the product's name.");
        }

        // ---- Chosen from anywhere on the row: its empty space, its name, its price, its status; Space on the name ------
        await ChooseAsync("p-soup", string.Empty);
        await ChooseAsync("p-cola", "[data-product-open]");
        await ChooseAsync("p-soup", "[data-product-open]", keyboard: true);
        await ChooseAsync("p-ayran", "[data-product-price]");
        await ChooseAsync("p-icli", "[data-product-status]");
        var sheets = await browser.EvaluateAsync<int>("window.__sheets", ct);
        Assert.Equal(sheet ? 5 : 0, sheets);

        async Task StillChosenAsync(string after)
        {
            Assert.Equal($"p-icli|{Names["p-icli"]}", await browser.EvaluateAsync<string>(Chosen, ct));
            Assert.Equal(sheets, await browser.EvaluateAsync<int>("window.__sheets", ct));
            Assert.False(sheet && await browser.EvaluateAsync<bool>(SheetShown, ct), $"{label}: {after} opened the details.");
        }

        // ---- Put on sale sends, and only that ------------------------------------------------------------------------
        await ClickOnAsync(browser, $"{Row("p-cola")} [data-product-action=\"active\"]", emptySpace: false, label, ct);
        Assert.True(await browser.WaitForAsync($"document.querySelector({Js(Row("p-cola"))}).dataset.status === 'active'", Wait, ct),
            $"{label}: Put on sale did not put Cola on sale. {host.ServerErrors}");
        await StillChosenAsync("Put on sale");
        Assert.Equal(["p-cola:Active"], Writes(menu));

        // ---- Take off sale asks, and only that; Cancel sends nothing -------------------------------------------------
        await ClickOnAsync(browser, $"{Row("p-ayran")} [data-product-action=\"passive\"]", emptySpace: false, label, ct);
        Assert.True(await browser.WaitForAsync("window.__shown === 1", Wait, ct), $"{label}: Take off sale did not ask first.");
        await StillChosenAsync("Take off sale");
        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.True(await browser.WaitForAsync("window.__hidden === 1 && !document.body.classList.contains('modal-open')", Wait, ct),
            $"{label}: Escape did not close the dialog.");
        await StillChosenAsync("Cancel");
        Assert.Equal(["p-cola:Active"], Writes(menu));

        // ---- Read again reads, and only that: after an uncertain result, its link carries the page's context -----------
        menu.OnWrite = (_, _, _) => Task.FromResult(PlatformCommandTestKit.TimedOut);
        await ClickOnAsync(browser, $"{Row("p-soup")} [data-product-action=\"passive\"]", emptySpace: false, label, ct);
        await ConfirmByKeyboardAsync(browser, shownBefore: 1, label, ct);
        Assert.True(await browser.WaitForAsync($"document.querySelector({Js(Row("p-soup"))}).querySelector('[data-command-badge=\"AwaitingVerification\"]') !== null", Wait, ct),
            $"{label}: the request did not wait for verification. {host.ServerErrors}");
        await OverdueAsWithoutAWorkerAsync(host, "p-soup", ct);
        const string soupReread = "[data-product-id=\"p-soup\"] [data-product-reread]";
        Assert.True(await browser.WaitForAsync($"!document.querySelector({Js(soupReread)}).hidden", Wait, ct),
            $"{label}: Read again was not offered after the uncertain result. {host.ServerErrors}");
        await StillChosenAsync("the uncertain result");
        // The page would read the menu again; this test stays on the page to see what the click did.
        await browser.EvaluateAsync<bool>($"(document.querySelector({Js(soupReread)}).addEventListener('click', e => e.preventDefault(), {{ once: true }}), true)", ct);
        await ClickOnAsync(browser, soupReread, emptySpace: false, label, ct);
        var href = await browser.EvaluateAsync<string>($"document.querySelector({Js(soupReread)}).getAttribute('href')", ct);
        Assert.Contains("product=p-soup", href);
        Assert.Contains("at=product", href);
        await StillChosenAsync("Read again");
        Assert.Equal(["p-cola:Active", "p-soup:Passive"], Writes(menu));
        Assert.False(await browser.EvaluateAsync<bool>("document.documentElement.scrollWidth > document.documentElement.clientWidth", ct),
            $"{label}: the page scrolls sideways.");
        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// The menu screen's colour hierarchy (owner's reference of 2026-12-13). The list is a card apart from the canvas and a
    /// category's heading sits darker than its rows. The product shown in the details takes the shared selection colour
    /// (#FFF4E8 in the light theme, 2026-12-14) with the accent edge at the reading start (the details carry an accent line
    /// on top); the chosen "Show" chip keeps the soft orange with an orange edge. The selected sidebar link takes the
    /// sidebar's own selected stone (#EAE5DE in the light theme, 2026-12-14) here and on the Dashboard, while the language
    /// menu's chosen language keeps the selection colour. Take off sale is not filled orange; text on these surfaces keeps 4.5:1;
    /// keyboard focus on the chosen row's name and on its action is a solid ring at least 3:1 on the selection colour.
    /// Every category's chevron is orange and an open category's heading carries the accent edge at the reading start (the
    /// owner's preview of 2026-12-14), a closed one not; under a real pointer, and under keyboard focus with a 3:1 ring, a heading
    /// takes a warmer step of its stone over the whole area its button opens and closes, its text at 4.5:1 there.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", "light", 1440)]
    [InlineData("ar-SA", "light", 1440)]
    [InlineData("tr-TR", "dark", 390)]
    public async Task WhatIsChosen_TakesTheSelectionColour_AndCategoriesSitDarkerThanTheirRows(string culture, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px";
        var menu = Menu();
        await using var host = await StartHostAsync(menu, ct);
        var path = $"/platform-management/connections/{await ConnectionIdAsync(host, ct):D}/menu";
        await using var browser = await OpenAsync(host, "/dashboard", culture, width, theme, ct,
            ready: "document.readyState === 'complete' && !!document.querySelector('.wasla-sidebar-nav-main .nav-link.active')");

        const string Resolve = "const resolve = v => { const p = document.createElement('i'); p.style.color = 'var(' + v + ')'; document.body.appendChild(p); const c = getComputedStyle(p).color; p.remove(); return c; };";
        const string Sidebar = "getComputedStyle(document.querySelector('.wasla-sidebar-nav-main .nav-link.active')).backgroundColor";

        // ---- Another screen: the selected sidebar link takes the sidebar's own selected stone (#EAE5DE in the light theme,
        // the owner's choice of 2026-12-14) with its label at 4.5:1; the language menu's chosen language (marked here for
        // the measurement) keeps the shared selection colour ---------------------------------------------------------
        var neighbour = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              {{Resolve}}
              const link = document.querySelector('.wasla-sidebar-nav-main .nav-link.active');
              const language = document.querySelector('.wasla-sidebar-lang-menu .dropdown-item');
              language.classList.add('active');
              const chosenLanguage = getComputedStyle(language).backgroundColor;
              language.classList.remove('active');
              return { bg: {{Sidebar}}, sidebarSelected: resolve('--wasla-sidebar-selected-bg'), selected: resolve('--wasla-selected-bg'),
                       language: chosenLanguage, label: ratio(parse(getComputedStyle(link).color), behind(link)) };
            })()
            """, ct);
        Assert.Equal(neighbour.GetProperty("sidebarSelected").GetString(), neighbour.GetProperty("bg").GetString());
        Assert.Equal(neighbour.GetProperty("selected").GetString(), neighbour.GetProperty("language").GetString());
        Assert.True(neighbour.GetProperty("label").GetDouble() >= 4.5, $"{label}: the selected sidebar link's label is below 4.5:1: {neighbour}");
        if (theme == "light")
        {
            Assert.Equal("rgb(234, 229, 222)", neighbour.GetProperty("bg").GetString());
            Assert.Equal("rgb(255, 244, 232)", neighbour.GetProperty("selected").GetString());
        }
        else
        {
            Assert.Equal(neighbour.GetProperty("selected").GetString(), neighbour.GetProperty("bg").GetString());
        }

        // ---- The menu screen, with a product chosen -----------------------------------------------------------------
        await browser.NavigateAsync(new Uri(host.BaseAddress, path), ct);
        Assert.True(await browser.WaitForAsync(MenuReady, Wait, ct), $"{label}: the menu did not load. {host.ServerErrors}");
        await ClickOnAsync(browser, "[data-product-id=\"p-soup\"] [data-product-open]", emptySpace: false, label, ct);
        Assert.True(await browser.WaitForAsync("document.querySelector('[data-product-id=\"p-soup\"]').getAttribute('aria-current') === 'true'", Wait, ct),
            $"{label}: the soup was not chosen. {host.ServerErrors}");
        if (width < 1200)
        {
            const string sheetShown = "getComputedStyle(document.querySelector('[data-menu-detail]')).visibility === 'visible'";
            Assert.True(await browser.WaitForAsync(
                    $"{sheetShown} && document.activeElement && document.activeElement.hasAttribute('data-detail-name-heading')", Wait, ct),
                $"{label}: the sheet did not open.");
            await browser.PressKeyAsync("Escape", shift: false, ct);
            Assert.True(await browser.WaitForAsync($"!({sheetShown})", Wait, ct), $"{label}: the sheet did not close.");
        }

        var look = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              {{Resolve}}
              const soft = resolve('--wasla-accent-soft'), selected = resolve('--wasla-selected-bg'), accent = resolve('--wasla-accent');
              const contrast = el => ratio(parse(getComputedStyle(el).color), behind(el));
              const row = document.querySelector('[data-product-id="p-soup"]');
              const other = document.querySelector('[data-product-id="p-icli"]');
              const head = row.closest('[data-menu-section]').querySelector('.wasla-menu__section-head');
              const table = document.querySelector('[data-menu-table]');
              const chip = document.querySelector('.btn-check:checked + .wasla-menu__filter-option');
              const takeOff = row.querySelector('[data-product-action="passive"]');
              const edge = getComputedStyle(row).boxShadow;
              return {
                row: getComputedStyle(row).backgroundColor === selected,
                edge: edge.startsWith(accent) && edge.includes(document.documentElement.dir === 'rtl' ? ' -3px ' : ' 3px ') && edge.endsWith('inset'),
                headDarker: lum(behind(head)) < lum(behind(other)),
                cardApart: getComputedStyle(table).backgroundColor !== getComputedStyle(document.body).backgroundColor,
                chip: getComputedStyle(chip).backgroundColor === soft && getComputedStyle(chip).borderColor === accent,
                sidebar: {{Sidebar}} === resolve('--wasla-sidebar-selected-bg'),
                takeOff: !takeOff.hidden && ![accent, soft, selected].includes(getComputedStyle(takeOff).backgroundColor),
                detailLine: getComputedStyle(document.querySelector('[data-detail-content]')).borderTopColor === accent,
                contrast: Math.min(...[
                  ...row.querySelectorAll('[data-product-open], [data-product-price], [data-product-status-label], [data-product-action]:not([hidden]) span'),
                  chip, head.querySelector('.wasla-menu__section-count'), ...document.querySelectorAll('[data-product-status-label]')].map(contrast))
              };
            })()
            """, ct);
        foreach (var check in new[] { "row", "edge", "headDarker", "cardApart", "chip", "sidebar", "takeOff", "detailLine" })
            Assert.True(look.GetProperty(check).GetBoolean(), $"{label}: {check} does not hold: {look}");
        Assert.True(look.GetProperty("contrast").GetDouble() >= 4.5, $"{label}: text below 4.5:1 on the menu's surfaces: {look}");

        // ---- Category headings: every chevron is orange and an open one carries the accent edge, a closed one not. Under a
        // real pointer a heading takes a warmer step of its stone over exactly the area a click opens or closes, its name,
        // count and chevron at 4.5:1 there -----------------------------------------------------------------------------
        const string Soup = "document.querySelector('[data-product-id=\"p-soup\"]').closest('[data-menu-section]').querySelector('[data-section-toggle]')";
        const string Drinks = "document.querySelector('[data-section-title=\"Soğuk İçecekler\"] [data-section-toggle]')";
        Assert.True(await browser.EvaluateAsync<bool>($"({Drinks}.click(), {Drinks}.getAttribute('aria-expanded') === 'false')", ct),
            $"{label}: the drinks category did not close.");
        var point = await browser.EvaluateAsync<JsonElement>($$"""
            (() => { const t = {{Drinks}}; t.scrollIntoView({ block: 'center' }); const r = t.getBoundingClientRect(); return { x: r.x + r.width / 2, y: r.y + r.height / 2 }; })()
            """, ct);
        string Heads(string state) => $$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              {{Resolve}}
              const accent = resolve('--wasla-accent'), rtl = document.documentElement.dir === 'rtl';
              const inMenu = v => { const p = document.createElement('i'); p.style.color = 'var(' + v + ')'; document.querySelector('.wasla-menu').appendChild(p); const c = getComputedStyle(p).color; p.remove(); return c; };
              const orange = inMenu('--wasla-menu-accent-text');
              const read = t => {
                const head = t.closest('.wasla-menu__section-head'), chevron = t.querySelector('.wasla-menu__section-chevron');
                const c = el => ratio(parse(getComputedStyle(el).color), behind(el)), bg = behind(t);
                const edge = getComputedStyle(t).boxShadow;
                return {
                  bg: getComputedStyle(t).backgroundColor, warmth: bg[0] - bg[2],
                  edge: edge.startsWith(accent) && edge.includes(rtl ? ' -3px ' : ' 3px ') && edge.endsWith('inset'),
                  orange: getComputedStyle(chevron).color === orange,
                  sameArea: t.offsetWidth === head.clientWidth && t.offsetHeight === head.clientHeight,
                  contrast: Math.min(c(t.querySelector('bdi')), c(head.querySelector('.wasla-menu__section-count')), c(chevron))
                };
              };
              return { state: '{{state}}', hovers: matchMedia('(hover: hover)').matches, open: read({{Soup}}), closed: read({{Drinks}}) };
            })()
            """;
        const string Settled = "(t => t.getAnimations().length === 0)";
        await browser.MoveMouseAsync(1, 1, ct);
        Assert.True(await browser.WaitForAsync($"{Settled}({Soup}) && {Settled}({Drinks}) && !{Soup}.matches(':hover') && !{Drinks}.matches(':hover')", Wait, ct),
            $"{label}: a heading is still hovered or changing.");
        var rest = await browser.EvaluateAsync<JsonElement>(Heads("rest"), ct);
        Assert.True(rest.GetProperty("open").GetProperty("edge").GetBoolean(), $"{label}: the open category has no accent edge: {rest}");
        Assert.False(rest.GetProperty("closed").GetProperty("edge").GetBoolean(), $"{label}: the closed category shows the open category's edge: {rest}");
        foreach (var head in new[] { "open", "closed" })
        {
            Assert.True(rest.GetProperty(head).GetProperty("orange").GetBoolean(), $"{label}: the {head} heading's chevron is not orange: {rest}");
            Assert.True(rest.GetProperty(head).GetProperty("sameArea").GetBoolean(), $"{label}: the {head} heading's button does not fill its heading: {rest}");
            Assert.True(rest.GetProperty(head).GetProperty("contrast").GetDouble() >= 4.5, $"{label}: the {head} heading's text is below 4.5:1: {rest}");
        }

        await browser.MoveMouseAsync(point.GetProperty("x").GetDouble(), point.GetProperty("y").GetDouble(), ct);
        Assert.True(await browser.WaitForAsync($"{Drinks}.matches(':hover') && {Settled}({Drinks})", Wait, ct), $"{label}: the pointer is not on the drinks heading.");
        var hovered = await browser.EvaluateAsync<JsonElement>(Heads("hover"), ct);
        Assert.True(hovered.GetProperty("hovers").GetBoolean(), $"{label}: the browser has no hovering pointer: {hovered}");
        var drinksHover = hovered.GetProperty("closed");
        Assert.NotEqual(rest.GetProperty("closed").GetProperty("bg").GetString(), drinksHover.GetProperty("bg").GetString());
        Assert.True(drinksHover.GetProperty("warmth").GetDouble() > rest.GetProperty("closed").GetProperty("warmth").GetDouble(),
            $"{label}: the hovered heading is not warmer than its stone: {rest} {hovered}");
        Assert.True(drinksHover.GetProperty("contrast").GetDouble() >= 4.5, $"{label}: the hovered heading's text is below 4.5:1: {hovered}");
        Assert.Equal(rest.GetProperty("open").GetProperty("bg").GetString(), hovered.GetProperty("open").GetProperty("bg").GetString());
        await browser.MoveMouseAsync(1, 1, ct);

        // ---- Keyboard focus on a category's heading: the same warm step and a solid ring at least 3:1 on it -----------
        await browser.EvaluateAsync<bool>("(document.querySelector('[data-product-id=\"p-soup\"] [data-product-open]').focus(), true)", ct);
        await browser.PressKeyAsync("Tab", shift: true, ct);
        Assert.True(await browser.WaitForAsync($"document.activeElement === {Soup} && {Settled}({Soup})", Wait, ct),
            $"{label}: Shift+Tab from the first product's name did not reach its category's heading.");
        var headFocus = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              const e = document.activeElement, s = getComputedStyle(e);
              return {
                onHead: e === {{Soup}} && e.matches(':focus-visible'),
                warm: s.backgroundColor === {{JsonSerializer.Serialize(drinksHover.GetProperty("bg").GetString())}},
                ring: s.outlineStyle === 'solid' && parseFloat(s.outlineWidth) >= 2,
                contrast: ratio(parse(s.outlineColor), behind(e)),
                text: ratio(parse(s.color), behind(e))
              };
            })()
            """, ct);
        foreach (var check in new[] { "onHead", "warm", "ring" })
            Assert.True(headFocus.GetProperty(check).GetBoolean(), $"{label}: keyboard focus on the category's heading: {check} does not hold: {headFocus}");
        Assert.True(headFocus.GetProperty("contrast").GetDouble() >= 3, $"{label}: the heading's focus ring is below 3:1: {headFocus}");
        Assert.True(headFocus.GetProperty("text").GetDouble() >= 4.5, $"{label}: the focused heading's name is below 4.5:1: {headFocus}");

        // ---- Keyboard focus on the chosen row's name: from its category's heading, one Tab ------------------------------
        await browser.EvaluateAsync<bool>("(document.querySelector('[data-product-id=\"p-soup\"]').closest('[data-menu-section]').querySelector('[data-section-toggle]').focus(), true)", ct);
        await browser.PressKeyAsync("Tab", shift: false, ct);
        var focus = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              const e = document.activeElement, s = getComputedStyle(e);
              const row = e.closest('[data-menu-product]');
              return {
                onName: e.hasAttribute('data-product-open') && row?.dataset.productId === 'p-soup' && e.matches(':focus-visible'),
                ring: s.outlineStyle === 'solid' && parseFloat(s.outlineWidth) >= 2,
                contrast: ratio(parse(s.outlineColor), behind(row))
              };
            })()
            """, ct);
        Assert.True(focus.GetProperty("onName").GetBoolean() && focus.GetProperty("ring").GetBoolean(), $"{label}: no focus ring on the chosen row's name: {focus}");
        Assert.True(focus.GetProperty("contrast").GetDouble() >= 3, $"{label}: the focus ring is below 3:1 on the chosen row: {focus}");

        // ---- And on the chosen row's own action, one Tab further ------------------------------------------------------
        await browser.PressKeyAsync("Tab", shift: false, ct);
        var actionFocus = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              const e = document.activeElement, s = getComputedStyle(e);
              return {
                onAction: e.getAttribute('data-product-action') === 'passive' && e.closest('[data-menu-product]')?.dataset.productId === 'p-soup' && e.matches(':focus-visible'),
                ring: s.outlineStyle === 'solid' && parseFloat(s.outlineWidth) >= 2,
                contrast: ratio(parse(s.outlineColor), behind(e.closest('[data-menu-product]')))
              };
            })()
            """, ct);
        Assert.True(actionFocus.GetProperty("onAction").GetBoolean() && actionFocus.GetProperty("ring").GetBoolean(), $"{label}: no focus ring on the chosen row's action: {actionFocus}");
        Assert.True(actionFocus.GetProperty("contrast").GetDouble() >= 3, $"{label}: the action's focus ring is below 3:1 on the chosen row: {actionFocus}");
        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// A menu longer than the window. Beside the list (1440 px) the details stay in view a little below the top edge
    /// while the list scrolls, and choosing a product far down (its name or its empty space by mouse, its name by
    /// keyboard) shows it there without moving the page. On a phone (390 px) the details still open as a sheet from the
    /// bottom, and the page stays where it was under it and after it closes.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", "light", 1440)]
    [InlineData("ar-SA", "dark", 390)]
    public async Task TheDetails_StayInViewWhileALongListScrolls_AndChoosingAProductFarDownKeepsThePageWhereItIs(string culture, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px";
        var sheet = width < 1200;
        await using var host = await StartHostAsync(LongMenu(), ct);
        var path = $"/platform-management/connections/{await ConnectionIdAsync(host, ct):D}/menu";
        await using var browser = await OpenAsync(host, path, culture, width, theme, ct);

        static string Row(string id) => $"[data-product-id=\"{id}\"]";
        const string ScrollTop = "Math.round(document.scrollingElement.scrollTop)";
        const string Detail = "document.querySelector('[data-menu-detail]').getBoundingClientRect()";
        const string Chosen = "[document.querySelector('[data-menu-product][aria-current=\"true\"]')?.dataset.productId, document.querySelector('[data-detail-name]').textContent].join('|')";
        const string SheetShown = "getComputedStyle(document.querySelector('[data-menu-detail]')).visibility === 'visible'";

        // Down the list, at once (the page scrolls smoothly otherwise), to the last category's products.
        var top = await browser.EvaluateAsync<int>($$"""
            (() => {
              const row = document.querySelector({{Js(Row("p-tatli-10"))}});
              const s = document.scrollingElement;
              s.scrollTo({ top: s.scrollTop + row.getBoundingClientRect().top - innerHeight / 2, behavior: 'instant' });
              return Math.round(s.scrollTop);
            })()
            """, ct);
        Assert.True(top > 600, $"{label}: the long menu did not scroll far ({top} px).");

        async Task AssertDetailsInViewAsync(string when)
        {
            var rect = await browser.EvaluateAsync<JsonElement>($"(() => {{ const r = {Detail}; return {{ top: r.top, bottom: r.bottom }}; }})()", ct);
            var detailTop = rect.GetProperty("top").GetDouble();
            Assert.True(detailTop is >= 8 and <= 32, $"{label}: {when}, the details stand {detailTop:0} px from the top edge, not just below it.");
            Assert.True(rect.GetProperty("bottom").GetDouble() <= await browser.EvaluateAsync<double>("innerHeight", ct) + 1,
                $"{label}: {when}, the details run past the bottom of the window.");
        }

        async Task ChooseAsync(string id, string part, bool keyboard = false)
        {
            var target = part.Length == 0 ? Row(id) : $"{Row(id)} {part}";
            if (keyboard)
            {
                await browser.EvaluateAsync<bool>($"(document.querySelector({Js(target)}).focus({{ preventScroll: true }}), true)", ct);
                await browser.PressKeyAsync("Enter", shift: false, ct);
            }
            else
            {
                await ClickOnAsync(browser, target, emptySpace: part.Length == 0, label, ct, scrollIntoView: false);
            }

            var how = keyboard ? "Enter on its name" : part.Length == 0 ? "its row's empty space" : "its name";
            Assert.True(await browser.WaitForAsync($"{Chosen} === {Js($"{id}|{LongMenuNames[id]}")}" + (sheet ? $" && {SheetShown}" : string.Empty), Wait, ct),
                $"{label}: {how} did not show {id}: {await browser.EvaluateAsync<string>(Chosen, ct)}. {host.ServerErrors}");
            Assert.Equal(top, await browser.EvaluateAsync<int>(ScrollTop, ct));
        }

        if (!sheet)
        {
            await AssertDetailsInViewAsync("scrolled down");
            await ChooseAsync("p-tatli-10", "[data-product-open]");
            await AssertDetailsInViewAsync($"{LongMenuNames["p-tatli-10"]} chosen");
            await ChooseAsync("p-tatli-11", string.Empty);
            await ChooseAsync("p-tatli-9", "[data-product-open]", keyboard: true);
            Assert.True(await browser.EvaluateAsync<bool>("!!document.activeElement && document.activeElement.hasAttribute('data-detail-name-heading')", ct),
                $"{label}: the keyboard did not take the focus to the details.");
            await AssertDetailsInViewAsync("chosen by keyboard");
            Assert.Null(host.ServerErrors);
            return;
        }

        // The phone: a sheet from the bottom, over the page that stays where it was.
        await ChooseAsync("p-tatli-10", "[data-product-open]");
        Assert.True(await browser.WaitForAsync(
                $"(() => {{ const r = {Detail}; return getComputedStyle(document.querySelector('[data-menu-detail]')).position === 'fixed' && Math.abs(r.bottom - innerHeight) <= 1 && r.top > 0; }})()",
                Wait, ct),
            $"{label}: the details did not open as a sheet from the bottom.");
        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
                $"!({SheetShown}) && document.activeElement === document.querySelector({Js($"{Row("p-tatli-10")} [data-product-open]")})", Wait, ct),
            $"{label}: the sheet did not close and give the focus to the product's name.");
        Assert.Equal(top, await browser.EvaluateAsync<int>(ScrollTop, ct));
        Assert.Null(host.ServerErrors);
    }

    // The "Show" choice follows the system's motion preference, as the Live Screen's practice countdown does: the chosen
    // option fades in only under "no-preference". Under "reduce" nothing on the menu screen moves, and the choice still
    // narrows the rows, its new look in place at once. AdminLTE (from its CDN) already stops every motion on the page
    // under "reduce" with one global !important rule, so the screen is measured twice: as it is, and with AdminLTE's
    // stylesheet switched off, which leaves the menu's own rules (and Bootstrap's) to keep it still.
    [Fact]
    public async Task TheShowChoice_FadesOnlyWhenMotionIsAllowed_AndUnderReducedMotionChangesAtOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(Menu(), ct);
        var path = $"/platform-management/connections/{await ConnectionIdAsync(host, ct):D}/menu";
        await using var browser = await OpenAsync(host, path, "tr-TR", 1280, "light", ct);
        // Motion in milliseconds: the longest transition or animation of an element, or of its ::before or ::after.
        static string Motion(bool withoutAdminLte) => $$"""
            (() => {
              const adminLte = [...document.styleSheets].find(s => (s.href || '').includes('/admin-lte@'));
              if (!adminLte) return { adminLte: false };
              const longest = s => Math.max(0, ...[s.transitionDuration, s.animationDuration]
                .flatMap(d => d.split(',').map(v => Math.round(parseFloat(v) * 1000))));
              const moves = e => Math.max(longest(getComputedStyle(e)), longest(getComputedStyle(e, '::before')), longest(getComputedStyle(e, '::after')));
              const options = [...document.querySelectorAll('[data-menu-filter-label]')];
              adminLte.disabled = {{(withoutAdminLte ? "true" : "false")}};
              try {
                return {
                  adminLte: true,
                  reduce: matchMedia('(prefers-reduced-motion: reduce)').matches,
                  options: options.length,
                  fades: options.every(o => getComputedStyle(o).transitionProperty.includes('background-color')),
                  optionMin: Math.min(...options.map(moves)),
                  optionMax: Math.max(...options.map(moves)),
                  screenMax: Math.max(...[...document.querySelectorAll('.wasla-menu, .wasla-menu *')].map(moves))
                };
              } finally {
                adminLte.disabled = false;
              }
            })()
            """;

        var allowed = await browser.EvaluateAsync<JsonElement>(Motion(withoutAdminLte: false), ct);
        Assert.True(allowed.GetProperty("adminLte").GetBoolean(), "AdminLTE's stylesheet did not load.");
        Assert.False(allowed.GetProperty("reduce").GetBoolean(), "The browser does not start with prefers-reduced-motion: no-preference.");
        Assert.Equal(5, allowed.GetProperty("options").GetInt32());
        Assert.True(allowed.GetProperty("fades").GetBoolean(), "A Show option does not fade its background when motion is allowed.");
        Assert.True(allowed.GetProperty("optionMin").GetInt32() > 0, "A Show option does not fade when motion is allowed.");

        await browser.SetReducedMotionAsync("reduce", ct);
        foreach (var withoutAdminLte in new[] { false, true })
        {
            var reduced = await browser.EvaluateAsync<JsonElement>(Motion(withoutAdminLte), ct);
            var page = withoutAdminLte ? "Without AdminLTE's stylesheet" : "As served";
            Assert.True(reduced.GetProperty("reduce").GetBoolean(), "The browser does not emulate prefers-reduced-motion: reduce.");
            Assert.True(reduced.GetProperty("optionMax").GetInt32() == 0, $"{page}, a Show option still moves under reduced motion: {reduced}");
            Assert.True(reduced.GetProperty("screenMax").GetInt32() == 0, $"{page}, something on the menu screen still moves under reduced motion: {reduced}");
        }

        // The choice still works by keyboard, and the chosen option looks chosen right away: read straight after the key
        // press, its colours are already the ones it keeps.
        await FocusAsync(browser, "#platformMenuFilter-all", ct);
        const string look = "(s => s.backgroundColor + ' ' + s.color + ' ' + s.borderColor)(getComputedStyle(document.querySelector('[data-menu-filter-label=\"passive\"]')))";
        var before = await browser.EvaluateAsync<string>(look, ct);
        await browser.PressKeyAsync("ArrowDown", shift: false, ct);
        var atOnce = await browser.EvaluateAsync<string>(look, ct);
        Assert.True(await browser.WaitForAsync(
                "document.querySelector('#platformMenuFilter-passive').checked && [...document.querySelectorAll('[data-menu-product]:not([hidden])')].map(r => r.dataset.productId).join() === 'p-cola'",
                Wait, ct),
            $"Off sale did not narrow the menu to p-cola under reduced motion. {host.ServerErrors}");
        await Task.Delay(400, ct);
        Assert.NotEqual(before, atOnce);
        Assert.Equal(await browser.EvaluateAsync<string>(look, ct), atOnce);
        Assert.Null(host.ServerErrors);
    }

    /// <summary>Waits until the page has stopped following: no new check for seven seconds after the last one finished.</summary>
    // The sidebar's "Menu and products" opens the menu without the branch screen; the branch card's "Open the product
    // menu" still opens the connection's own menu. On both "Menu and products" is the sidebar's current link, and
    // "Store status" on the store status screen. A product changes from the entry as from the connection's own address.
    [Fact]
    public async Task TheSidebarEntry_AndTheBranchCardsLink_OpenTheMenu_WithMenuAndProductsCurrent()
    {
        var ct = TestContext.Current.CancellationToken;
        const string culture = "tr-TR";
        var menu = Menu();
        await using var host = await StartHostAsync(menu, ct);
        var connectionPath = $"/platform-management/connections/{await ConnectionIdAsync(host, ct):D}/menu";
        await using var browser = await OpenAsync(host, "/platform-management", culture, 1280, "light", ct, ready: BranchScreenReady);
        var branches = Resource(culture, "Layout.PlatformManagement");
        var menuLink = Resource(culture, "PlatformMenu.Title");

        await AssertSidebarPlatformsAsync(browser, [branches, menuLink], branches, ct);

        // The sidebar's link, by keyboard.
        await FollowByKeyboardAsync(browser, "[data-wasla-nav-group=\"platforms\"] a[href=\"/platform-management/menu\"]", ct);
        Assert.True(await browser.WaitForAsync(MenuReady, Wait, ct), $"The entry did not show the menu. {host.ServerErrors}");
        Assert.Equal("/platform-management/menu", await browser.EvaluateAsync<string>("location.pathname", ct));
        await AssertSidebarPlatformsAsync(browser, [branches, menuLink], menuLink, ct);
        Assert.Equal(4, await browser.EvaluateAsync<int>("document.querySelectorAll('[data-menu-product]').length", ct));
        Assert.False(await browser.EvaluateAsync<bool>("!!document.querySelector('[data-menu-platforms]')", ct), "One menu offered a choice of platform.");

        // Put on sale sends at once and shows the platform's read-back, as on the connection's own address.
        await FocusAsync(browser, "[data-product-id=\"p-cola\"] [data-product-action=\"active\"]", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
                "document.querySelector('[data-product-id=\"p-cola\"]').dataset.status === 'active' && !document.querySelector('[data-product-id=\"p-cola\"]').dataset.inProgress",
                Wait, ct),
            $"Put on sale from the entry did not show the platform's read-back. {host.ServerErrors}");
        Assert.Equal(["p-cola:Active"], Writes(menu));

        // Back on the branch screen, the card's link opens the connection's own menu, with the menu link still current.
        await browser.NavigateAsync(new Uri(host.BaseAddress, "/platform-management"), ct);
        Assert.True(await browser.WaitForAsync(BranchScreenReady, Wait, ct), $"The branch screen did not load. {host.ServerErrors}");
        await AssertSidebarPlatformsAsync(browser, [branches, menuLink], branches, ct);
        await FollowByKeyboardAsync(browser, $"[data-menu-link][href=\"{connectionPath}\"]", ct);
        Assert.True(await browser.WaitForAsync(MenuReady, Wait, ct), $"The card's link did not show the menu. {host.ServerErrors}");
        Assert.Equal(connectionPath, await browser.EvaluateAsync<string>("location.pathname", ct));
        await AssertSidebarPlatformsAsync(browser, [branches, menuLink], menuLink, ct);
        Assert.Equal("active", await browser.EvaluateAsync<string>("document.querySelector('[data-product-id=\"p-cola\"]').dataset.status", ct));
        Assert.Null(host.ServerErrors);
    }

    // The store status screen carries the name of its sidebar link, "Store status", as its heading and in the tab's title, in
    // Turkish, English, Arabic (right to left) and Russian, at desktop and phone widths, with the heading whole on screen.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheBranchScreen_IsTitledLikeItsSidebarLink_InEveryLanguage_AtDesktopAndPhoneWidths(string culture, string direction, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px";
        await using var host = await StartHostAsync(Menu(), ct);
        await using var browser = await OpenAsync(host, "/platform-management", culture, width, theme, ct, ready: BranchScreenReady);
        var branches = Resource(culture, "Layout.PlatformManagement");

        var screen = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const width = document.documentElement.clientWidth;
              const h1s = [...document.querySelectorAll('h1')];
              const r = h1s[0].getBoundingClientRect();
              return {
                dir: document.documentElement.getAttribute('dir') || 'ltr',
                overflow: document.documentElement.scrollWidth > width,
                h1s: h1s.map(h => h.textContent.trim()),
                title: document.title,
                onScreen: r.left >= 0 && r.right <= width && r.width > 0 && h1s[0].scrollWidth <= h1s[0].clientWidth
              };
            })()
            """, ct);
        Assert.Equal(direction, screen.GetProperty("dir").GetString());
        Assert.Equal([branches], screen.GetProperty("h1s").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal($"{branches} - Wasla", screen.GetProperty("title").GetString());
        Assert.True(screen.GetProperty("onScreen").GetBoolean(), $"{label}: the heading is cut or off screen.");
        Assert.False(screen.GetProperty("overflow").GetBoolean(), $"{label}: the branch screen scrolls sideways.");
        await AssertSidebarPlatformsAsync(browser, [branches, Resource(culture, "PlatformMenu.Title")], branches, ct);
        Assert.Null(host.ServerErrors);
    }

    public static TheoryData<string, string, string, int> SidebarLayouts() => new()
    {
        { "tr-TR", "ltr", "light", 1280 },
        { "ar-SA", "rtl", "dark", 1280 },
        { "en-US", "ltr", "dark", 390 },
        { "ar-SA", "rtl", "light", 390 },
        { "ru-RU", "ltr", "light", 390 }
    };

    // The owner's sidebar, in order: Operations with its heading; Store status and Menu and products as two links of their
    // own, without a heading, a rule below them; Receipt printing (Devices, Printing setup, Receipt and printer settings);
    // "Setup and settings", closed, Platform connections first and Logout last. Tab walks Reports, Store status, Menu and
    // products, Devices. At desktop width the sidebar collapses to the rail with the same links as named icons and one
    // rule between groups; at phone width the drawer opens by keyboard on the reading direction's start side. The selected
    // link (Store status) carries no edge: its icon fills its awning and door with the Wasla orange under the dark
    // outline, the window and every other link's icon stay unfilled, and its icon and label sit where an unselected
    // link's do (owner's choice of 2026-12-14), open, on the rail and in the drawer. With forced colours on (a Windows
    // contrast theme), on the rail and in the drawer, the selected link is a system-colour block with its icon drawn in
    // it, and keyboard focus is a ring of another colour with a gap, on an unselected link and on the selected one.
    [Theory]
    [MemberData(nameof(SidebarLayouts))]
    public async Task TheSidebar_PutsStoreStatusAndMenuUnderOperations_ExpandedCollapsedAndInTheDrawer_ByKeyboard(string culture, string direction, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px";
        var phone = width < 992;
        await using var host = await StartHostAsync(Menu(), ct);
        await using var browser = await OpenAsync(host, "/platform-management", culture, width, theme, ct, ready: BranchScreenReady);
        string R(string key) => Resource(culture, key);

        if (phone)
        {
            await FocusAsync(browser, "#tenantNavOpen", ct);
            await browser.PressKeyAsync("Enter", shift: false, ct);
            Assert.True(await browser.WaitForAsync(
                    "document.body.classList.contains('wasla-nav-open') && document.getElementById('tenantNavOpen').getAttribute('aria-expanded') === 'true' && (r => r.width > 0 && r.left >= -1 && r.right <= document.documentElement.clientWidth + 1)(document.getElementById('app-sidebar-tenant').getBoundingClientRect())",
                    Wait, ct),
                $"{label}: Enter did not open the drawer fully on screen.");
        }

        var sidebar = await SidebarAsync(browser, ct);
        Assert.Equal(direction, sidebar.GetProperty("dir").GetString());
        Assert.Equal(["operations", "platforms", "receipt-printing", "setup"], sidebar.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("key").GetString()));
        var groups = sidebar.GetProperty("groups").EnumerateArray().ToDictionary(g => g.GetProperty("key").GetString()!);
        Assert.Equal(R("Navigation.Group.Operations"), groups["operations"].GetProperty("heading").GetString());
        Assert.Equal(
            [R("Layout.Dashboard"), R("Layout.Orders"), R("Layout.LiveScreen"), R("Layout.Reports")],
            groups["operations"].GetProperty("links").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(JsonValueKind.Null, groups["platforms"].GetProperty("heading").ValueKind);
        Assert.Equal([R("Layout.PlatformManagement"), R("PlatformMenu.Title")], groups["platforms"].GetProperty("links").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal([R("Layout.PlatformManagement")], sidebar.GetProperty("current").EnumerateArray().Select(e => e.GetString()));
        Assert.True(groups["platforms"].GetProperty("ruleBelow").GetBoolean(), $"{label}: no rule below Store status and Menu and products.");
        Assert.Equal(R("Navigation.Group.ReceiptPrinting"), groups["receipt-printing"].GetProperty("heading").GetString());
        Assert.Equal(
            [R("PrintBridge.NavDevices"), R("PrintBridge.NavSetup"), R("Navigation.ReceiptPrinterSettings")],
            groups["receipt-printing"].GetProperty("links").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(R("Navigation.Group.SetupAndSettings"), groups["setup"].GetProperty("heading").GetString());
        Assert.Equal(
            [R("Layout.PlatformConnections"), R("Layout.Branches"), R("Navigation.UserSettings"), R("Navigation.OrderSettings"), R("Navigation.AccountSettings"), R("Account.Logout")],
            groups["setup"].GetProperty("links").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("false", sidebar.GetProperty("setupExpanded").GetString());
        Assert.True(sidebar.GetProperty("iconsAtStart").GetBoolean(), $"{label}: an icon is not at the reading direction's start of its text.");
        Assert.True(sidebar.GetProperty("inside").GetBoolean(), $"{label}: a link is outside the sidebar or the screen.");
        if (phone)
            Assert.True(sidebar.GetProperty("atStartSide").GetBoolean(), $"{label}: the drawer is not on the reading direction's start side.");
        AssertSelectedIcon(await SelectedIconAsync(browser, ct), label);

        // Tab from Reports: Store status, Menu and products, then Devices.
        await FocusAsync(browser, "#app-sidebar-tenant a[href=\"/reports\"]", ct);
        foreach (var expected in new[] { "/platform-management", "/platform-management/menu", "/print-bridge/devices" })
        {
            await browser.PressKeyAsync("Tab", shift: false, ct);
            Assert.Equal(expected, await browser.EvaluateAsync<string>("document.activeElement.getAttribute('href') || ''", ct));
        }

        if (phone)
        {
            await AssertForcedColorsSelectionAsync(browser, label + " drawer", ct);
            Assert.Null(host.ServerErrors);
            return;
        }

        // Collapse with the real control, by keyboard: the same links, named and drawn as icons, and one rule between groups.
        await FocusAsync(browser, "#tenantSidebarToggle", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
                "document.body.classList.contains('sidebar-collapsed') && document.getElementById('app-sidebar-tenant').getBoundingClientRect().width <= 69",
                Wait, ct),
            $"{label}: the sidebar did not collapse.");
        Assert.True(await browser.WaitForAsync(
                "[...document.querySelectorAll('[data-wasla-nav-group=\"platforms\"] a')].every(a => a.getBoundingClientRect().width > 0)", Wait, ct),
            $"{label}: the rail does not draw Store status and Menu and products.");
        var rail = await SidebarAsync(browser, ct);
        Assert.True(rail.GetProperty("inside").GetBoolean(), $"{label}: a link is outside the rail.");
        var railGroups = rail.GetProperty("groups").EnumerateArray().ToDictionary(g => g.GetProperty("key").GetString()!);
        Assert.False(railGroups["platforms"].GetProperty("ruleBelow").GetBoolean(), $"{label}: the rail draws two rules below Store status and Menu and products.");
        Assert.True(railGroups["receipt-printing"].GetProperty("ruleAbove").GetBoolean(), $"{label}: the rail draws no rule above Receipt printing.");
        Assert.True(railGroups["platforms"].GetProperty("ruleAbove").GetBoolean(), $"{label}: the rail draws no rule above Store status.");
        var names = (await browser.AccessibleNodesAsync("[data-wasla-nav-group=\"platforms\"] a", ct)).Select(n => n.Name).ToList();
        Assert.Equal([R("Layout.PlatformManagement"), R("PlatformMenu.Title")], names);
        await browser.MoveMouseAsync(1, 1, ct);
        AssertSelectedIcon(await SelectedIconAsync(browser, ct), label + " rail");
        await AssertForcedColorsSelectionAsync(browser, label + " rail", ct);
        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// Forced colours, emulated with the system scheme of the test's theme. The browser drops the stone and the orange
    /// fill there, so the selected link (Store status) needs a mark of its own: a block of the system selection colour,
    /// at least 3:1 against the sidebar, with the icon drawn in it rather than hidden. Keyboard focus is first on an
    /// unselected link (Menu and products), then on the selected one: each time a solid ring of another colour, at least
    /// 3:1 against the sidebar, with a gap between it and the link, and no selection block of its own.
    /// </summary>
    private static async Task AssertForcedColorsSelectionAsync(HeadlessChromium browser, string label, CancellationToken ct)
    {
        await browser.SetForcedColorsAsync("active", ct);
        Assert.True(await browser.WaitForAsync("matchMedia('(forced-colors: active)').matches", Wait, ct), $"{label}: forced colours did not turn on.");
        await FocusAsync(browser, "#app-sidebar-tenant a[href=\"/platform-management\"]", ct);
        await browser.PressKeyAsync("Tab", shift: false, ct);
        Assert.True(await browser.WaitForAsync(SidebarSettled, Wait, ct), $"{label}: the sidebar's transitions did not end.");
        var apart = await ForcedColorsSelectionAsync(browser, ct);
        Assert.Equal("/platform-management/menu", apart.GetProperty("focused").GetString());
        AssertForcedSelectionMark(apart, $"{label} forced colours, focus on another link");
        Assert.Equal(0, apart.GetProperty("focusedBlock").GetDouble());

        await browser.PressKeyAsync("Tab", shift: true, ct);
        Assert.True(await browser.WaitForAsync(SidebarSettled, Wait, ct), $"{label}: the sidebar's transitions did not end.");
        var together = await ForcedColorsSelectionAsync(browser, ct);
        Assert.Equal("/platform-management", together.GetProperty("focused").GetString());
        AssertForcedSelectionMark(together, $"{label} forced colours, focus on the selected link");
    }

    // No transition is running in the sidebar (the links fade their background and ring in), so a screenshot shows the
    // colours the links end with.
    private const string SidebarSettled =
        "document.getElementById('app-sidebar-tenant').getAnimations({ subtree: true }).every(a => a.playState !== 'running' || a.effect.getComputedTiming().iterations === Infinity)";

    private static void AssertForcedSelectionMark(JsonElement seen, string label)
    {
        Assert.True(seen.GetProperty("selectedBlock").GetDouble() >= 0.9, $"{label}: the selected link is not a selection-colour block: {seen}");
        Assert.True(seen.GetProperty("markOnSidebar").GetDouble() >= 3, $"{label}: the selection block is below 3:1 against the sidebar: {seen}");
        Assert.Equal(0, seen.GetProperty("othersBlock").GetDouble());
        Assert.True(seen.GetProperty("iconInk").GetInt32() > 0 && seen.GetProperty("iconPaper").GetInt32() > 0, $"{label}: the selected icon is not drawn in the block: {seen}");
        Assert.True(seen.GetProperty("iconOnMark").GetDouble() >= 3, $"{label}: the selected icon is below 3:1 on the block: {seen}");
        Assert.Equal("none", seen.GetProperty("fillLayer").GetString());
        Assert.Equal("solid", seen.GetProperty("ringStyle").GetString());
        Assert.True(seen.GetProperty("ringWidth").GetDouble() >= 2, $"{label}: the focus ring is thinner than 2px: {seen}");
        Assert.True(seen.GetProperty("ringOnSidebar").GetDouble() >= 3, $"{label}: the focus ring is below 3:1 against the sidebar: {seen}");
        Assert.False(seen.GetProperty("ringIsMarkColour").GetBoolean(), $"{label}: the focus ring has the selection colour: {seen}");
        Assert.True(seen.GetProperty("ringDrawn").GetBoolean(), $"{label}: no focus ring is drawn around the focused link: {seen}");
        Assert.False(seen.GetProperty("gapIsMarkColour").GetBoolean(), $"{label}: the focus ring touches a selection-colour block: {seen}");
        Assert.Equal("none", seen.GetProperty("focusShadow").GetString());
    }

    /// <summary>
    /// The sidebar under forced colours as the browser draws it, from a screenshot: the share of the selected link's
    /// pixels (away from its corners, icon and label) in the system selection colour, the same for the other shown
    /// links, the selected icon's ink and the selection-colour gaps inside the ink's box, and the focused
    /// link's ring above its top edge and the gap inside the ring. System colours are read from probes that keep them.
    /// </summary>
    private static async Task<JsonElement> ForcedColorsSelectionAsync(HeadlessChromium browser, CancellationToken ct)
    {
        var png = Convert.ToBase64String(await browser.CaptureScreenshotAsync(ct));
        return await browser.EvaluateAsync<JsonElement>($$"""
            (async () => {
              {{TenantDarkModeBrowserTests.Library}}
              const image = new Image();
              image.src = 'data:image/png;base64,{{png}}';
              await image.decode();
              const sheet = document.createElement('canvas');
              sheet.width = image.width; sheet.height = image.height;
              const g = sheet.getContext('2d', { willReadFrequently: true });
              g.drawImage(image, 0, 0);
              const k = image.width / window.innerWidth;
              const px = (x, y) => g.getImageData(Math.floor(x * k), Math.floor(y * k), 1, 1).data;
              const system = (property, value) => {
                const p = document.createElement('span');
                p.style.cssText = 'forced-color-adjust: none; ' + property + ': ' + value;
                document.body.appendChild(p);
                const c = parse(getComputedStyle(p)[property === 'color' ? 'color' : 'backgroundColor']);
                p.remove();
                return c;
              };
              const near = (p, c, d) => Math.abs(p[0] - c[0]) <= d && Math.abs(p[1] - c[1]) <= d && Math.abs(p[2] - c[2]) <= d;
              const link = document.querySelector('#app-sidebar-tenant .nav-link.active');
              // The selection colour as painted on the sidebar (a phone's may be translucent).
              const mark = over(system('background-color', 'Highlight'), behind(link.parentElement)), markText = system('color', 'HighlightText');
              const icon = link.querySelector('i');
              const block = a => {
                const r = a.getBoundingClientRect();
                const skip = [...a.querySelectorAll('i, .nav-text')].map(e => e.getBoundingClientRect()).filter(q => q.width > 1);
                let all = 0, marked = 0;
                for (let y = Math.ceil(r.top) + 3; y < Math.floor(r.bottom) - 3; y++)
                  for (let x = Math.ceil(r.left) + 3; x < Math.floor(r.right) - 3; x++) {
                    if (y < 0 || y >= window.innerHeight || skip.some(q => x >= q.left - 1 && x < q.right + 1 && y >= q.top - 1 && y < q.bottom + 1)) continue;
                    all++;
                    if (near(px(x + 0.5, y + 0.5), mark, 8)) marked++;
                  }
                return all ? marked / all : 0;
              };
              const others = [...document.querySelectorAll('#app-sidebar-tenant .sidebar-menu a.nav-link:not(.active)')].filter(a => a.getBoundingClientRect().width > 0);
              const box = icon.getBoundingClientRect();
              let iconInk = 0, iconPaper = 0;
              // The icon's ink, and the selection colour inside the ink's own box: the store icon's awning, door and
              // window leave gaps there, which a plate of one colour behind the glyph would cover.
              let left = Infinity, top = Infinity, right = -Infinity, bottom = -Infinity;
              for (let y = Math.floor(box.top); y < box.bottom; y++)
                for (let x = Math.floor(box.left); x < box.right; x++)
                  if (near(px(x + 0.5, y + 0.5), markText, 40)) {
                    iconInk++;
                    left = Math.min(left, x); right = Math.max(right, x + 1); top = Math.min(top, y); bottom = Math.max(bottom, y + 1);
                  }
              for (let y = top; y < bottom; y++)
                for (let x = left; x < right; x++)
                  if (near(px(x + 0.5, y + 0.5), mark, 8)) iconPaper++;
              const focused = document.activeElement, fs = getComputedStyle(focused), fr = focused.getBoundingClientRect();
              const ring = parse(fs.outlineColor), offset = parseFloat(fs.outlineOffset), width = parseFloat(fs.outlineWidth);
              const cx = fr.left + fr.width / 2;
              let ringPixels = 0;
              for (let x = Math.round(cx) - 4; x <= Math.round(cx) + 4; x++)
                if (near(px(x + 0.5, fr.top - offset - width / 2), ring, 40)) ringPixels++;
              return {
                focused: focused.getAttribute('href') || '',
                selectedBlock: block(link), othersBlock: Math.max(0, ...others.map(block)), focusedBlock: focused === link ? 0 : block(focused),
                markOnSidebar: ratio(mark, behind(link.parentElement)), iconOnMark: ratio(markText, mark),
                iconInk, iconPaper, fillLayer: getComputedStyle(icon, '::after').display,
                ringStyle: fs.outlineStyle, ringWidth: width, ringOnSidebar: ratio(ring, behind(focused.parentElement)),
                ringIsMarkColour: near(ring, mark, 8), ringDrawn: ringPixels >= 5,
                gapIsMarkColour: offset >= 1 && near(px(cx, fr.top - offset / 2), mark, 8), focusShadow: fs.boxShadow
              };
            })()
            """, ct);
    }

    private static void AssertSelectedIcon(JsonElement icon, string label)
    {
        Assert.Equal("0px 0px none", icon.GetProperty("edge").GetString());
        Assert.Equal(icon.GetProperty("plainPlace").GetString(), icon.GetProperty("place").GetString());
        Assert.Equal("page", icon.GetProperty("current").GetString());
        Assert.Equal(icon.GetProperty("fillToken").GetString(), icon.GetProperty("fill").GetString());
        Assert.True(icon.GetProperty("awning").GetInt32() > 0, $"{label}: the selected Store status icon's awning is not orange: {icon}");
        Assert.True(icon.GetProperty("door").GetInt32() > 0, $"{label}: the selected Store status icon's door is not orange: {icon}");
        Assert.Equal(0, icon.GetProperty("window").GetInt32());
        Assert.Equal(0, icon.GetProperty("outsideTheIcon").GetInt32());
        Assert.True(icon.GetProperty("outline").GetInt32() > 0, $"{label}: the selected icon lost its outline: {icon}");
    }

    /// <summary>
    /// The selected sidebar link (Store status) as the browser draws it: its edge, where its icon and label sit in it next
    /// to an unselected link, and, from a screenshot, the pixels of the icon fill colour in the store icon's awning, door
    /// and window, and anywhere else among the sidebar's links. The icon's parts are found from its ink box (the glyph is
    /// 16 units wide; its ink spans 0 to 16 across and 1 to 16 down).
    /// </summary>
    private static async Task<JsonElement> SelectedIconAsync(HeadlessChromium browser, CancellationToken ct)
    {
        var png = Convert.ToBase64String(await browser.CaptureScreenshotAsync(ct));
        return await browser.EvaluateAsync<JsonElement>($$"""
            (async () => {
              {{TenantDarkModeBrowserTests.Library}}
              const image = new Image();
              image.src = 'data:image/png;base64,{{png}}';
              await image.decode();
              const sheet = document.createElement('canvas');
              sheet.width = image.width; sheet.height = image.height;
              const g = sheet.getContext('2d', { willReadFrequently: true });
              g.drawImage(image, 0, 0);
              const k = image.width / window.innerWidth;
              const px = (x, y) => g.getImageData(Math.floor(x * k), Math.floor(y * k), 1, 1).data;
              const link = document.querySelector('#app-sidebar-tenant .nav-link.active');
              const icon = link.querySelector('i');
              const plain = [...document.querySelectorAll('#app-sidebar-tenant .wasla-sidebar-nav-main a.nav-link:not(.active)')].find(a => a.getBoundingClientRect().width > 0);
              const rtl = document.documentElement.dir === 'rtl';
              const place = a => {
                const l = a.getBoundingClientRect(), i = a.querySelector('i').getBoundingClientRect(), t = a.querySelector('.nav-text').getBoundingClientRect();
                const start = r => Math.round(rtl ? l.right - r.right : r.left - l.left);
                return [start(i), Math.round(i.top - l.top), t.width > 1 ? start(t) : 'hidden'].join(',');
              };
              const s = getComputedStyle(link);
              const fill = getComputedStyle(icon, '::after').backgroundColor;
              const probe = document.createElement('span'); probe.style.color = 'var(--wasla-sidebar-icon-fill)'; document.body.appendChild(probe);
              const fillToken = getComputedStyle(probe).color; probe.remove();
              const f = parse(fill), bg = behind(link), ink = parse(getComputedStyle(icon).color);
              const near = (p, c, d) => Math.abs(p[0] - c[0]) <= d && Math.abs(p[1] - c[1]) <= d && Math.abs(p[2] - c[2]) <= d;
              const orange = p => near(p, f, 24);
              // The icon's ink: everything in its box that is not the link's own background.
              const box = icon.getBoundingClientRect();
              let left = Infinity, top = Infinity, right = -Infinity, bottom = -Infinity, outline = 0;
              for (let y = Math.floor(box.top); y < box.bottom; y++)
                for (let x = Math.floor(box.left); x < box.right; x++) {
                  const p = px(x + 0.5, y + 0.5);
                  if (near(p, bg, 12)) continue;
                  left = Math.min(left, x); right = Math.max(right, x + 1); top = Math.min(top, y); bottom = Math.max(bottom, y + 1);
                  if (near(p, ink, 40)) outline++;
                }
              let awning = 0, door = 0, pane = 0, outsideTheIcon = 0;
              for (let y = Math.floor(box.top); y < box.bottom; y++)
                for (let x = Math.floor(box.left); x < box.right; x++) {
                  if (!orange(px(x + 0.5, y + 0.5))) continue;
                  const gx = (x + 0.5 - left) / (right - left) * 16, gy = 1 + (y + 0.5 - top) / (bottom - top) * 15;
                  if (gy < 7.5) awning++;
                  else if (gx > 3.5 && gx < 7.5 && gy > 9.5) door++;
                  else if (gx > 9.5 && gx < 12.5 && gy > 9.5 && gy < 13.5) pane++;
                }
              // Orange anywhere else among the sidebar's links (the other icons and labels).
              for (const a of [...document.querySelectorAll('#app-sidebar-tenant .wasla-sidebar-nav-main a.nav-link')].filter(a => a !== link && a.getBoundingClientRect().width > 0)) {
                const r = a.getBoundingClientRect();
                for (let y = Math.floor(r.top) + 1; y < r.bottom - 1; y++)
                  for (let x = Math.floor(r.left) + 1; x < r.right - 1; x++)
                    if (y >= 0 && y < window.innerHeight && orange(px(x + 0.5, y + 0.5))) outsideTheIcon++;
              }
              for (let y = Math.floor(box.top); y < box.bottom; y++)
                for (const x of [Math.floor(box.left) - 2, Math.floor(box.left) - 1, Math.ceil(box.right), Math.ceil(box.right) + 1])
                  if (orange(px(x + 0.5, y + 0.5))) outsideTheIcon++;
              return {
                edge: s.borderInlineStartWidth + ' ' + s.borderInlineEndWidth + ' ' + s.boxShadow,
                place: place(link), plainPlace: place(plain), current: link.getAttribute('aria-current'),
                fill, fillToken, awning, door, window: pane, outline, outsideTheIcon
              };
            })()
            """, ct);
    }

    /// <summary>The sidebar's groups in order with their heading, link names and rules, and where icons and links sit.</summary>
    private static Task<JsonElement> SidebarAsync(HeadlessChromium browser, CancellationToken ct) =>
        browser.EvaluateAsync<JsonElement>("""
            (() => {
              const sidebar = document.getElementById('app-sidebar-tenant');
              const box = sidebar.getBoundingClientRect();
              const rtl = document.documentElement.dir === 'rtl';
              const width = document.documentElement.clientWidth;
              const line = (e, side) => parseFloat(getComputedStyle(e)['border' + side + 'Width']) > 0 && getComputedStyle(e)['border' + side + 'Style'] !== 'none';
              const items = [...sidebar.querySelectorAll('.wasla-sidebar-nav-main > li')];
              const shown = [...sidebar.querySelectorAll('.wasla-sidebar-nav-main a.nav-link')].filter(a => a.getBoundingClientRect().width > 0);
              return {
                dir: document.documentElement.getAttribute('dir') || 'ltr',
                groups: items.map(li => {
                  const label = li.querySelector(':scope > .wasla-sidebar-group__label');
                  const toggle = li.querySelector(':scope > .wasla-sidebar-group__toggle .nav-text');
                  return {
                    key: li.dataset.waslaNavGroup,
                    heading: label ? label.textContent.trim() : (toggle ? toggle.textContent.trim() : null),
                    links: [...li.querySelectorAll('.nav-link')].map(l => l.textContent.trim()),
                    ruleAbove: line(li, 'Top'),
                    ruleBelow: line(li, 'Bottom')
                  };
                }),
                current: [...sidebar.querySelectorAll('.nav-link[aria-current="page"]')].map(a => a.textContent.trim()),
                setupExpanded: document.getElementById('tenantSetupNavToggle').getAttribute('aria-expanded'),
                iconsAtStart: shown.every(a => {
                  const i = a.querySelector('i').getBoundingClientRect(), t = a.querySelector('.nav-text').getBoundingClientRect();
                  return t.width <= 1 || (rtl ? i.left >= t.right - 1 : i.right <= t.left + 1);
                }),
                inside: shown.every(a => { const r = a.getBoundingClientRect(); return r.left >= box.left - 1 && r.right <= box.right + 1 && r.left >= 0 && r.right <= width; }),
                atStartSide: rtl ? box.right >= width - 1 : box.left <= 1
              };
            })()
            """, ct);

    // With two connections whose platform offers menu management, the entry shows the first one's menu (Yemeksepeti,
    // in the platforms' order) and a link to each one's menu; the other's link opens it, marked current. Without such a
    // connection the entry shows its empty state. Read in Turkish, English, Arabic (right to left) and Russian, light and
    // dark, desktop and phone widths.
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task ThePlatformChoice_AndTheEmptyState_InEveryLanguage_AtDesktopAndPhoneWidths(string culture, string direction, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px";
        var other = new ScriptedMenuClient(ProviderPlatform.Yemeksepeti);
        other.AddProduct(TenantVisualWebHost.YemeksepetiStoreId, "y-lahmacun", PlatformSaleStatus.Active);
        await using var host = await StartHostAsync(Menu(), ct, other);
        var trendyolPath = $"/platform-management/connections/{await ConnectionIdAsync(host, ct):D}/menu";
        await using var browser = await OpenAsync(host, "/platform-management/menu", culture, width, theme, ct);
        var yemeksepeti = Resource(culture, "Orders.PlatformYemeksepeti");
        var trendyol = Resource(culture, "Orders.PlatformTrendyolGo");

        var entry = await PlatformChoiceAsync(browser, ct);
        Assert.Equal(direction, entry.GetProperty("dir").GetString());
        Assert.False(entry.GetProperty("overflow").GetBoolean(), $"{label}: the page scrolls sideways.");
        Assert.Equal(Resource(culture, "PlatformMenu.Title"), entry.GetProperty("h1").GetString());
        Assert.Equal(Resource(culture, "PlatformMenu.PlatformChoice"), entry.GetProperty("label").GetString());
        Assert.Equal([yemeksepeti, trendyol], entry.GetProperty("names").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["page", null], entry.GetProperty("current").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal([true, false], entry.GetProperty("lined").EnumerateArray().Select(e => e.GetBoolean()));
        Assert.Equal([true, true], entry.GetProperty("looks").EnumerateArray().Select(e => e.GetBoolean()));
        Assert.True(entry.GetProperty("firstAtStart").GetBoolean(), $"{label}: the first platform is not at the line's start.");
        Assert.True(entry.GetProperty("onScreen").GetBoolean(), $"{label}: a platform's link is off screen.");
        Assert.True(entry.GetProperty("contrast").GetDouble() >= 4.5, $"{label}: platform link contrast {entry.GetProperty("contrast").GetDouble():0.00}.");
        Assert.Equal(["y-lahmacun"], entry.GetProperty("rows").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(
            [Resource(culture, "Layout.PlatformManagement"), Resource(culture, "PlatformMenu.Title")],
            entry.GetProperty("sidebar").EnumerateArray().Select(e => e.GetString()));
        var names = (await browser.AccessibleNodesAsync("[data-menu-platforms] a", ct)).Select(n => n.Name).ToList();
        Assert.Equal([yemeksepeti, trendyol], names);

        // The other platform's link, by keyboard.
        await FollowByKeyboardAsync(browser, $"[data-menu-platforms] a[href=\"{trendyolPath}\"]", ct);
        Assert.True(await browser.WaitForAsync(MenuReady, Wait, ct), $"{label}: Trendyol GO's menu did not open. {host.ServerErrors}");
        var chosen = await PlatformChoiceAsync(browser, ct);
        Assert.Equal(trendyolPath, await browser.EvaluateAsync<string>("location.pathname", ct));
        Assert.Equal([null, "page"], chosen.GetProperty("current").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal([false, true], chosen.GetProperty("lined").EnumerateArray().Select(e => e.GetBoolean()));
        Assert.Equal([true, true], chosen.GetProperty("looks").EnumerateArray().Select(e => e.GetBoolean()));
        Assert.Equal(["p-ayran", "p-cola", "p-soup", "p-icli"], chosen.GetProperty("rows").EnumerateArray().Select(e => e.GetString()));
        Assert.False(chosen.GetProperty("overflow").GetBoolean(), $"{label}: Trendyol GO's menu scrolls sideways.");

        // No connection whose menu can be opened: the empty state, and no menu script.
        await DeactivateConnectionsAsync(host, ct);
        await browser.NavigateAsync(new Uri(host.BaseAddress, "/platform-management/menu"), ct);
        Assert.True(await browser.WaitForAsync("document.readyState === 'complete' && !!document.querySelector('[data-menu-no-connection]')", Wait, ct),
            $"{label}: no empty state. {host.ServerErrors}");
        var empty = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              const state = document.querySelector('[data-menu-no-connection]');
              const width = document.documentElement.clientWidth;
              const link = state.querySelector('a');
              const r = link.getBoundingClientRect();
              return {
                overflow: document.documentElement.scrollWidth > width,
                title: state.querySelector('h2').textContent.trim(),
                copy: state.querySelector('.wasla-empty__copy').textContent.trim(),
                link: link.textContent.trim(),
                linkHref: link.getAttribute('href'),
                linkOnScreen: r.left >= 0 && r.right <= width && r.width > 0,
                contrast: Math.min(ratio(parse(getComputedStyle(state.querySelector('h2')).color), behind(state.querySelector('h2'))),
                                   ratio(parse(getComputedStyle(state.querySelector('.wasla-empty__copy')).color), behind(state.querySelector('.wasla-empty__copy')))),
                script: !!window.waslaPlatformMenuOptions,
                current: [...document.querySelectorAll('[data-wasla-nav-group="platforms"] a[aria-current="page"]')].map(a => a.textContent.trim())
              };
            })()
            """, ct);
        Assert.False(empty.GetProperty("overflow").GetBoolean(), $"{label}: the empty state scrolls sideways.");
        Assert.Equal(Resource(culture, "PlatformMenu.NoConnection.Title"), empty.GetProperty("title").GetString());
        Assert.Equal(Resource(culture, "PlatformMenu.NoConnection.Body"), empty.GetProperty("copy").GetString());
        Assert.Equal(Resource(culture, "Layout.PlatformConnections"), empty.GetProperty("link").GetString());
        Assert.Equal("/platform-connections", empty.GetProperty("linkHref").GetString());
        Assert.True(empty.GetProperty("linkOnScreen").GetBoolean(), $"{label}: the Platform Connections link is off screen.");
        Assert.True(empty.GetProperty("contrast").GetDouble() >= 4.5, $"{label}: empty state contrast {empty.GetProperty("contrast").GetDouble():0.00}.");
        Assert.False(empty.GetProperty("script").GetBoolean(), $"{label}: the empty state loaded the menu's script.");
        Assert.Equal([Resource(culture, "PlatformMenu.Title")], empty.GetProperty("current").EnumerateArray().Select(e => e.GetString()));
        Assert.Null(host.ServerErrors);
    }

    private const string MenuReady = "document.readyState === 'complete' && !!window.bootstrap && !!window.waslaPlatformMenuOptions";

    private const string BranchScreenReady = "document.readyState === 'complete' && !!window.bootstrap && !!window.waslaPlatformBranchOptions";

    /// <summary>The Platforms group's link names in order, and the one link marked as the current page.</summary>
    private static async Task AssertSidebarPlatformsAsync(HeadlessChromium browser, string[] links, string current, CancellationToken ct)
    {
        var group = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const links = [...document.querySelectorAll('[data-wasla-nav-group="platforms"] a.nav-link')];
              return {
                links: links.map(a => a.textContent.trim()),
                current: links.filter(a => a.getAttribute('aria-current') === 'page' && a.classList.contains('active')).map(a => a.textContent.trim())
              };
            })()
            """, ct);
        Assert.Equal(links, group.GetProperty("links").EnumerateArray().Select(e => e.GetString()!));
        Assert.Equal([current], group.GetProperty("current").EnumerateArray().Select(e => e.GetString()!));
    }

    /// <summary>The choice of platform as the page shows it, with the menu's rows and the sidebar's Platforms links.</summary>
    private static Task<JsonElement> PlatformChoiceAsync(HeadlessChromium browser, CancellationToken ct) =>
        browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              const width = document.documentElement.clientWidth;
              const rtl = document.documentElement.dir === 'rtl';
              const nav = document.querySelector('[data-menu-platforms]');
              const links = [...nav.querySelectorAll('a')];
              const boxes = links.map(a => a.getBoundingClientRect());
              return {
                dir: document.documentElement.getAttribute('dir') || 'ltr',
                overflow: document.documentElement.scrollWidth > width,
                h1: document.querySelector('h1').textContent.trim(),
                label: nav.getAttribute('aria-label'),
                names: links.map(a => a.textContent.trim()),
                current: links.map(a => a.getAttribute('aria-current')),
                // The accent line under the current platform only (its own border, never colour alone).
                lined: links.map(a => parse(getComputedStyle(a).borderBottomColor)[3] > 0),
                // The current one in the page's text colour and bold, the others in its quieter text colour, as the
                // panel's title and read time are: not the theme's link colour.
                looks: links.map(a => {
                  const look = getComputedStyle(a);
                  const like = getComputedStyle(document.querySelector(a.getAttribute('aria-current') ? '.wasla-menu__head-title' : '.wasla-menu__read-at')).color;
                  return look.color === like && (Number(look.fontWeight) >= 700) === !!a.getAttribute('aria-current');
                }),
                firstAtStart: rtl ? boxes[0].right > boxes[1].right : boxes[0].left < boxes[1].left,
                onScreen: boxes.every(r => r.left >= 0 && r.right <= width),
                contrast: Math.min(...links.map(a => ratio(parse(getComputedStyle(a).color), behind(a)))),
                rows: [...document.querySelectorAll('[data-menu-product]')].map(r => r.dataset.productId),
                sidebar: [...document.querySelectorAll('[data-wasla-nav-group="platforms"] a.nav-link')].map(a => a.textContent.trim())
              };
            })()
            """, ct);

    /// <summary>Focuses a link and presses Enter, then waits for the new page.</summary>
    private static async Task FollowByKeyboardAsync(HeadlessChromium browser, string selector, CancellationToken ct)
    {
        await browser.EvaluateAsync<bool>("(window.__leaving = true, true)", ct);
        await FocusAsync(browser, selector, ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        await browser.WaitForNavigationAsync("__leaving", ct);
    }

    private static async Task DeactivateConnectionsAsync(TenantVisualWebHost host, CancellationToken ct)
    {
        await using var db = await host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        foreach (var connection in await db.PlatformConnections.ToListAsync(ct))
            connection.IsActive = false;
        await db.SaveChangesAsync(ct);
    }

    private static async Task WaitFollowingStoppedAsync(HeadlessChromium browser, CancellationToken ct)
    {
        for (var i = 0; i < 6; i++)
        {
            await WaitChecksSettledAsync(browser, ct);
            var checks = await browser.EvaluateAsync<int>("window.__checks", ct);
            if (!await browser.WaitForAsync($"window.__checks > {checks}", TimeSpan.FromSeconds(7), ct))
                return;
        }

        Assert.Fail("The page kept checking past its limit.");
    }

    /// <summary>Waits until no check the page started is still on its way.</summary>
    private static async Task WaitChecksSettledAsync(HeadlessChromium browser, CancellationToken ct) =>
        Assert.True(await browser.WaitForAsync("window.__checksDone === window.__checks", Wait, ct), "A check never finished.");

    /// <summary>
    /// The menu with Mercimek Çorbası's take-off-sale awaiting verification (its write timed out). The caller owns the
    /// host and the browser only once this returns, so a failed step disposes both before the failure propagates; a
    /// browser left running would keep the test run from ending.
    /// </summary>
    private static async Task<(TenantVisualWebHost Host, ScriptedMenuClient Menu, HeadlessChromium Browser)> StartAwaitingSoupAsync(
        string culture, int width, string? extraScript, CancellationToken ct)
    {
        var menu = Menu();
        menu.OnWrite = (_, _, _) => Task.FromResult(PlatformCommandTestKit.TimedOut);
        var host = await StartHostAsync(menu, ct);
        try
        {
            var path = $"/platform-management/connections/{await ConnectionIdAsync(host, ct):D}/menu";
            var browser = await OpenAsync(host, path, culture, width, "light", ct, extraScript);
            await browser.SetUpAsync(async started =>
            {
                const string soupOff = "[data-product-id=\"p-soup\"] [data-product-action=\"passive\"]";
                await FocusAsync(started, soupOff, ct);
                await started.PressKeyAsync("Enter", shift: false, ct);
                await ConfirmByKeyboardAsync(started, shownBefore: 0, culture, ct);
                Assert.True(await started.WaitForAsync("!!document.querySelector('[data-product-id=\"p-soup\"] [data-command-badge=\"AwaitingVerification\"]')", Wait, ct),
                    $"Awaiting verification was not shown. {host.ServerErrors}");
            });
            return (host, menu, browser);
        }
        catch (Exception failure)
        {
            try
            {
                await host.DisposeAsync();
            }
            catch (Exception cleanUp)
            {
                throw new AggregateException(failure, cleanUp);
            }

            throw;
        }
    }

    /// <param name="other">A second platform's menu client, for a tenant with several menus.</param>
    private static Task<TenantVisualWebHost> StartHostAsync(ScriptedMenuClient menu, CancellationToken ct, ScriptedMenuClient? other = null) =>
        TenantVisualWebHost.StartAsync(
            configuration: new Dictionary<string, string?>
            {
                ["Wasla:PlatformManagement:Enabled"] = "true",
                ["Wasla:PlatformManagement:TenantIds:0"] = TenantVisualWebHost.TenantId.ToString()
            },
            configureServices: services =>
            {
                // Trendyol GO's branch client only: these tests follow the Trendyol GO card and menu, and the Mock
                // Yemeksepeti branch client (WAS-334) would add a second card to the entry page.
                services.RemoveAll<IPlatformStoreClient>();
                services.AddSingleton<IPlatformStoreClient, Wasla.Integrations.Platform.Mock.MockTrendyolYemekStoreClient>();
                services.RemoveAll<IPlatformMenuClient>();
                services.AddSingleton<IPlatformMenuClient>(menu);
                if (other is not null)
                    services.AddSingleton<IPlatformMenuClient>(other);
            });

    /// <summary>Records every non-empty text the menu's live region announces from now on, in window.__said.</summary>
    private static async Task RecordMenuAnnouncementsAsync(HeadlessChromium browser, CancellationToken ct) =>
        Assert.True(await browser.EvaluateAsync<bool>("""
            (() => {
              window.__said = [];
              const region = document.querySelector('[data-menu-announcer]');
              new MutationObserver(() => { const text = region.textContent; if (text) window.__said.push(text); })
                .observe(region, { childList: true, characterData: true, subtree: true });
              return true;
            })()
            """, ct));

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    private static readonly IReadOnlyDictionary<string, string> LongMenuNames =
        new[] { ("corba", "Çorba"), ("ana", "Ana Yemek"), ("tatli", "Tatlı") }
            .SelectMany(s => Enumerable.Range(1, 12).Select(i => ($"p-{s.Item1}-{i}", $"{s.Item2} {i}")))
            .ToDictionary(p => p.Item1, p => p.Item2);

    /// <summary>Three categories of twelve products each: a menu longer than the window at every width.</summary>
    private static ScriptedMenuClient LongMenu()
    {
        var menu = new ScriptedMenuClient(ProviderPlatform.TrendyolYemek);
        foreach (var id in LongMenuNames.Keys)
            menu.AddProduct(Store, id, PlatformSaleStatus.Active);
        menu.OnRead = connection =>
        {
            var statuses = menu.Current(connection).Products.ToDictionary(p => p.Id, p => p.Status);
            PlatformMenuSection Section(string key, string title, int order) => new(
                $"s-{key}", title, PlatformSaleStatus.Active, LongMenuNames.Keys.Where(id => id.StartsWith($"p-{key}-", StringComparison.Ordinal)).ToList(), order);
            return Task.FromResult(PlatformCallResult<PlatformMenu>.Success(new PlatformMenu(
                [Section("corba", "Çorbalar", 1), Section("ana", "Ana Yemekler", 2), Section("tatli", "Tatlılar", 3)],
                LongMenuNames.Select(p => new PlatformMenuProduct(p.Key, p.Value, statuses[p.Key], [], [], Description: null, Price: 100m)).ToList(),
                [],
                [])));
        };
        return menu;
    }

    /// <summary>
    /// The scripted provider: two sections, and a required sauce choice (min 1) whose only free active option is Ayran.
    /// Statuses follow the writes the fake applies.
    /// </summary>
    private static ScriptedMenuClient Menu()
    {
        var menu = new ScriptedMenuClient(ProviderPlatform.TrendyolYemek);
        menu.AddProduct(Store, "p-ayran", PlatformSaleStatus.Active);
        menu.AddProduct(Store, "p-cola", PlatformSaleStatus.Passive);
        menu.AddProduct(Store, "p-soup", PlatformSaleStatus.Active);
        menu.AddProduct(Store, "p-icli", PlatformSaleStatus.Active);
        menu.OnRead = connection =>
        {
            var statuses = menu.Current(connection).Products.ToDictionary(p => p.Id, p => p.Status);
            PlatformMenuProduct Product(string id, decimal? price) => new(id, Names[id], statuses[id], [], [], Description: null, Price: price);
            return Task.FromResult(PlatformCallResult<PlatformMenu>.Success(new PlatformMenu(
                [
                    new PlatformMenuSection("s-drinks", "Soğuk İçecekler", PlatformSaleStatus.Active, ["p-ayran", "p-cola"], 1),
                    new PlatformMenuSection("s-soups", "Çorbalar", PlatformSaleStatus.Active, ["p-soup", "p-icli"], 2)
                ],
                // A price, a reported 0 (a price, not "none") and no price reported.
                [Product("p-ayran", 25m), Product("p-cola", 0m), Product("p-soup", 120m), Product("p-icli", null)],
                [],
                [
                    new PlatformMenuModifierGroup("g-sauce", "Sos", PlatformSaleStatus.Unknown,
                        [
                            new PlatformMenuModifierOption("p-ayran", "Ayran", statuses["p-ayran"], 0m),
                            new PlatformMenuModifierOption("p-cola", "Cola", statuses["p-cola"], 5m)
                        ],
                        Min: 1, Max: 1)
                ])));
        };
        return menu;
    }

    private static IReadOnlyList<string> Writes(ScriptedMenuClient menu) =>
        menu.Calls.Where(c => c.Kind == "product-write").Select(c => $"{c.Target}:{c.Status}").ToList();

    private sealed record ActionState(bool Disabled, string DescribedBy);

    /// <summary>Both actions of the soup row: whether each waits, and the text that describes why.</summary>
    private static async Task<List<ActionState>> SoupActionsAsync(HeadlessChromium browser, CancellationToken ct) =>
        (await browser.EvaluateAsync<JsonElement>("""
            [...document.querySelectorAll('[data-product-id="p-soup"] [data-product-action]')].map(b => ({
              disabled: b.getAttribute('aria-disabled') === 'true',
              describedBy: ((b.getAttribute('aria-describedby') && document.getElementById(b.getAttribute('aria-describedby'))) || { textContent: '' }).textContent
            }))
            """, ct))
        .EnumerateArray()
        .Select(a => new ActionState(a.GetProperty("disabled").GetBoolean(), a.GetProperty("describedBy").GetString() ?? ""))
        .ToList();

    /// <summary>What the Worker's verification read stores when it shows the product (PlatformCommandVerifier).</summary>
    private static async Task VerifyAsTheWorkerAsync(TenantVisualWebHost host, string productId, PlatformTargetStatus shown, CancellationToken ct)
    {
        await using var db = await host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        var now = DateTime.UtcNow;
        var command = await db.PlatformCommands.Where(c => c.ProviderTargetId == productId).OrderByDescending(c => c.DesiredVersion).FirstAsync(ct);
        command.Status = PlatformCommandStatus.Verified;
        command.Outcome = PlatformCommandOutcomes.Verified;
        command.ReadBackStatus = shown;
        command.ReadBackAt = now;
        command.VerificationAttempts++;
        command.NextReadAt = null;
        command.UpdatedAt = now;
        var target = await db.PlatformTargetStates.SingleAsync(t => t.TargetKind == PlatformTargetKind.Product && t.ProviderTargetId == productId, ct);
        target.ObservedStatus = shown;
        target.ObservedAt = now;
        target.Reconciliation = PlatformTargetReconciliation.InSync;
        target.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The product's newest command, as if no Worker read it: its next read is more than the screens' grace overdue.</summary>
    private static async Task OverdueAsWithoutAWorkerAsync(TenantVisualWebHost host, string productId, CancellationToken ct)
    {
        await using var db = await host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        var command = await db.PlatformCommands.Where(c => c.ProviderTargetId == productId).OrderByDescending(c => c.DesiredVersion).FirstAsync(ct);
        command.NextReadAt = DateTime.UtcNow - PlatformCommandWindow.ScreenWaitGrace - TimeSpan.FromSeconds(1);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The entry page as it stands when it did not show both the menu link and the branch card in time: whether the link
    /// is there (and every menu link's address), each branch card's view (its status region, the loading line, its
    /// warning or its notice, and whether a read is under way), and the card reads the browser finished, with their HTTP
    /// status and duration. A read still under way has no finished entry. Read once, after the wait; it changes nothing.
    /// </summary>
    private static async Task<string> EntryPageStateAsync(HeadlessChromium browser, string menuLink, CancellationToken ct)
    {
        try
        {
            return "Page: " + await browser.EvaluateAsync<string>($$"""
                JSON.stringify({
                  at: location.pathname,
                  readyState: document.readyState,
                  msSinceNavigation: Math.round(performance.now()),
                  menuLink: !!document.querySelector({{Js(menuLink)}}),
                  menuLinks: [...document.querySelectorAll('a[data-menu-link]')].map(a => a.getAttribute('href')),
                  cards: [...document.querySelectorAll('[data-branch-card]')].map(card => ({
                    status: !!card.querySelector('[data-branch-status]'),
                    loading: !!card.querySelector('[data-branch-loading]'),
                    warning: card.querySelector('[data-branch-problem]')?.textContent.trim() || null,
                    notice: card.querySelector('.wasla-branch-card__notice')?.textContent.trim() || null,
                    reading: card.getAttribute('aria-busy') === 'true'
                  })),
                  finishedCardReads: performance.getEntriesByType('resource')
                    .filter(e => new URL(e.name).pathname.endsWith('/branch'))
                    .map(e => ({ httpStatus: e.responseStatus ?? null, ms: Math.round(e.duration), startedMs: Math.round(e.startTime) }))
                })
                """, ct);
        }
        catch (InvalidOperationException ex)
        {
            return "Page state unavailable: " + ex.Message;
        }
    }

    private static async Task<Guid> ConnectionIdAsync(TenantVisualWebHost host, CancellationToken ct)
    {
        using var scope = host.Services.CreateScope();
        var connections = await scope.ServiceProvider.GetRequiredService<IPlatformConnectionService>().GetListAsync(TenantVisualWebHost.TenantId, ct);
        return connections.Single(c => c.Platform == FoodPlatform.TrendyolYemek).Id;
    }

    // The "Show" choices' visible names, in their order: All, Off sale, Request under way.
    // The requests being followed (Figma Ö1-D1): whether the list shows, whether it is open, its count and its items.
    private static async Task<JsonElement> RequestsAsync(HeadlessChromium browser, CancellationToken ct) =>
        await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const list = document.querySelector('[data-menu-requests]');
              const items = [...list.querySelectorAll('[data-menu-requests-list] [data-request-product]')];
              return {
                hidden: list.hidden,
                open: list.open,
                count: list.querySelector('[data-menu-requests-count]').textContent.trim(),
                products: items.map(i => i.getAttribute('data-request-product')),
                states: items.map(i => i.querySelector('[data-request-state]').textContent.trim())
              };
            })()
            """, ct);

    private static async Task<IReadOnlyList<string>> ChoiceLabelsAsync(HeadlessChromium browser, CancellationToken ct) =>
        (await browser.EvaluateAsync<JsonElement>("[...document.querySelectorAll('[data-menu-filter-label]')].map(l => l.textContent)", ct))
            .EnumerateArray().Select(e => e.GetString()!).ToList();

    private static async Task FocusAsync(HeadlessChromium browser, string selector, CancellationToken ct)
    {
        var focused = await browser.EvaluateAsync<bool>(
            $"(() => {{ const e = document.querySelector({Js(selector)}); e.scrollIntoView({{ block: 'center', behavior: 'instant' }}); e.focus(); return document.activeElement === e; }})()", ct);
        Assert.True(focused, $"{selector} cannot take focus.");
    }

    /// <summary>The dialog opens on Cancel; Tab moves to the confirm button and Enter presses it.</summary>
    /// <summary>
    /// A real mouse click on an element, scrolled into view: at its centre, or, for <paramref name="emptySpace"/>, at the
    /// first point where nothing inside it is on top, so the element itself receives the click.
    /// </summary>
    private static async Task ClickOnAsync(HeadlessChromium browser, string selector, bool emptySpace, string label, CancellationToken ct,
        bool scrollIntoView = true)
    {
        var point = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const e = document.querySelector({{Js(selector)}});
              if ({{(scrollIntoView ? "true" : "false")}}) e.scrollIntoView({ block: 'center', behavior: 'instant' });
              const r = e.getBoundingClientRect();
              if (!{{(emptySpace ? "true" : "false")}}) {
                const x = r.left + r.width / 2, y = r.top + r.height / 2;
                const hit = document.elementFromPoint(x, y);
                return { found: !!hit && (hit === e || e.contains(hit)), x, y };
              }
              for (let y = r.top + 3; y < r.bottom - 3; y += 3)
                for (let x = r.left + 3; x < r.right - 3; x += 5)
                  if (document.elementFromPoint(x, y) === e) return { found: true, x, y };
              return { found: false, x: 0, y: 0 };
            })()
            """, ct);
        Assert.True(point.GetProperty("found").GetBoolean(), $"{label}: nothing to click on at {selector}.");
        await browser.ClickAtAsync(point.GetProperty("x").GetDouble(), point.GetProperty("y").GetDouble(), ct);
    }

    private static async Task ConfirmByKeyboardAsync(HeadlessChromium browser, int shownBefore, string label, CancellationToken ct)
    {
        Assert.True(await browser.WaitForAsync($"window.__shown === {shownBefore + 1}", Wait, ct), $"{label}: the confirmation did not open.");
        // The dialog ignores an answer in its first 250 ms, so the key that opened it cannot also answer it.
        await Task.Delay(300, ct);
        await browser.PressKeyAsync("Tab", shift: false, ct);
        Assert.True(await browser.WaitForAsync("document.activeElement === document.querySelector('[data-wasla-confirm-accept]')", Wait, ct),
            $"{label}: Tab did not reach the confirm button.");
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync($"window.__hidden === {shownBefore + 1}", Wait, ct), $"{label}: the confirmation did not close.");
    }

    private static async Task<HeadlessChromium> OpenAsync(
        TenantVisualWebHost host, string path, string culture, int width, string theme, CancellationToken ct, string? extraScript = null,
        string ready = MenuReady)
    {
        var browser = await host.BrowserAsync(culture, width, 860, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser checks.");

        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, ct);
            await started.NavigateAsync(new Uri(host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('{TenantThemeKey}', '{theme}'); return true; }})()", ct);
            await started.AddScriptBeforePageScriptsAsync(Instrumentation + (extraScript ?? string.Empty), ct);
            try
            {
                await started.NavigateAsync(new Uri(host.BaseAddress, path), ct);
            }
            catch (TimeoutException)
            {
                await started.NavigateAsync(new Uri(host.BaseAddress, path), ct);
            }

            if (!await started.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
                Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
            Assert.True(await started.WaitForAsync(ready, Wait, ct), $"The page did not finish loading. {host.ServerErrors}");
        });
    }

    /// <summary>Hides or shows the tab as the page sees it (document.hidden and a visibilitychange event).</summary>
    private static async Task SetTabHiddenAsync(HeadlessChromium browser, bool hidden, CancellationToken ct) =>
        Assert.Equal(hidden, await browser.EvaluateAsync<bool>($$"""
            (() => {
              window.__tabHidden = {{(hidden ? "true" : "false")}};
              if (!window.__tabPatched) {
                window.__tabPatched = true;
                Object.defineProperty(document, 'hidden', { configurable: true, get: () => window.__tabHidden === true });
                Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => window.__tabHidden === true ? 'hidden' : 'visible' });
              }
              document.dispatchEvent(new Event('visibilitychange'));
              return document.hidden;
            })()
            """, ct));

    private static string Js(string value) => JsonSerializer.Serialize(value);

    private static string Format(string culture, string key, params object[] values) =>
        string.Format(CultureInfo.GetCultureInfo(culture), Resource(culture, key), values);

    private static string Resource(string culture, string key) =>
        System.Xml.Linq.XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .Where(element => element.Attribute("name")?.Value == key)
            .Select(element => element.Element("value")?.Value)
            .SingleOrDefault() ?? $"[missing {key} in {culture}]";
}
