using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Web;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>
/// The setup page of the own order page (WAS-410) in a real headless Chromium browser against <see cref="TenantVisualWebHost"/>: the
/// way from "open" to the request for the first publishing, stopping and opening again, and what is typed and not saved yet. Real
/// clicks and keys. Skips only when no Chromium browser is installed or Bootstrap cannot be loaded from its CDN.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OwnChannelSetupBrowserTests
{
    private const string Setup = "/own-channel";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    /// <summary>The page in the frame that is shown, once it is there.</summary>
    private const string Shown = "document.querySelector('[data-preview-place] iframe:not([data-next])')?.contentDocument";

    /// <summary>From nothing to the request: one category, two products, delivery and payment, the phone and the hours, each on the page beside it while it is typed.</summary>
    [Theory]
    [InlineData("tr-TR", "light", 1440)]
    [InlineData("ar-SA", "dark", 1280)]
    [InlineData("ru-RU", "light", 360)]
    public async Task FromOpeningToTheRequest(string culture, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px";
        var phone = width < 768;
        await using var host = await TenantVisualWebHost.StartAsync(configuration: OwnChannelTestKit.Released);
        await using var browser = await OpenAsync(host, $"{Setup}/introduction", culture, width, theme, ct);
        async Task True(string expression, string what) => Assert.True(await HoldsAsync(browser, expression, ct), $"{label}: {what} {host.ServerErrors}");
        Task Step(string state, string step) => True($"document.querySelector('[data-setup-pane]')?.dataset.state === '{state}' && document.querySelector('[data-setup-pane]').dataset.step === '{step}' && !document.querySelector('[data-setup-body]').hasAttribute('aria-busy')", $"{state} {step} is not open.");

        // Nothing to copy from here, so the setup starts with the first category. A phone shows the page on its second tab.
        await ClickAsync(browser, ".wasla-own-intro__send", ct);
        await Step("Setup", "Menu");
        await AssertFitsAsync(browser, label, ct);
        await TypeAsync(browser, "#categoryName", "Izgaralar", ct);
        await True($"{Shown}?.body.textContent.includes('Izgaralar') === true", "the typed category is not on the page.");
        await browser.PressKeyAsync("Enter", shift: false, ct);

        // The first product's form is open at once. What is typed is on the page and not stored.
        await True("!!document.querySelector('[data-setup-form=\"product-new\"]')", "the first product is not asked for.");
        await AssertFitsAsync(browser, label, ct);
        await TypeAsync(browser, "#productName", "Adana Kebap", ct);
        await TypeAsync(browser, "#productPrice", "320", ct);
        await True($"!!{Shown}?.querySelector('.sf-product--pale [data-product]') && {Shown}.body.textContent.includes('Adana Kebap')", "the typed product is not on the page.");
        Assert.Empty(Assert.Single(await CatalogAsync(host, ct)).Products);

        // A reload keeps it, and pressing beside it saves it. The browser brings the old place back until everything has loaded: the page
        // leaves that to it, and a place to which a script had scrolled before (as ClickAsync does, a wheel does not) would be lost.
        await browser.AddScriptBeforePageScriptsAsync("(() => { const real = Element.prototype.scrollIntoView; Element.prototype.scrollIntoView = function (...how) { window.moved = true; return real.apply(this, how); }; })()", ct);
        await browser.EvaluateAsync<bool>("(() => { window.before = true; location.reload(); return true; })()", ct);
        await browser.WaitForNavigationAsync("before", ct);
        await True("document.querySelector('#productName')?.value === 'Adana Kebap' && document.querySelector('#productPrice').value === '320'", "a reload lost the product.");
        Assert.False(await browser.EvaluateAsync<bool>("window.moved === true", ct), $"{label}: the page moved by itself after a reload.");
        await ClickAsync(browser, "[data-from='add-category']", ct);
        await True("!!document.querySelector('[data-setup-form=\"category-new\"]') && document.querySelectorAll('[data-setup-body] li[data-product]').length === 1", "the product was not saved.");
        Assert.Equal(320m, Assert.Single(Assert.Single(await CatalogAsync(host, ct)).Products).Price);

        // A category that exists already is refused at its field.
        await TypeAsync(browser, "#categoryName", "IZGARALAR", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        await True("document.activeElement.id === 'categoryName' && document.activeElement.getAttribute('aria-invalid') === 'true' && !!document.querySelector('#categoryNameError')", "the taken name is not refused.");
        await ClickAsync(browser, "[data-setup-form] [data-setup-cancel]", ct);
        await ClickAsync(browser, "[data-setup-next]", ct);

        await Step("Setup", "Delivery");
        await ClickAsync(browser, "#OffersPickup", ct);
        await TypeAsync(browser, "#PickupAddress", "Kurgu Caddesi 1", ct);
        await ClickAsync(browser, "#AcceptsCard", ct);
        // The page opens its basket, because that is where a customer chooses. Cash is ticked from the start.
        await True($"{Shown}?.querySelector('#cartDialog')?.open === true && ['cash', 'card'].every(way => {Shown}.querySelector(`[name=\"Payment\"][value=\"${{way}}\"]`))", "the page does not show the choice.");
        await AssertFitsAsync(browser, label, ct);
        await ClickAsync(browser, "[data-setup-form] .wasla-setup__go", ct);

        await Step("Setup", "Phone");
        await TypeAsync(browser, "#ContactPhone", "0212 000 00 00", ct);
        await ClickAsync(browser, "[data-setup-form] .wasla-setup__go", ct);

        // The hours of a single day stay when "the same every day" is pressed and taken back.
        await Step("Setup", "Hours");
        await ClickAsync(browser, "#SameEveryDay", ct);
        await ClickAsync(browser, "[name='Days[2].IsClosed']", ct);
        await ClickAsync(browser, "#SameEveryDay", ct);
        await True("!document.querySelector('.wasla-setup__week').checkVisibility()", "the week is still shown.");
        await ClickAsync(browser, "#SameEveryDay", ct);
        await True("document.querySelector('.wasla-setup__week').checkVisibility() && document.querySelector('[name=\"Days[2].IsClosed\"]').checked", "the single day was lost.");
        await AssertFitsAsync(browser, label, ct);
        if (phone)
        {
            // The week is the longest step, and the two tabs stay in reach on it.
            await browser.EvaluateAsync<bool>("(scrollTo({ top: 600, behavior: 'instant' }), true)", ct);
            await True("scrollY > 300 && document.querySelector('.wasla-setup__views').getBoundingClientRect().top === 0", "the tabs left the window.");
        }

        await ClickAsync(browser, "[data-setup-form] .wasla-setup__go", ct);

        await Step("Ready", "");
        await True("document.querySelectorAll('.wasla-setup__step.is-done').length === 4 && !document.querySelector('[data-share-card]').matches('[hidden], .is-drawing')", "a step is not finished, or the card was not drawn.");
        await AssertFitsAsync(browser, label, ct);
        // The card is drawn a moment after the page is there. It had its place before that, or a press meant for a step under it would miss.
        Assert.True(await browser.EvaluateAsync<bool>("""
            (() => {
              const card = document.querySelector('[data-share-card]'), image = card.querySelector('img'), share = card.querySelector('[data-card-share]');
              const top = () => document.querySelector('.wasla-setup__step').getBoundingClientRect().top;
              const before = [top(), image.src, share.hidden];
              card.classList.add('is-drawing'); image.removeAttribute('src'); share.hidden = true;
              const stays = top() === before[0] && getComputedStyle(card).visibility === 'hidden';
              card.classList.remove('is-drawing'); image.src = before[1]; share.hidden = before[2];
              return stays;
            })()
            """, ct), $"{label}: the steps move when the card is drawn.");
        if (phone)
        {
            await ClickAsync(browser, "[data-setup-view='page']", ct);
            await True($"document.querySelector('#setupStage').checkVisibility() && {Shown}?.body.textContent.includes('Adana Kebap') === true", "the second tab does not show the page.");
            await AssertFitsAsync(browser, label, ct);
            await ClickAsync(browser, "[data-setup-view='edit']", ct);
        }

        await ClickAsync(browser, "[data-publish]", ct);
        await Step("Waiting", "");
        await AssertFitsAsync(browser, label, ct);
        await using var scope = host.Services.CreateAsyncScope();
        Assert.Equal(OwnChannelRequestStatus.Open, Assert.Single(scope.ServiceProvider.GetRequiredService<CentralDbContext>().OwnChannelRequests).Status);
        Assert.Null(host.ServerErrors);
    }

    /// <summary>The page is stopped after a question, the Live Screen says so and opens it again without leaving, and so does the Panel.</summary>
    [Theory]
    [InlineData("tr-TR", "light", 1440)]
    [InlineData("ar-SA", "dark", 390)]
    public async Task AStoppedPage_IsOpenedAgain_FromTheLiveScreen_AndThePanel(string culture, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px";
        await using var host = await PublishedAsync(ct);
        await using var browser = await OpenAsync(host, Setup, culture, width, theme, ct);
        async Task True(string expression, string what) => Assert.True(await HoldsAsync(browser, expression, ct), $"{label}: {what} {host.ServerErrors}");

        await ClickAsync(browser, "[data-stop]", ct);
        await True("document.querySelector('#waslaConfirmDialog').classList.contains('show')", "nothing was asked.");
        Assert.True(await IsPublishedAsync(host, ct));
        await Task.Delay(300, ct); // The question takes no answer in its first 250 ms.
        await ClickAsync(browser, "#waslaConfirmDialog [data-wasla-confirm-accept]", ct);
        await True($"document.querySelector('[data-own-channel-state=\"stopped\"]') && {Shown}?.querySelector('a[href^=\"tel:\"]')", "the page is not closed, or its preview does not give the number.");
        await AssertFitsAsync(browser, label, ct);
        Assert.False(await IsPublishedAsync(host, ct));

        await browser.NavigateAsync(new Uri(host.BaseAddress, "/orders/live-display"), ct);
        await True("document.querySelector('[data-own-page-chip]')?.hidden === false", "the Live Screen does not say it.");
        Assert.True(await browser.EvaluateAsync<bool>("document.documentElement.scrollWidth <= document.documentElement.clientWidth + 1", ct), $"{label}: the Live Screen scrolls sideways.");
        await browser.EvaluateAsync<bool>("(window.stays = true, true)", ct);
        await ClickAsync(browser, "[data-own-page-chip] button", ct);
        await True("window.stays === true && document.querySelector('[data-own-page-chip]').hidden", "the page was not opened again, or the screen was left.");
        Assert.True(await IsPublishedAsync(host, ct));

        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IOwnChannelPublishingService>().StopAsync(TenantVisualWebHost.TenantId, ct);
        await browser.NavigateAsync(new Uri(host.BaseAddress, "/dashboard"), ct);
        await ClickAsync(browser, ".wasla-dash-work__reopen", ct);
        await True("document.readyState === 'complete' && location.pathname === '/dashboard' && !document.querySelector('.wasla-dash-work__reopen')", "the Panel did not open the page again.");
        Assert.True(await IsPublishedAsync(host, ct));
        Assert.Null(host.ServerErrors);
    }

    /// <summary>A change of language keeps what is typed, a refused product keeps the page where it is, and the preview can be ordered from to the end.</summary>
    [Fact]
    public async Task WhatIsTyped_StaysOverALanguage_AndARefusal_AndThePreviewGoesToTheEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await PublishedAsync(ct);
        await using var browser = await OpenAsync(host, $"{Setup}?step=menu&product={OwnChannelTestKit.Ayran}", "tr-TR", 1440, "light", ct);
        async Task True(string expression, string what) => Assert.True(await HoldsAsync(browser, expression, ct), $"{what} {host.ServerErrors}");

        await TypeAsync(browser, "#productName", "Yayık Ayranı", ct);
        await True($"{Shown}?.body.textContent.includes('Yayık Ayranı') === true", "The typed name is not on the page.");
        await browser.EvaluateAsync<bool>("(() => { document.querySelector('a.dropdown-item[href*=\"culture=en-US\"]').click(); return true; })()", ct);
        await True("document.documentElement.lang === 'en-US' && document.querySelector('#productName')?.value === 'Yayık Ayranı'", "A change of language lost the name.");

        // An empty price is refused when something else is pressed: nothing is left, and the field has the focus.
        await TypeAsync(browser, "#productPrice", " ", ct);
        await ClickAsync(browser, $"[data-from='product-{OwnChannelTestKit.Pizza}']", ct);
        await True("document.activeElement.id === 'productPrice' && document.activeElement.getAttribute('aria-invalid') === 'true' && document.querySelector('#productName').value === 'Yayık Ayranı'", "The refused product was left.");
        await browser.PressKeyAsync("Escape", shift: false, ct);
        await True("!document.querySelector('[data-setup-form]') && !!document.querySelector('[data-product]')", "Escape does not close the form.");
        Assert.Equal("Ayran", (await CatalogAsync(host, ct))[0].Products.Single(p => p.Id == OwnChannelTestKit.Ayran).Name);

        // The delivery step shows the basket with an example. What it leaves chosen is drawn as well: the address belongs to the delivery.
        await ClickAsync(browser, "[data-setup-step='Delivery'] > a", ct);
        await True($"{Shown}?.querySelector('#cartDialog')?.open === true", "The delivery step does not show the basket.");
        await ClickAsync(browser, "[data-setup-step='Phone'] > a", ct);
        await True($"{Shown}?.querySelector('#cartDialog')?.open === false && {Shown}.querySelector('[name=\"Mode\"][value=\"delivery\"]').checked && !{Shown}.querySelector('[data-only=\"delivery\"]').hidden", "The chosen delivery has no address.");

        // The preview: into the basket, choose, send, and the customer's status page. No order exists.
        await True($"!!{Shown}?.querySelector('[data-product=\"{OwnChannelTestKit.Ayran}\"]:not(:disabled)')", "The preview cannot be ordered from.");
        Assert.True(await browser.EvaluateAsync<bool>($$"""
            (() => {
              const page = {{Shown}};
              page.querySelector('[data-product="{{OwnChannelTestKit.Ayran}}"]').click();
              page.querySelector('#productDialog form [type="submit"]').click();
              page.querySelector('[data-open-cart]').click();
              page.querySelector('[name="Mode"][value="pickup"]').click();
              page.querySelector('[name="Payment"][value="cash"]').click();
              const write = (name, text) => { const f = page.querySelector(`[name="${name}"]`); f.value = text; f.dispatchEvent(new Event('input', { bubbles: true })); };
              write('CustomerName', 'Deneme'); write('CustomerPhone', '532 000 00 01');
              page.querySelector('#orderForm [type="submit"]').click();
              return true;
            })()
            """, ct));
        await True($"!!{Shown}?.querySelector('[data-preview-status] [data-preview-again]')", "The preview does not end at the status page.");
        await using (var db = await host.Services.GetRequiredService<Wasla.Infrastructure.Persistence.Tenant.ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct))
            Assert.DoesNotContain(db.Orders, o => o.Platform == FoodPlatform.OwnChannel);
        Assert.Null(host.ServerErrors);
    }

    /// <summary>A step that is left keeps only what was changed in it, and an answer that does not come loses nothing and saves nothing twice.</summary>
    [Fact]
    public async Task WhatIsTyped_StaysWhenAnAnswerDoesNotCome_AndIsStoredOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await PublishedAsync(ct);
        await using var browser = await OpenAsync(host, $"{Setup}?step=delivery", "tr-TR", 1440, "light", ct);
        async Task True(string expression, string what) => Assert.True(await HoldsAsync(browser, expression, ct), $"{what} {host.ServerErrors}");
        Task Answer(string method, string with) => browser.EvaluateAsync<bool>(
            $"(() => {{ const real = window.realSend ??= WaslaRequests.send; WaslaRequests.send = (address, options) => options.method === '{method}' ? Promise.resolve({with}) : real(address, options); return true; }})()", ct);
        Task AnswerAgain() => browser.EvaluateAsync<bool>("(WaslaRequests.send = window.realSend, true)", ct);

        // Typed, left and opened again: the address is the typed one, the fee the one a colleague saved meanwhile.
        await TypeAsync(browser, "[name='PickupAddress']", "Yeni Sokak 9", ct);
        await ClickAsync(browser, "[data-setup-step='Phone'] > a", ct);
        await True("!!document.querySelector('[name=\"ContactPhone\"]')", "The phone step did not open.");
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var settings = scope.ServiceProvider.GetRequiredService<IOwnChannelSettingsService>();
            var stored = (await settings.GetAsync(TenantVisualWebHost.TenantId, ct)).Settings;
            await settings.SaveAsync(TenantVisualWebHost.TenantId, OwnChannelSetupStep.Delivery, stored with { DeliveryFee = 55m }, ct);
        }
        await ClickAsync(browser, "[data-setup-step='Delivery'] > a", ct);
        await True("document.querySelector('[name=\"PickupAddress\"]')?.value === 'Yeni Sokak 9' && document.querySelector('[name=\"DeliveryFee\"]').value.startsWith('55')", "The step did not come back as it was left.");

        // The server fails: the form stays, and the page says that it is not known whether it was saved.
        await browser.EvaluateAsync<bool>("(window.stays = true)", ct);
        await Answer("POST", "{ response: new Response('', { status: 503 }), problem: null }");
        await ClickAsync(browser, "[data-setup-form='delivery'] [type='submit']", ct);
        await True("window.stays === true && !!document.querySelector('.wasla-toast') && document.querySelector('[name=\"PickupAddress\"]').value === 'Yeni Sokak 9'", "A failed save was not told, or lost the address.");
        await AnswerAgain();

        // A new product is saved when something else is pressed. That other answer does not come, and the product is shown as saved.
        await ClickAsync(browser, "[data-setup-step='Menu'] > a", ct);
        await ClickAsync(browser, "[data-from^='add-']", ct);
        await TypeAsync(browser, "#productName", "Künefe", ct);
        await TypeAsync(browser, "#productPrice", "180", ct);
        await Answer("GET", "{ response: null, problem: 'timeout' }");
        await ClickAsync(browser, "[data-setup-step='Phone'] > a", ct);
        await True("!document.querySelector('[data-setup-form]') && [...document.querySelectorAll('[data-product]')].some(p => p.textContent.includes('Künefe'))", "The saved product still stands in its form.");
        Assert.Single((await CatalogAsync(host, ct)).SelectMany(c => c.Products), p => p.Name == "Künefe");
        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// WAS-424: the row for the restaurant's own domain opens under the address. What is typed stays over a change of language, a
    /// new letter takes the last answer away, and the request ends the row.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", "light", 1440)]
    [InlineData("ar-SA", "dark", 360)]
    public async Task AnOwnDomain_IsLookedUp_AndAskedFor(string culture, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px";
        var registry = new FakeDomainNameLookup { Answers = { ["alinmis.com"] = DomainNameAvailability.Taken, ["kurguocakbasi.com"] = DomainNameAvailability.LooksFree } };
        await using var host = await PublishedAsync(ct, services =>
        {
            services.RemoveAll<IDomainNameLookup>();
            services.AddSingleton<IDomainNameLookup>(registry);
        });
        await using var browser = await OpenAsync(host, Setup, culture, width, theme, ct);
        async Task True(string expression, string what) => Assert.True(await HoldsAsync(browser, expression, ct), $"{label}: {what} {host.ServerErrors}");
        const string Name = "[data-own-domain][open] [data-domain-name]";

        await ClickAsync(browser, "[data-own-domain] > summary", ct);
        await TypeAsync(browser, Name, "alinmis.com", ct);
        await AssertFitsAsync(browser, label, ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        await True("!!document.querySelector('[data-domain-answer=\"Taken\"] b') && !document.querySelector('[data-domain-answer] button') && document.activeElement.dataset.from === 'domain'", "the taken name is not said.");

        // Another name: the old answer goes with the first letter, and a change of language brings the letters back.
        await TypeAsync(browser, Name, "kurguocakbasi.com", ct);
        await True("!document.querySelector('[data-domain-answer]')", "the answer to the other name is still there.");
        await browser.EvaluateAsync<bool>("(() => { document.querySelector('a.dropdown-item[href*=\"culture=ru-RU\"]').click(); return true; })()", ct);
        await True($"document.documentElement.lang === 'ru-RU' && document.querySelector('{Name}')?.value === 'kurguocakbasi.com'", "a change of language lost the name.");
        await ClickAsync(browser, "[data-own-domain] form > button", ct);
        await True("!!document.querySelector('[data-domain-answer=\"LooksFree\"] button')", "the free name cannot be asked for.");
        await AssertFitsAsync(browser, label, ct);
        await ClickAsync(browser, "[data-domain-answer] button", ct);
        await True("document.querySelector('[data-own-domain=\"sent\"]')?.textContent.includes('kurguocakbasi.com') && document.activeElement.closest('[data-own-domain]')", "the request is not said to be received.");
        await AssertFitsAsync(browser, label, ct);

        await using var scope = host.Services.CreateAsyncScope();
        var request = Assert.Single(scope.ServiceProvider.GetRequiredService<CentralDbContext>().OwnChannelRequests, r => r.Kind == OwnChannelRequestKind.Domain);
        Assert.Equal(("kurguocakbasi.com", false), (request.DomainName, request.OwnsDomain));
        Assert.Equal(["alinmis.com", "kurguocakbasi.com"], registry.Asked.Select(a => a.Name));
        Assert.Null(host.ServerErrors);
    }

    private static async Task<TenantVisualWebHost> PublishedAsync(CancellationToken ct, Action<IServiceCollection>? configureServices = null)
    {
        var host = await TenantVisualWebHost.StartAsync(configuration: OwnChannelTestKit.Released, configureServices: configureServices, seed: (db, _) =>
        {
            db.OwnChannelSettings.Add(OwnChannelTestKit.Settings());
            db.CatalogCategories.Add(OwnChannelTestKit.Menu());
        });
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IOwnChannelRightService>().SetAsync(TenantVisualWebHost.TenantId, true, Guid.NewGuid(), ct);
        var central = scope.ServiceProvider.GetRequiredService<CentralDbContext>();
        central.OwnChannelRequests.Add(OwnChannelTestKit.Request(TenantVisualWebHost.TenantId, OwnChannelRequestStatus.Approved));
        await central.SaveChangesAsync(ct);
        return host;
    }

    private static async Task<bool> IsPublishedAsync(TenantVisualWebHost host, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IOwnChannelSettingsService>().GetAsync(TenantVisualWebHost.TenantId, ct)).IsPublished;
    }

    private static async Task<IReadOnlyList<CatalogCategoryView>> CatalogAsync(TenantVisualWebHost host, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICatalogService>().ListAsync(TenantVisualWebHost.TenantId, ct);
    }

    private static async Task<HeadlessChromium> OpenAsync(TenantVisualWebHost host, string page, string culture, int width, string theme, CancellationToken ct)
    {
        var browser = await host.BrowserAsync(culture, width, 900, mobile: width < 768, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser checks.");

        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, ct);
            await started.SetReducedMotionAsync("reduce", ct);
            await started.NavigateAsync(new Uri(host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); return true; }})()", ct);
            await started.NavigateAsync(new Uri(host.BaseAddress, page), ct);
            if (!await started.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
                Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
            Assert.True(await started.WaitForAsync("document.readyState === 'complete' && !!window.WaslaConfirm", Wait, ct), $"The page did not finish loading. {host.ServerErrors}");
        });
    }

    /// <summary>The page does not scroll sideways, and every field and button of the setup is inside it.</summary>
    private static async Task AssertFitsAsync(HeadlessChromium browser, string label, CancellationToken ct) =>
        Assert.Equal($"{label}: ", $"{label}: " + await browser.EvaluateAsync<string>("""
            (() => {
              const problems = [];
              const root = document.documentElement;
              if (root.scrollWidth > root.clientWidth + 1) problems.push('page scrolls sideways: ' + root.scrollWidth + ' > ' + root.clientWidth);
              document.querySelectorAll('.wasla-setup :is(input:not([type="hidden"]), select, textarea, button, a)').forEach(el => {
                const r = el.getBoundingClientRect();
                if (r.width === 0 || el.closest('.visually-hidden')) return;
                const name = el.name || el.id || el.textContent.trim().slice(0, 30);
                if (r.left < -1 || r.right > root.clientWidth + 1) problems.push(name + ' is outside: ' + Math.round(r.left) + '..' + Math.round(r.right));
              });
              return problems.join('; ');
            })()
            """, ct));

    /// <summary>Waits until it is true. A page that is just being replaced has not all its parts, which is no answer yet.</summary>
    private static Task<bool> HoldsAsync(HeadlessChromium browser, string expression, CancellationToken ct) =>
        browser.WaitForAsync($"(() => {{ try {{ return !!({expression}); }} catch (_) {{ return false; }} }})()", Wait, ct);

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
