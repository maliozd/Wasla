using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Enums;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.PlatformManagement;
using Wasla.Web.Areas.Tenant.Controllers;
using Wasla.Web.Security;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>
/// WAS-412 and WAS-415 over HTTP, through the real tenant pipeline (<see cref="TenantSessionWebHost"/>): who reaches the own
/// channel's panel pages, that they do not exist without the right, and what the setup page's steps save.
/// The menu is <see cref="OwnChannelMenuWebTests"/>, its import <see cref="OwnChannelMenuImportWebTests"/>.
/// </summary>
public sealed class OwnChannelPanelWebTests : IAsyncLifetime
{
    private const string Page = "/own-channel";
    private const string AccessDenied = "/auth/access-denied";
    private static readonly string Id = OwnChannelTestKit.Ayran.ToString();

    /// <summary>Every address of the panel's pages, as "METHOD path". <see cref="TheList_NamesEveryAddress"/> keeps it complete.</summary>
    private static readonly string[] Addresses =
    [
        $"GET {Page}", $"POST {Page}/steps/phone", $"POST {Page}/publish", $"POST {Page}/reopen", $"POST {Page}/publish-request", $"POST {Page}/stop", $"GET {Page}/qr",
        $"POST {Page}/domain/look", $"POST {Page}/domain/request",
        $"GET {Page}/preview", $"POST {Page}/preview", $"POST {Page}/preview/order",
        $"POST {Page}/menu/categories", $"POST {Page}/menu/categories/{Id}/rename", $"POST {Page}/menu/categories/{Id}/remove",
        $"POST {Page}/menu/categories/{Id}/move", $"POST {Page}/menu/products/{Id}/move", $"POST {Page}/menu/products/{Id}/sold-out",
        $"POST {Page}/menu/products/{Id}/hidden", $"POST {Page}/menu/products/{Id}/remove", $"GET {Page}/menu/products/{Id}/photo",
        $"POST {Page}/menu/products/new", $"POST {Page}/menu/products/{Id}",
        $"GET {Page}/menu/import/trendyol-go", $"GET {Page}/menu/import/excel", $"GET {Page}/menu/import/excel/template",
        $"POST {Page}/menu/import/excel", $"GET {Page}/menu/import/review", $"POST {Page}/menu/import/review"
    ];

