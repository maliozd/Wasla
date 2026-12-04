using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Domain.Enums;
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
/// also when the menu is opened again from the entry page's link. Checked in Turkish, English, Arabic (right to left) and Russian, light and dark, desktop and
/// phone widths. Skips only when no Chromium browser is installed or Bootstrap cannot be loaded from its CDN. No
/// provider is called.
/// </summary>
[Trait("Category", "Browser")]
public sealed class PlatformMenuBrowserTests
{
    private const string TenantThemeKey = "Wasla.tenant.theme";
    private const string Store = "TY-2002";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private const string Instrumentation = """
        window.__shown = 0;
        window.__hidden = 0;
        document.addEventListener('shown.bs.modal', function () { window.__shown++; });
        document.addEventListener('hidden.bs.modal', function () { window.__hidden++; });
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
    public async Task TakeOffSale_PutOnSale_AndResultUncertain_ByKeyboard_WithLabelsAndAnnouncements(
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
                // The platform's text starts where the page's lines start, whatever its own language.
                startGap: Math.max(...[...document.querySelectorAll('[data-menu-section] bdi')].map(text => {
                  const box = text.parentElement.getBoundingClientRect();
                  const t = text.getBoundingClientRect();
                  return document.documentElement.dir === 'rtl' ? box.right - t.right : t.left - box.left;
                })),
                sections: [...document.querySelectorAll('[data-menu-section] h2')].map(h => h.textContent.trim()),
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
        Assert.Equal(Resource(culture, "PlatformMenu.Search"), search.Name);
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

        // ---- Result uncertain: the write times out and the read-back still shows the product on sale -----------------
        menu.OnWrite = (_, _, _) => Task.FromResult(PlatformCommandTestKit.TimedOut);
        const string soupOff = "[data-product-id=\"p-soup\"] [data-product-action=\"passive\"]";
        await FocusAsync(browser, soupOff, ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        await ConfirmByKeyboardAsync(browser, shownBefore: 2, label, ct);
        var uncertain = Resource(culture, "PlatformManagement.Command.ResultUncertain");
        var badge = Resource(culture, "PlatformManagement.Command.Badge.ResultUncertain");
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector('[data-product-id=\"p-soup\"] [data-product-message]').textContent === {Js(uncertain)}"
                + $" && document.querySelector('[data-product-id=\"p-soup\"] [data-command-badge=\"ResultUncertain\"]')?.textContent === {Js(badge)}",
                Wait, ct),
            $"{label}: the uncertain result was not shown. {host.ServerErrors}");
        // The status is still the one the platform last showed, never the request.
        Assert.Equal("active", await browser.EvaluateAsync<string>("document.querySelector('[data-product-id=\"p-soup\"]').dataset.status", ct));
        Assert.StartsWith(Resource(culture, "PlatformMenu.Request.Passive").Split('{')[0],
            await browser.EvaluateAsync<string>("document.querySelector('[data-product-id=\"p-soup\"] [data-command-request]').textContent", ct));
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector('[data-menu-announcer]').textContent === {Js(Format(culture, "PlatformMenu.ProductAnnouncement", "Mercimek Çorbası", uncertain))}", Wait, ct),
            $"{label}: the uncertain result was not announced.");
        Assert.Equal(["p-ayran:Passive", "p-ayran:Active", "p-soup:Passive"], Writes(menu));
        Assert.True(await browser.EvaluateAsync<bool>(
                $"(() => {{ {TenantDarkModeBrowserTests.Library} const m = document.querySelector('[data-product-id=\"p-soup\"] [data-product-message]'); return ratio(parse(getComputedStyle(m).color), behind(m)) >= 4.5; }})()", ct),
            $"{label}: the uncertain message has too little contrast.");

        // ---- Opened again from the entry page's link: the provider's status beside the stored request's badge --------
        await browser.NavigateAsync(new Uri(host.BaseAddress, "/platform-management"), ct);
        var menuLink = $"a[data-menu-link][href={Js(path)}]";
        Assert.True(await browser.WaitForAsync($"document.readyState === 'complete' && !!document.querySelector({Js(menuLink)}) && !!document.querySelector('[data-branch-status]')", Wait, ct),
            $"{label}: the entry page has no link to the menu, or its branch card did not load. {host.ServerErrors}");
        var link = Assert.Single(await browser.AccessibleNodesAsync(menuLink, ct));
        Assert.Equal(Format(culture, "PlatformMenu.OpenLinkLabel", Resource(culture, "Orders.PlatformTrendyolYemek")), link.Name);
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

    // ---- Helpers ---------------------------------------------------------------------------------------------------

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
            PlatformMenuProduct Product(string id, decimal price) => new(id, Names[id], statuses[id], [], [], Description: null, Price: price);
            return Task.FromResult(PlatformCallResult<PlatformMenu>.Success(new PlatformMenu(
                [
                    new PlatformMenuSection("s-drinks", "Soğuk İçecekler", PlatformSaleStatus.Active, ["p-ayran", "p-cola"], 1),
                    new PlatformMenuSection("s-soups", "Çorbalar", PlatformSaleStatus.Active, ["p-soup", "p-icli"], 2)
                ],
                [Product("p-ayran", 25m), Product("p-cola", 40m), Product("p-soup", 120m), Product("p-icli", 90m)],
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

    private static async Task<Guid> ConnectionIdAsync(TenantVisualWebHost host, CancellationToken ct)
    {
        using var scope = host.Services.CreateScope();
        var connections = await scope.ServiceProvider.GetRequiredService<IPlatformConnectionService>().GetListAsync(TenantVisualWebHost.TenantId, ct);
        return connections.Single(c => c.Platform == FoodPlatform.TrendyolYemek).Id;
    }

    private static async Task FocusAsync(HeadlessChromium browser, string selector, CancellationToken ct)
    {
        var focused = await browser.EvaluateAsync<bool>(
            $"(() => {{ const e = document.querySelector({Js(selector)}); e.scrollIntoView({{ block: 'center', behavior: 'instant' }}); e.focus(); return document.activeElement === e; }})()", ct);
        Assert.True(focused, $"{selector} cannot take focus.");
    }

    /// <summary>The dialog opens on Cancel; Tab moves to the confirm button and Enter presses it.</summary>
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

    private static async Task<HeadlessChromium> OpenAsync(TenantVisualWebHost host, string path, string culture, int width, string theme, CancellationToken ct)
    {
        var browser = await host.BrowserAsync(culture, width, 860, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser checks.");

        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, ct);
            await started.NavigateAsync(new Uri(host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('{TenantThemeKey}', '{theme}'); return true; }})()", ct);
            await started.AddScriptBeforePageScriptsAsync(Instrumentation, ct);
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
            Assert.True(await started.WaitForAsync("document.readyState === 'complete' && !!window.bootstrap && !!window.waslaPlatformMenuOptions", Wait, ct),
                $"The menu did not finish loading. {host.ServerErrors}");
        });
    }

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
