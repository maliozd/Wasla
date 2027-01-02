using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.PlatformManagement;
using Wasla.UnitTests.Web;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>
/// WAS-425 and WAS-426 in a real headless Chromium browser against <see cref="TenantVisualWebHost"/>: an empty menu offers its
/// three ways, what a copy misses is answered and approved with real clicks and keys, and a file that is too large is not
/// sent. Turkish and (dark, right to left) Arabic at 390 px, Russian, whose words are the longest, on the smallest phone, and
/// English at desktop width. The menu is invented and comes from a scripted client. Skips only when no Chromium browser is
/// installed or Bootstrap cannot be loaded from its CDN.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OwnChannelMenuImportBrowserTests
{
    private const string Setup = "/own-channel";
    private const string Menu = $"{Setup}/menu";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData("tr-TR", "light", 390)]
    [InlineData("ar-SA", "dark", 390)]
    [InlineData("ru-RU", "light", 360)]
    [InlineData("en-US", "light", 1280)]
    public async Task ACopiedMenu_IsCorrectedAndApproved(string culture, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px";
        await using var host = await StartHostAsync(ct);
        await using var browser = await OpenAsync(host, culture, width, theme, ct);
        async Task True(string expression, string what) =>
            Assert.True(await browser.WaitForAsync(expression, Wait, ct), $"{label}: {what} {host.ServerErrors}");

        // The start: three ways, and the third one puts the focus in the field for the first category.
        await True("document.querySelectorAll('[data-menu-start] a').length === 3", "the three ways are not there.");
        await AssertFitsAsync(browser, label, ct);
        await ClickAsync(browser, "[data-menu-typing]", ct);
        await True("document.activeElement.id === 'categoryName'", "typing in does not lead to its field.");

        await ClickAsync(browser, "[data-import-copy]", ct);
        await True("document.readyState === 'complete' && !!document.querySelector('[data-import-review].is-live')", "the list is not there.");
        await AssertFitsAsync(browser, label, ct);
        const string open = "[...document.querySelectorAll('[data-question]')].filter(q => !q.hidden && q.dataset.open === 'true').map(q => q.dataset.question).join()";
        const string approve = "document.querySelector('[data-import-approve]').textContent";
        await True($"{open} === 'ProductPrice,GroupRule' && /4/.test({approve})", "the questions are wrong.");

        // The list has no fields until a product is pressed. What is typed there is in the line at once.
        await True("[...document.querySelectorAll('[data-item] input[type=\"text\"]')].every(i => !i.checkVisibility())", "the list shows fields.");
        await ClickAsync(browser, "#p2 summary", ct);
        await TypeAsync(browser, "[name='p2.name']", "Yayık Ayranı", ct);
        await True("document.querySelector('#p2 [data-show-name]').textContent === 'Yayık Ayranı'", "the line does not show the new name.");
        await AssertFitsAsync(browser, label, ct);
        await ClickAsync(browser, "#p2 summary", ct);
        await True("!document.querySelector('[name=\"p2.name\"]').checkVisibility()", "a second press does not close the product.");

        // A product that is left out stays in the list, takes its question with it, and comes back with it.
        await ClickAsync(browser, "#p1 [data-toggle]", ct);
        await True($"{open} === 'GroupRule' && /3/.test({approve}) && document.querySelector('#p1').getClientRects().length > 0", "leaving a product out is wrong.");
        await ClickAsync(browser, "#p1 [data-toggle]", ct);
        await True($"{open} === 'ProductPrice,GroupRule' && /4/.test({approve})", "taking it back is wrong.");
        await ClickAsync(browser, "#c0 [data-import-all]", ct);
        await True($"{open} === '' && /1/.test({approve})", "the category was not left out.");
        await ClickAsync(browser, "#c0 [data-import-all]", ct);
        await True($"{open} === 'ProductPrice,GroupRule' && /4/.test({approve})", "the category was not taken back.");

        // An approval with open questions stores nothing, and the focus is on the reason.
        await ClickAsync(browser, "[data-import-approve]", ct);
        await True("document.readyState === 'complete' && !!document.querySelector('[data-form-refused]') && document.activeElement === document.querySelector('[data-form-refused]')", "the refusal does not have the focus.");
        await AssertFitsAsync(browser, label, ct);
        Assert.Empty(await CatalogAsync(host, ct));

        // Enter goes on to the next question. The last answer closes the block, and it can be opened again.
        await TypeAsync(browser, "[name='p1.price']", "150", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        await True($"{open} === 'GroupRule' && document.activeElement.name === 'g0.rule'", "Enter does not lead to the next question.");
        await ClickAsync(browser, "[name='g0.rule'][value='one']", ct);
        await True("!document.querySelector('[data-questions]').open && document.querySelector('[data-questions]').dataset.state === 'done'", "the answered questions stay open.");
        await ClickAsync(browser, "[data-questions] > summary", ct);
        await True("document.querySelector('[name=\"p1.price\"]').checkVisibility()", "the answers cannot be seen again.");
        await AssertFitsAsync(browser, label, ct);
        Assert.Empty(await CatalogAsync(host, ct));

        // Enter in the percentage changes the prices. Amounts are written left to right in every language.
        await ClickAsync(browser, "#prices > summary", ct);
        await TypeAsync(browser, "[data-import-percent]", "10", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        await True("document.readyState === 'complete' && /^180\\D00$/.test(document.querySelector('[name=\"p0.price\"]')?.value)", "the prices did not change.");
        await ClickAsync(browser, "#p0 summary", ct);
        Assert.Equal("ltr", await browser.EvaluateAsync<string>("getComputedStyle(document.querySelector('[name=\"p0.price\"]')).direction", ct));
        Assert.Equal(culture == "ar-SA" ? "rtl" : "ltr", await browser.EvaluateAsync<string>("getComputedStyle(document.querySelector('[data-import-review]')).direction", ct));
        await AssertFitsAsync(browser, label, ct);

        await ClickAsync(browser, "[data-import-approve]", ct);
        await True($"document.readyState === 'complete' && location.pathname === '{Setup}' && !!document.querySelector('[data-setup-step=\"Menu\"].is-done') && !!document.querySelector('[data-setup-step=\"Delivery\"].is-open')", "the menu is not filled.");
        await AssertFitsAsync(browser, label, ct);
        Assert.Equal([180m, 150m, 36m, 108m], (await CatalogAsync(host, ct)).SelectMany(c => c.Products).Select(p => p.Price));
    }

    /// <summary>
    /// A reload, which is also what a phone does with a tab it threw away, brings the work back as it was typed. Back leads to
    /// the page before and not into a circle, Forward to the work again, and after the approval nothing of it is left.
    /// </summary>
    [Fact]
    public async Task AReload_BackAndForward_KeepTheWork_UntilItIsAdded()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ct);
        await using var browser = await OpenAsync(host, "tr-TR", 390, "light", ct);
        async Task True(string expression, string what) =>
            Assert.True(await browser.WaitForAsync(expression, Wait, ct), $"{what} {host.ServerErrors}");

        await ClickAsync(browser, "[data-menu-start] [data-import-copy]", ct);
        await True(ReviewIsThere, "The list is not there.");
        await CorrectAsync(browser, ct);
        await browser.EvaluateAsync<bool>("(() => { window.before = true; location.reload(); return true; })()", ct);
        await True($"!window.before && {ReviewIsThere} && {Work} === '{Corrected}'", "A reload lost the work.");
        await AssertFitsAsync(browser, "after a reload", ct);

        // A second reload is of the page that was brought back.
        await browser.EvaluateAsync<bool>("(() => { window.before = true; location.reload(); return true; })()", ct);
        await True($"!window.before && {ReviewIsThere} && {Work} === '{Corrected}'", "A second reload lost the work.");
        await browser.EvaluateAsync<bool>("(() => { history.back(); return true; })()", ct);
        await True($"document.readyState === 'complete' && location.pathname === '{Setup}' && !!document.querySelector('[data-menu-start]')", "Back does not lead to the menu.");
        await browser.EvaluateAsync<bool>("(() => { history.forward(); return true; })()", ct);
        await True($"document.readyState === 'complete' && {ReviewIsThere} && {Work} === '{Corrected}'", "Forward lost the work.");
        Assert.Empty(await CatalogAsync(host, ct));

        await ClickAsync(browser, "[name='g0.rule'][value='one']", ct);
        await ClickAsync(browser, "[data-import-approve]", ct);
        await True($"document.readyState === 'complete' && location.pathname === '{Setup}' && !!document.querySelector('[data-setup-step=\"Menu\"].is-done') && {NothingKept}", "The menu is not filled, or the list is still kept.");
        await browser.EvaluateAsync<bool>("(() => { window.before = true; history.back(); return true; })()", ct);
        await True($"!window.before && document.readyState === 'complete' && location.pathname === '{Setup}' && {NothingKept}", "An added list came back.");
        Assert.Equal(3, (await CatalogAsync(host, ct)).Sum(c => c.Products.Count));
    }

    /// <summary>The language menu opens the same work in the other language. Trendyol Go is not read again. "Cancel" ends it.</summary>
    [Fact]
    public async Task AChangeOfLanguage_KeepsTheWork_UntilItIsCancelled()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ct);
        await using var browser = await OpenAsync(host, "tr-TR", 1280, "light", ct);
        async Task True(string expression, string what) =>
            Assert.True(await browser.WaitForAsync(expression, Wait, ct), $"{what} {host.ServerErrors}");

        await ClickAsync(browser, "[data-menu-start] [data-import-copy]", ct);
        await True(ReviewIsThere, "The list is not there.");
        await CorrectAsync(browser, ct);
        foreach (var culture in new[] { "ar-SA", "en-US" })
        {
            await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('a.dropdown-item[href*=\"culture={culture}\"]').click(); return true; }})()", ct);
            await True($"document.documentElement.lang === '{culture}' && {ReviewIsThere} && {Work} === '{Corrected}'", $"{culture}: the work is lost.");
            await AssertFitsAsync(browser, culture, ct);
        }
        Assert.Equal(1, ((ScriptedMenuClient)host.Services.GetRequiredService<IPlatformMenuClient>()).Reads);

        await ClickAsync(browser, "[data-import-leave]", ct);
        await True($"document.readyState === 'complete' && location.pathname === '{Setup}' && {NothingKept}", "A cancelled list is still kept.");
        await browser.EvaluateAsync<bool>($"(() => {{ window.before = true; location.href = '{Menu}/import/review'; return true; }})()", ct);
        await True($"!window.before && document.readyState === 'complete' && location.pathname === '{Setup}' && !!document.querySelector('[data-menu-start]')", "A list that is gone does not lead to the menu.");
        Assert.Empty(await CatalogAsync(host, ct));
    }

    private const string ReviewIsThere = "document.readyState === 'complete' && !!document.querySelector('[data-import-review].is-live')";
    private const string NothingKept = "sessionStorage.getItem('Wasla.menuImport') === null";

    /// <summary>What <see cref="CorrectAsync"/> typed and chose: a name, a missing price, a product left out, and a change of the prices not applied yet.</summary>
    private const string Work = "(() => { const f = document.querySelector('[data-import-review]').elements; return [f.namedItem('p0.name').value, f.namedItem('p1.price').value, f.namedItem('p2.add').checked, f.namedItem('percent').value, f.namedItem('direction').value].join('|'); })()";
    private const string Corrected = "Karışık (büyük boy)|150,5|false|12|up";

    private static async Task CorrectAsync(HeadlessChromium browser, CancellationToken ct)
    {
        await TypeAsync(browser, "[name='p1.price']", "150,5", ct);
        await ClickAsync(browser, "#p0 summary", ct);
        await TypeAsync(browser, "[name='p0.name']", "Karışık (büyük boy)", ct);
        await ClickAsync(browser, "#p2 [data-toggle]", ct);
        await ClickAsync(browser, "#prices > summary", ct);
        await TypeAsync(browser, "[data-import-percent]", "12", ct);
        await browser.EvaluateAsync<bool>("(() => { document.querySelector('[name=\"direction\"]').value = 'up'; return true; })()", ct);
        Assert.Equal(Corrected, await browser.EvaluateAsync<string>(Work, ct));
    }

    /// <summary>The browser knows the file's size, so a too large one is refused at the field and never sent.</summary>
    [Fact]
    public async Task ATooLargeFile_IsNotSent()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ct);
        await using var browser = await OpenAsync(host, "tr-TR", 390, "light", ct);
        await browser.NavigateAsync(new Uri(host.BaseAddress, $"{Menu}/import/excel"), ct);
        Assert.True(await browser.WaitForAsync("document.readyState === 'complete' && !!document.querySelector('[data-import-upload]')", Wait, ct), $"The page is not there. {host.ServerErrors}");
        await AssertFitsAsync(browser, "excel", ct);

        await PickAsync(5 * 1024 * 1024 + 1);
        Assert.True(await browser.WaitForAsync("!document.querySelector('[data-file-error]').hidden && document.querySelector('#menuFile').getAttribute('aria-invalid') === 'true'", Wait, ct), "The size was not said.");
        await ClickAsync(browser, "[data-import-upload] button[type='submit']", ct);
        await Task.Delay(500, ct);
        Assert.True(await browser.EvaluateAsync<bool>("!document.querySelector('[data-file-error]').hidden && !document.querySelector('[data-import-upload]').hasAttribute('aria-busy')", ct), "The file was sent.");

        // Another file clears the reason; what the server refuses comes back with its own sentence.
        await PickAsync(10);
        Assert.True(await browser.WaitForAsync("document.querySelector('[data-file-error]').hidden", Wait, ct), "The reason stays.");
        await ClickAsync(browser, "[data-import-upload] button[type='submit']", ct);
        Assert.True(await browser.WaitForAsync("document.readyState === 'complete' && document.activeElement === document.querySelector('[data-form-refused]')", Wait, ct), $"The server's reason does not have the focus. {host.ServerErrors}");

        Task PickAsync(int size) => browser.EvaluateAsync<bool>(
            $"(() => {{ const t = new DataTransfer(); t.items.add(new File([new Uint8Array({size})], 'menu.xlsx')); const f = document.querySelector('#menuFile'); f.files = t.files; f.dispatchEvent(new Event('change', {{ bubbles: true }})); return true; }})()", ct);
    }

    private static async Task<TenantVisualWebHost> StartHostAsync(CancellationToken ct)
    {
        var provider = new ScriptedMenuClient { OnRead = _ => Task.FromResult(PlatformCallResult<PlatformMenu>.Success(InventedMenu())) };
        var host = await TenantVisualWebHost.StartAsync(
            configuration: new Dictionary<string, string?>(OwnChannelTestKit.Released) { ["Wasla:OwnChannel:MenuImport:TrendyolGoCopyEnabled"] = "true" },
            configureServices: services =>
            {
                services.RemoveAll<IPlatformMenuClient>();
                services.AddSingleton<IPlatformMenuClient>(provider);
            });
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IOwnChannelRightService>().SetAsync(TenantVisualWebHost.TenantId, true, Guid.NewGuid(), ct);
        return host;
    }

    /// <summary>A group without its numbers of choices, a product without a price, and a closed section.</summary>
    private static PlatformMenu InventedMenu() => new(
        [new("s1", "Pizzalar", PlatformSaleStatus.Active, ["1", "2", "3"]), new("s2", "Tatlılar", PlatformSaleStatus.Passive, ["4"])],
        [
            new("1", "Karışık Pizza", PlatformSaleStatus.Active, [], ["g1"], "Sucuk, mantar, biber ve mısır", 200m),
            new("2", "Çok uzun adlı, dört peynirli ve kenarı dolgulu Margarita Pizza", PlatformSaleStatus.Active, [], ["g1"]),
            new("3", "Ayran", PlatformSaleStatus.Active, [], [], null, 40m),
            new("4", "Künefe", PlatformSaleStatus.Active, [], [], null, 120m)
        ],
        [],
        [new("g1", "Boy", PlatformSaleStatus.Active, [new("5", "Küçük", PlatformSaleStatus.Active, 0m), new("6", "Büyük", PlatformSaleStatus.Active, 50m)])]);

    private static async Task<IReadOnlyList<CatalogCategoryView>> CatalogAsync(TenantVisualWebHost host, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICatalogService>().ListAsync(TenantVisualWebHost.TenantId, ct);
    }

    private static async Task<HeadlessChromium> OpenAsync(TenantVisualWebHost host, string culture, int width, string theme, CancellationToken ct)
    {
        var browser = await host.BrowserAsync(culture, width, 860, mobile: width < 768, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser checks.");

        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, ct);
            await started.NavigateAsync(new Uri(host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); return true; }})()", ct);
            await started.NavigateAsync(new Uri(host.BaseAddress, Setup), ct);
            if (!await started.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
                Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
            Assert.True(await started.WaitForAsync("document.readyState === 'complete' && !!document.querySelector('.wasla-own-channel')", Wait, ct), $"The page did not finish loading. {host.ServerErrors}");
        });
    }

    /// <summary>The page does not scroll sideways, and every field and button of the import is inside it.</summary>
    private static async Task AssertFitsAsync(HeadlessChromium browser, string label, CancellationToken ct) =>
        Assert.Equal($"{label}: ", $"{label}: " + await browser.EvaluateAsync<string>("""
            (() => {
              const problems = [];
              const root = document.documentElement;
              if (root.scrollWidth > root.clientWidth + 1) problems.push('page scrolls sideways: ' + root.scrollWidth + ' > ' + root.clientWidth);
              document.querySelectorAll('.wasla-own-channel :is(input:not([type="hidden"]), select, textarea, button, a)').forEach(el => {
                const r = el.getBoundingClientRect();
                if (r.width === 0 || el.closest('.visually-hidden')) return;
                const name = el.name || el.id || el.textContent.trim().slice(0, 30);
                if (r.left < -1 || r.right > root.clientWidth + 1) problems.push(name + ' is outside: ' + Math.round(r.left) + '..' + Math.round(r.right));
              });
              return problems.join('; ');
            })()
            """, ct));

    private static async Task TypeAsync(HeadlessChromium browser, string selector, string text, CancellationToken ct)
    {
        await ClickAsync(browser, selector, ct);
        await browser.PressSelectAllAsync(ct);
        await browser.InsertTextAsync(text, ct);
    }

    /// <summary>A real click in the middle of the element, once it is there and nothing covers it.</summary>
    private static async Task ClickAsync(HeadlessChromium browser, string selector, CancellationToken ct)
    {
        var s = JsonSerializer.Serialize(selector);
        Assert.True(await browser.WaitForAsync(
            $"(() => {{ const e = document.querySelector({s}); if (!e) return false; e.scrollIntoView({{ block: 'center', behavior: 'instant' }}); const r = e.getBoundingClientRect(); const h = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2); return r.width > 0 && !!h && (e === h || e.contains(h)); }})()", Wait, ct),
            $"{selector} cannot be clicked.");
        var at = await browser.EvaluateAsync<JsonElement>($"(() => {{ const r = document.querySelector({s}).getBoundingClientRect(); return {{ x: r.left + r.width / 2, y: r.top + r.height / 2 }}; }})()", ct);
        await browser.ClickAtAsync(at.GetProperty("x").GetDouble(), at.GetProperty("y").GetDouble(), ct);
    }
}