    private readonly ScriptedMenuClient _provider = new();
    private TenantSessionWebHost _web = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _web = await TenantSessionWebHost.StartAsync(configuration: new Dictionary<string, string?>(OwnChannelTestKit.Released)
        {
            ["AuthenticationRateLimiting:TenantLogin:PermitLimit"] = "10000",
            // Its address exists with the switch and a connection only.
            ["Wasla:OwnChannel:MenuImport:TrendyolGoCopyEnabled"] = "true"
        },
        configureServices: services =>
        {
            services.RemoveAll<IPlatformMenuClient>();
            services.AddSingleton<IPlatformMenuClient>(_provider);
        });
        _provider.AddProduct("STORE-1", "101", PlatformSaleStatus.Active);
        _web.Tenants.Seed(_web.AlphaId, db => db.PlatformConnections.Add(PlatformCommandTestKit.Connection()));
    }

    public async ValueTask DisposeAsync() => await _web.DisposeAsync();

    [Fact]
    public void TheList_NamesEveryAddress_AndEachOneIsGuarded()
    {
        var controllers = typeof(OwnChannelController).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<OwnChannelRequiredAttribute>() is not null
                        || (typeof(Controller).IsAssignableFrom(t) && t.GetConstructors().SelectMany(c => c.GetParameters()).Any(p =>
                            p.ParameterType == typeof(ICatalogService) || p.ParameterType == typeof(IMenuImportService) || p.ParameterType == typeof(IOwnChannelSettingsService) || p.ParameterType == typeof(IProductPhotoService))))
            .OrderBy(t => t.Name).ToList();
        Assert.Equal([typeof(OwnChannelController), typeof(OwnChannelDomainController), typeof(OwnChannelMenuController), typeof(OwnChannelMenuImportController), typeof(OwnChannelPreviewController)], controllers);

        Assert.All(controllers, controller =>
        {
            Assert.NotNull(controller.GetCustomAttribute<OwnChannelRequiredAttribute>());
            Assert.True(controller.GetCustomAttribute<ResponseCacheAttribute>()!.NoStore);
            var policy = Assert.Single(controller.GetCustomAttributes<AuthorizeAttribute>());
            // The domain costs more every month, so its whole controller is the Owner's.
            var expected = controller == typeof(OwnChannelDomainController) ? TenantPolicies.CanManageTenantSettings : TenantPolicies.TenantManagerOrOwner;
            Assert.Equal((AuthSchemes.Tenant, expected), (policy.AuthenticationSchemes, policy.Policy));
        });

        var actions = controllers.SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttribute<HttpMethodAttribute>() is not null).ToList();
        Assert.Equal(Addresses.Length, actions.Count);
        Assert.All(actions.Where(m => m.GetCustomAttribute<HttpPostAttribute>() is not null),
            m => Assert.NotNull(m.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>()));
    }

    [Fact]
    public async Task OnlyOwnerAndManager_OfTheRestaurant_ReachThePages()
    {
        await OwnChannelTestKit.OpenAsync(_web, _web.AlphaId);
        await using (var scope = _web.Services.CreateAsyncScope())
            Assert.Null(await scope.ServiceProvider.GetRequiredService<IProductPhotoService>().SaveAsync(_web.AlphaId, OwnChannelTestKit.Ayran, ProductPhotoTestKit.Photo(), Ct));
        foreach (var role in new[] { UserRole.Kitchen, UserRole.Cashier, UserRole.Viewer })
        {
            using var client = await SignInAsync(role);
            var token = await client.AntiforgeryTokenAsync(AccessDenied);
            foreach (var address in Addresses)
                AssertRedirect(AccessDenied, await SendAsync(client, address, token));
            Assert.Equal(0, _provider.Reads);
            Assert.DoesNotContain(Page, await BodyAsync(await client.GetAsync("/settings/account")), StringComparison.Ordinal);
        }

        using var visitor = _web.Client(TenantSessionWebHost.AlphaHost);
        AssertRedirect("/auth/login", await visitor.GetAsync(Page));

        foreach (var role in new[] { UserRole.Owner, UserRole.Manager })
        {
            using var client = await SignInAsync(role);
            foreach (var address in Addresses.Where(a => a.StartsWith("GET", StringComparison.Ordinal)))
                Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, address, null)).StatusCode);
            var page = await client.GetAsync(Page);
            Assert.Contains("no-store", page.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
            Assert.Matches("href=\"/own-channel\"[^>]*>|aria-current=\"page\"[^>]*href=\"/own-channel\"", await BodyAsync(page));
            Assert.Contains("href=\"/own-channel\"", await BodyAsync(await client.GetAsync("/settings/account")), StringComparison.Ordinal);
        }

        // The restaurant next door has the channel as well. Its Owner knows the product's id and still gets nothing.
        await OwnChannelTestKit.SetRightAsync(_web, _web.BetaId, true);
        using var beta = await SignInAsync(UserRole.Owner, _web.BetaId);
        foreach (var address in Addresses.Where(a => a.StartsWith("GET", StringComparison.Ordinal) && a.Contains(Id, StringComparison.Ordinal)))
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(beta, address, null)).StatusCode);
        Assert.DoesNotContain("Ayran", await BodyAsync(await beta.GetAsync($"{Page}?step=menu&product={Id}")), StringComparison.Ordinal);
        var betaToken = await beta.AntiforgeryTokenAsync(Page);
        foreach (var write in new[] { "sold-out", "hidden", "move", "remove" })
            AssertRedirect($"{Page}?step=menu", await SendAsync(beta, $"POST {Page}/menu/products/{Id}/{write}", betaToken));
        var ayran = Assert.Single(await ProductsAsync(_web.AlphaId), p => p.Id == OwnChannelTestKit.Ayran);
        Assert.Equal((false, false), (ayran.IsSoldOut, ayran.IsHidden));
    }

    /// <summary>Without the right every address is 404 and only the Owner's introduction names the channel; a change counts from the next request.</summary>
    [Fact]
    public async Task WithoutTheRight_ThePagesDoNotExist_FromTheNextRequest()
    {
        using var owner = await SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(AccessDenied);

        async Task AssertClosedAsync()
        {
            foreach (var address in Addresses)
                Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(owner, address, token)).StatusCode);
            foreach (var page in new[] { "/dashboard", "/settings/account" })
                Assert.Equal(["/own-channel/introduction"], Regex.Matches(await BodyAsync(await owner.GetAsync(page)), "/own-channel[^\"]*").Select(m => m.Value).Distinct());
        }

        await AssertClosedAsync();
        await OwnChannelTestKit.OpenAsync(_web, _web.AlphaId);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync(Page)).StatusCode);
        await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, false);
        await AssertClosedAsync();
        Assert.Contains(await ProductsAsync(_web.AlphaId), p => p.Id == OwnChannelTestKit.Ayran);
    }

    [Fact]
    public async Task AWriteWithoutTheToken_IsRefused()
    {
        await OwnChannelTestKit.OpenAsync(_web, _web.AlphaId);
        using var owner = await SignInAsync(UserRole.Owner);
        foreach (var address in Addresses.Where(a => a.StartsWith("POST", StringComparison.Ordinal)))
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(owner, address, token: null)).StatusCode);
        Assert.True((await SettingsAsync()).IsPublished);
    }

    /// <summary>From nothing to a page that is ready, one step after the other. Publishing it is <see cref="OwnChannelPublishingWebTests"/>.</summary>
    [Fact]
    public async Task TheOwner_GoesThroughTheSteps_UntilNothingIsMissing()
    {
        await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, true);
        using var owner = await SignInAsync(UserRole.Owner);

        // The first thing that is missing is open, the finished steps say what they hold, and nothing can be published yet.
        var page = await BodyAsync(await owner.GetAsync(Page));
        Assert.Equal(("Setup", "Menu"), State(page));
        Assert.Empty(DoneSteps(page));
        Assert.DoesNotContain("data-publish", page, StringComparison.Ordinal);

        _web.Tenants.Seed(_web.AlphaId, db => db.CatalogCategories.Add(OwnChannelTestKit.Menu()));
        page = await BodyAsync(await owner.GetAsync(Page));
        Assert.Equal(("Setup", "Delivery"), State(page));
        Assert.Equal("Products: 2, categories: 1", Assert.Single(DoneSteps(page)).Value);

        var token = await owner.AntiforgeryTokenAsync(Page);
        AssertRedirect(Page, await owner.PostFormAsync($"{Page}/steps/delivery", Delivery(token, new() { ["TakesMealCards"] = "true", ["MealCards[0]"] = "Edenred", ["MealCards[1]"] = "Multinet" })));
        var saved = (await SettingsAsync()).Settings;
        Assert.Equal([MealCardBrand.Multinet, MealCardBrand.Edenred], saved.MealCards);
        Assert.Equal((true, true, true, false), (saved.OffersPickup, saved.OffersDelivery, saved.AcceptsCash, saved.AcceptsCard));
        Assert.Equal(("Kurgu Caddesi 1", 24.90m, 150.5m), (saved.PickupAddress, saved.DeliveryFee, saved.MinimumDeliveryAmount));
        Assert.Equal(["Kurgu Mahallesi", "Deneme Mahallesi"], saved.DeliveryAreas);

        page = await BodyAsync(await owner.GetAsync(Page));
        Assert.Equal(("Setup", "Phone"), State(page));
        Assert.Equal("Pickup and courier; cash and meal card", DoneSteps(page)["Delivery"]);
        AssertRedirect(Page, await owner.PostFormAsync($"{Page}/steps/phone", [new("__RequestVerificationToken", token), new("ContactPhone", " 0212 000 00 00 ")]));

        page = await BodyAsync(await owner.GetAsync(Page));
        Assert.Equal(("Setup", "Hours"), State(page));
        Assert.Equal("0212 000 00 00", DoneSteps(page)["Phone"]);
        // Friday ends on the next day, Sunday is open all day, and the other days are closed.
        AssertRedirect(Page, await owner.PostFormAsync($"{Page}/steps/hours", Week(token, new()
        {
            ["Days[4].IsClosed"] = "false", ["Days[4].Opens"] = "11:00", ["Days[4].Closes"] = "02:00",
            ["Days[6].IsClosed"] = "false", ["Days[6].Opens"] = "00:00", ["Days[6].Closes"] = "00:00"
        })));
        saved = (await SettingsAsync()).Settings;
        Assert.Equal(("0=00:00-00:00;5=11:00-02:00", "0212 000 00 00", 24.90m), (saved.OpeningHours.ToString(), saved.ContactPhone, saved.DeliveryFee));

        page = await BodyAsync(await owner.GetAsync(Page));
        Assert.Equal(("Ready", ""), State(page));
        Assert.Equal(4, DoneSteps(page).Count);
        Assert.Contains("data-publish>Publish</button>", page, StringComparison.Ordinal);
        // The address is the restaurant's own, and the file for a poster leads to the same one.
        Assert.Contains("data-copy=\"http://alpha.app.wasla.local/order\"", page, StringComparison.Ordinal);
        var qr = await owner.GetAsync($"{Page}/qr");
        Assert.Equal(("image/png", "attachment"), (qr.Content.Headers.ContentType!.MediaType, qr.Content.Headers.ContentDisposition!.DispositionType));
        Assert.Equal<byte>([0x89, (byte)'P', (byte)'N', (byte)'G'], (await qr.Content.ReadAsByteArrayAsync(Ct)).Take(4));

        // Every finished step opens again with what is stored.
        page = await BodyAsync(await owner.GetAsync($"{Page}?step=delivery"));
        Assert.Equal("24.90", ValueOf(page, "DeliveryFee"));
        Assert.Equal(["Multinet", "Edenred"], Regex.Matches(page, "<input[^>]*name=\"MealCards\"[^>]*>").Select(m => m.Value).Where(i => i.Contains(" checked", StringComparison.Ordinal))
            .Select(i => Regex.Match(i, " value=\"(\\w+)\"").Groups[1].Value));
        page = await BodyAsync(await owner.GetAsync($"{Page}?step=hours"));
        Assert.Equal("02:00", ValueOf(page, "Days[4].Closes"));
        // A closed day offers the hours of an open one.
        Assert.Equal("11:00", ValueOf(page, "Days[0].Opens"));
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"{Page}?step=nothing")).StatusCode);
    }

    /// <summary>"The same hours every day" is saved for the whole week, and the days that were typed before it are not read.</summary>
    [Fact]
    public async Task TheSameHours_AreSavedForEveryDay()
    {
        await OwnChannelTestKit.OpenAsync(_web, _web.AlphaId);
        using var owner = await SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(Page);

        AssertRedirect(Page, await owner.PostFormAsync($"{Page}/steps/hours", Week(token, new()
        {
            ["SameEveryDay"] = "true", ["Opens"] = "18:00", ["Closes"] = "02:00", ["Days[3].IsClosed"] = "false", ["Days[3].Opens"] = "abc"
        })));

        var hours = (await SettingsAsync()).Settings.OpeningHours;
        Assert.All(OwnChannelOpeningHours.Week, day => Assert.Equal(new OwnChannelDayHours(new TimeOnly(18, 0), new TimeOnly(2, 0)), hours.On(day)));
        var page = await BodyAsync(await owner.GetAsync(Page));
        Assert.Contains("6:00 PM", WebUtility.HtmlDecode(DoneSteps(page)["Hours"]), StringComparison.Ordinal);
    }

    /// <summary>
    /// The tab kept what was typed over a reload or a change of language and sends it back to be shown (setup.js). It is not
    /// checked, and it is not saved.
    /// </summary>
    [Fact]
    public async Task WhatTheTabKept_IsShownAgain_AndNotSaved()
    {
        await OwnChannelTestKit.OpenAsync(_web, _web.AlphaId);
        using var owner = await SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(Page);
        KeyValuePair<string, string>[] look = [new("look", "true")];

        var delivery = await BodyAsync(await owner.PostFormAsync($"{Page}/steps/delivery", [.. Delivery(token, new() { ["DeliveryFee"] = "1.2x", ["PickupAddress"] = "Yeni adres" }), .. look]));
        Assert.Equal(("1.2x", "Yeni adres"), (ValueOf(delivery, "DeliveryFee"), ValueOf(delivery, "PickupAddress")));
        var hours = await BodyAsync(await owner.PostFormAsync($"{Page}/steps/hours", [.. Week(token, new() { ["SameEveryDay"] = "true", ["Opens"] = "", ["Days[2].Opens"] = "09:30" }), .. look]));
        Assert.Equal(("", "09:30"), (ValueOf(hours, "Opens"), ValueOf(hours, "Days[2].Opens")));
        var category = await BodyAsync(await owner.PostFormAsync($"{Page}/menu/categories", [new("__RequestVerificationToken", token), new("name", " "), .. look]));
        Assert.Contains("data-setup-form=\"category-new\"", category, StringComparison.Ordinal);
        var product = await BodyAsync(await owner.PostFormAsync($"{Page}/menu/products/{Id}", [new("__RequestVerificationToken", token), new("Name", ""), new("Price", "yüz"), .. look]));
        Assert.Equal(("", "yüz"), (ValueOf(product, "Name"), WebUtility.HtmlDecode(ValueOf(product, "Price"))));

        Assert.All(new[] { delivery, hours, category, product }, page => Assert.Empty(InvalidFields(page)));
        var stored = (await SettingsAsync()).Settings;
        Assert.Equal((25m, "Kurgu Caddesi 1", OwnChannelTestKit.Always), (stored.DeliveryFee, stored.PickupAddress, stored.OpeningHours.ToString()));
        Assert.Equal("Ayran", (await ProductsAsync(_web.AlphaId)).Single(p => p.Id == OwnChannelTestKit.Ayran).Name);
    }

    /// <summary>The script gets the left side alone, with what the whole page would say on its own.</summary>
    [Fact]
    public async Task TheScript_GetsTheLeftSideAlone()
    {
        await OwnChannelTestKit.OpenAsync(_web, _web.AlphaId);
        using var owner = await SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(Page);
        await owner.PostFormAsync($"{Page}/steps/phone", [new("__RequestVerificationToken", token), new("ContactPhone", "0212 111 11 11")]);

        var part = await BodyAsync(await owner.SendAsync(HttpMethod.Get, Page, null, [new("X-Requested-With", "XMLHttpRequest")]));

        Assert.DoesNotContain("<html", part, StringComparison.Ordinal);
        Assert.DoesNotContain("<iframe", part, StringComparison.Ordinal);
        Assert.Contains("data-success=\"Settings saved.", part, StringComparison.Ordinal);
        Assert.Equal(("Published", ""), State(part));
        Assert.Contains("<iframe", await BodyAsync(await owner.GetAsync(Page)), StringComparison.Ordinal);
    }

    /// <summary>Nothing is stored, each field has its own sentence, and everything typed is still there.</summary>
    [Fact]
    public async Task ARefusedStep_KeepsWhatWasTyped_AndStoresNothing()
    {
        await OwnChannelTestKit.OpenAsync(_web, _web.AlphaId);
        using var owner = await SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(Page);

        var unreadable = await BodyAsync(await owner.PostFormAsync($"{Page}/steps/delivery", Delivery(token, new()
        {
            ["DeliveryFee"] = "1.250", ["MinimumDeliveryAmount"] = "100001", ["PickupAddress"] = "Yeni <adres>", ["TakesMealCards"] = "true"
        })));
        Assert.Equal(["DeliveryFee", "MinimumDeliveryAmount", "TakesMealCards"], InvalidFields(unreadable));
        Assert.Equal(("1.250", "100001", "Yeni &lt;adres&gt;"), (ValueOf(unreadable, "DeliveryFee"), ValueOf(unreadable, "MinimumDeliveryAmount"), ValueOf(unreadable, "PickupAddress")));
        // "Meal card" without a card is no way to pay, and is not dropped silently.
        Assert.Contains("id=\"MealCardsError\"", unreadable, StringComparison.Ordinal);

        var day = await BodyAsync(await owner.PostFormAsync($"{Page}/steps/hours", Week(token, new() { ["Days[1].IsClosed"] = "false", ["Days[1].Opens"] = "", ["Days[1].Closes"] = "21:00" })));
        Assert.Equal(["Days[1].Opens"], InvalidFields(day));
        Assert.Equal("21:00", ValueOf(day, "Days[1].Closes"));

        // What only the service refuses comes back the same way. The page is published, so nothing may be missing.
        Assert.Equal(["ContactPhone"], InvalidFields(await BodyAsync(await owner.PostFormAsync($"{Page}/steps/phone", [new("__RequestVerificationToken", token), new("ContactPhone", "12")]))));
        Assert.Equal(["ContactPhone"], InvalidFields(await BodyAsync(await owner.PostFormAsync($"{Page}/steps/phone", [new("__RequestVerificationToken", token), new("ContactPhone", "")]))));
        var missing = await BodyAsync(await owner.PostFormAsync($"{Page}/steps/delivery", Delivery(token, new() { ["AcceptsCash"] = "false", ["DeliveryAreas"] = "" })));
        Assert.Equal(["DeliveryAreas", "AcceptsCash"], InvalidFields(missing));
        Assert.Contains("Enter opening hours for at least one day.", await BodyAsync(await owner.PostFormAsync($"{Page}/steps/hours", Week(token, []))), StringComparison.Ordinal);

        var stored = await SettingsAsync();
        Assert.True(stored.IsPublished);
        Assert.Equal((25m, "0212 000 00 00", "Kurgu Caddesi 1"), (stored.Settings.DeliveryFee, stored.Settings.ContactPhone, stored.Settings.PickupAddress));
        Assert.Equal(OwnChannelTestKit.Always, stored.Settings.OpeningHours.ToString());
    }

    /// <summary>What belongs to a way that is not offered is not on the screen: it refuses nothing and keeps its stored value.</summary>
    [Fact]
    public async Task WithoutAWay_ItsFieldsAreNotRead()
    {
        await OwnChannelTestKit.OpenAsync(_web, _web.AlphaId);
        using var owner = await SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(Page);

        AssertRedirect(Page, await owner.PostFormAsync($"{Page}/steps/delivery", Delivery(token, new() { ["OffersDelivery"] = "false", ["DeliveryFee"] = "abc", ["DeliveryAreas"] = "" })));
        var saved = (await SettingsAsync()).Settings;
        Assert.Equal((false, 25m, 2), (saved.OffersDelivery, saved.DeliveryFee, saved.DeliveryAreas.Count));

        AssertRedirect(Page, await owner.PostFormAsync($"{Page}/steps/delivery", Delivery(token, new() { ["OffersPickup"] = "false", ["PickupAddress"] = "" })));
        saved = (await SettingsAsync()).Settings;
        Assert.Equal((false, true, "Kurgu Caddesi 1"), (saved.OffersPickup, saved.OffersDelivery, saved.PickupAddress));

        // A request without the whole week is not the page's form, and must not close the missing days. The menu has its own addresses.
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostFormAsync($"{Page}/steps/hours", Week(token, []).Where(f => !f.Key.StartsWith("Days[6]", StringComparison.Ordinal)))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostFormAsync($"{Page}/steps/menu", [new("__RequestVerificationToken", token)])).StatusCode);
        Assert.Equal(OwnChannelTestKit.Always, (await SettingsAsync()).Settings.OpeningHours.ToString());
    }

    /// <summary>The right is given before the release setting: the page can be prepared, says why it cannot be published, and cannot be.</summary>
    [Fact]
    public async Task UntilTheRelease_ThePageCanBePrepared_ButNotPublished()
    {
        await using var web = await TenantSessionWebHost.StartAsync();
        await OwnChannelTestKit.OpenAsync(web, web.AlphaId, published: false);
        using var owner = await SignInAsync(UserRole.Owner, web: web);

        var page = await BodyAsync(await owner.GetAsync(Page));
        Assert.Equal(("Ready", ""), State(page));
        Assert.Matches("<button[^>]*disabled=\"disabled\"[^>]*data-publish>", page);
        Assert.Contains("id=\"setupNotReleased\"", page, StringComparison.Ordinal);
        await owner.PostFormAsync($"{Page}/publish-request", [new("__RequestVerificationToken", await owner.AntiforgeryTokenAsync(Page))]);
        Assert.Contains("Not published. Complete what is missing.", await BodyAsync(await owner.GetAsync(Page)), StringComparison.Ordinal);
        Assert.False((await SettingsAsync(web)).IsPublished);
    }

    /// <summary>A business without the right sees the platforms it had before, and nothing new.</summary>
    [Fact]
    public async Task ThePlatformFilters_OfferTheChannel_OnlyWithTheRight()
    {
        using var owner = await SignInAsync(UserRole.Owner);
        foreach (var granted in new[] { false, true })
        {
            if (granted)
                await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, true);
            foreach (var page in new[] { "/orders", "/reports" })
            {
                var html = await BodyAsync(await owner.GetAsync(page));
                Assert.Contains("<option value=\"Yemeksepeti\"", html, StringComparison.Ordinal);
                Assert.Equal(granted, html.Contains("<option value=\"OwnChannel\"", StringComparison.Ordinal));
            }
        }
    }

    /// <summary>The menu asks CentralDb. When that fails, the Owner loses the link, not the page.</summary>
    [Fact]
    public async Task WhenTheRightCannotBeRead_TheOtherPagesStillOpen()
    {
        await using var web = await TenantSessionWebHost.StartAsync(configureServices: services => services.AddScoped<IOwnChannelGate>(_ => new UnreadableGate()));
        using var owner = await SignInAsync(UserRole.Owner, web: web);

        var page = await owner.GetAsync("/settings/account");

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.DoesNotContain("own-channel", await BodyAsync(page), StringComparison.Ordinal);
        Assert.Contains(web.Logs.Entries, e => e.Contains("The own channel right could not be read", StringComparison.Ordinal));
    }

    private sealed class UnreadableGate : IOwnChannelGate
    {
        public Task<bool> IsOpenAsync(Guid tenantId, CancellationToken ct) => throw new TimeoutException("CentralDb does not answer.");
        public Task<OwnChannelAccess> GetAccessAsync(Guid tenantId, CancellationToken ct) => throw new TimeoutException("CentralDb does not answer.");
    }

    /// <summary>The step "delivery and payment" as the browser sends it.</summary>
    private static Dictionary<string, string> Delivery(string token, Dictionary<string, string> changes) => With(changes, new()
    {
        ["__RequestVerificationToken"] = token,
        ["OffersPickup"] = "true",
        ["OffersDelivery"] = "true",
        ["AcceptsCash"] = "true",
        ["PickupAddress"] = " Kurgu Caddesi 1 ",
        ["DeliveryFee"] = "24,90",
        ["MinimumDeliveryAmount"] = "150.5",
        ["DeliveryAreas"] = "Kurgu Mahallesi\r\n\r\n Deneme Mahallesi \r\nkurgu mahallesi"
    });

    /// <summary>The step "hours", with every day closed.</summary>
    private static Dictionary<string, string> Week(string token, Dictionary<string, string> changes)
    {
        var form = new Dictionary<string, string> { ["__RequestVerificationToken"] = token };
        for (var day = 0; day < 7; day++)
            (form[$"Days[{day}].IsClosed"], form[$"Days[{day}].Opens"], form[$"Days[{day}].Closes"]) = ("true", "10:00", "22:00");
        return With(changes, form);
    }

    private static Dictionary<string, string> With(Dictionary<string, string> changes, Dictionary<string, string> form)
    {
        foreach (var (name, value) in changes)
            form[name] = value;
        return form;
    }

    /// <summary>The page's state and the step that is open.</summary>
    private static (string State, string Step) State(string page) =>
        Regex.Match(page, "data-state=\"(\\w+)\" data-step=\"(\\w*)\"") is { Success: true } m ? (m.Groups[1].Value, m.Groups[2].Value) : throw new InvalidOperationException("No setup page.");

    /// <summary>The finished steps with the line each one shows.</summary>
    private static Dictionary<string, string> DoneSteps(string page) =>
        Regex.Matches(page, "<li class=\"wasla-setup__step is-done\" data-setup-step=\"(\\w+)\">.*?<bdi>(.*?)</bdi>", RegexOptions.Singleline).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);

    private static string[] InvalidFields(string page) =>
        Regex.Matches(page, "<(?:input|textarea|select)[^>]*aria-invalid=\"true\"[^>]*>").Select(m => Regex.Match(m.Value, " name=\"([^\"]+)\"").Groups[1].Value).ToArray();

    private static string ValueOf(string page, string name) =>
        Regex.Match(Regex.Matches(page, "<input[^>]*>").Select(m => m.Value).First(i => i.Contains($"name=\"{name}\"", StringComparison.Ordinal)), " value=\"([^\"]*)\"").Groups[1].Value;

    private async Task<OwnChannelSettingsView> SettingsAsync(TenantSessionWebHost? web = null)
    {
        web ??= _web;
        await using var scope = web.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IOwnChannelSettingsService>().GetAsync(web.AlphaId, Ct);
    }

    private async Task<List<CatalogProductView>> ProductsAsync(Guid tenantId)
    {
        await using var scope = _web.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<ICatalogService>().ListAsync(tenantId, Ct)).SelectMany(c => c.Products).ToList();
    }

    private async Task<TenantSessionClient> SignInAsync(UserRole role, Guid? tenantId = null, TenantSessionWebHost? web = null)
    {
        web ??= _web;
        var id = tenantId ?? web.AlphaId;
        var email = $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@example.test";
        web.SeedUser(id, email, role);
        var client = web.Client(id == web.AlphaId ? TenantSessionWebHost.AlphaHost : TenantSessionWebHost.BetaHost);
        await client.LoginAsync(email);
        return client;
    }

    private static Task<HttpResponseMessage> SendAsync(TenantSessionClient client, string address, string? token)
    {
        var parts = address.Split(' ');
        KeyValuePair<string, string>[] form =
            [new("name", "Yeni"), new("up", "true"), new("soldOut", "true"), new("hidden", "true"), .. token is null ? Array.Empty<KeyValuePair<string, string>>() : [new("__RequestVerificationToken", token)]];
        return parts[0] == "GET" ? client.GetAsync(parts[1]) : client.PostFormAsync(parts[1], form);
    }

    private static void AssertRedirect(string path, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.StartsWith(path, location.IsAbsoluteUri ? location.PathAndQuery : location.OriginalString, StringComparison.Ordinal);
    }

    private static Task<string> BodyAsync(HttpResponseMessage response) => response.Content.ReadAsStringAsync(Ct);
}
