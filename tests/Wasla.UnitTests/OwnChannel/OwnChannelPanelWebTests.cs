using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Domain.Enums;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.PlatformManagement;
using Wasla.Web.Areas.Tenant.Controllers;
using Wasla.Web.Security;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>
/// WAS-412 and WAS-415 over HTTP, through the real tenant pipeline (<see cref="TenantSessionWebHost"/>): who reaches the own
/// channel's panel pages, that they do not exist without the right, and what the settings page saves, publishes and stops.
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
        $"GET {Page}", $"POST {Page}", $"POST {Page}/publish", $"POST {Page}/stop", $"GET {Page}/qr",
        $"GET {Page}/menu", $"POST {Page}/menu/categories", $"POST {Page}/menu/categories/{Id}/rename", $"POST {Page}/menu/categories/{Id}/remove",
        $"POST {Page}/menu/categories/{Id}/move", $"POST {Page}/menu/products/{Id}/move", $"POST {Page}/menu/products/{Id}/sold-out",
        $"POST {Page}/menu/products/{Id}/remove", $"GET {Page}/menu/products/new", $"GET {Page}/menu/products/{Id}", $"POST {Page}/menu/products/new",
        $"POST {Page}/menu/products/{Id}", $"GET {Page}/menu/products/{Id}/photo", $"GET {Page}/menu/products/preview",
        $"GET {Page}/menu/import/trendyol-go", $"GET {Page}/menu/import/excel", $"GET {Page}/menu/import/excel/template",
        $"POST {Page}/menu/import/excel", LostReview, $"POST {Page}/menu/import/review"
    ];

    /// <summary>A reload of the import's review page: it has no list any more and leads back to the menu.</summary>
    private const string LostReview = $"GET {Page}/menu/import/review";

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
        Assert.Equal([typeof(OwnChannelController), typeof(OwnChannelMenuController), typeof(OwnChannelMenuImportController)], controllers);

        Assert.All(controllers, controller =>
        {
            Assert.NotNull(controller.GetCustomAttribute<OwnChannelRequiredAttribute>());
            Assert.True(controller.GetCustomAttribute<ResponseCacheAttribute>()!.NoStore);
            var policy = Assert.Single(controller.GetCustomAttributes<AuthorizeAttribute>());
            Assert.Equal((AuthSchemes.Tenant, TenantPolicies.TenantManagerOrOwner), (policy.AuthenticationSchemes, policy.Policy));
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
                Assert.Equal(address == LostReview ? HttpStatusCode.Redirect : HttpStatusCode.OK, (await SendAsync(client, address, null)).StatusCode);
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
        var betaToken = await beta.AntiforgeryTokenAsync(Page);
        foreach (var write in new[] { "sold-out", "move", "remove" })
            AssertRedirect($"{Page}/menu", await SendAsync(beta, $"POST {Page}/menu/products/{Id}/{write}", betaToken));
        var ayran = Assert.Single(await ProductsAsync(_web.AlphaId), p => p.Id == OwnChannelTestKit.Ayran);
        Assert.False(ayran.IsSoldOut);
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

    /// <summary>From nothing to a published page and back, as the page does it.</summary>
    [Fact]
    public async Task TheOwner_FillsInTheSettings_Publishes_AndStops()
    {
        await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, true);
        _web.Tenants.Seed(_web.AlphaId, db => db.CatalogCategories.Add(OwnChannelTestKit.Menu()));
        using var owner = await SignInAsync(UserRole.Owner);

        var page = await BodyAsync(await owner.GetAsync(Page));
        Assert.Contains("data-own-channel-state=\"incomplete\"", page, StringComparison.Ordinal);
        Assert.Equal(["NoFulfillment", "NoContactPhone", "NoOpeningHours"], Missing(page));
        Assert.Matches("<button[^>]*disabled=\"disabled\"[^>]*>Publish</button>", page);
        // The address is the restaurant's own host, and the picture and the file say the same address.
        Assert.Contains("href=\"http://alpha.app.wasla.local/order\"", page, StringComparison.Ordinal);
        Assert.Contains("src=\"data:image/svg&#x2B;xml;base64,", page, StringComparison.Ordinal);
        var qr = await owner.GetAsync($"{Page}/qr");
        Assert.Equal(("image/png", "attachment"), (qr.Content.Headers.ContentType!.MediaType, qr.Content.Headers.ContentDisposition!.DispositionType));
        Assert.Equal<byte>([0x89, (byte)'P', (byte)'N', (byte)'G'], (await qr.Content.ReadAsByteArrayAsync(Ct)).Take(4));

        var token = await owner.AntiforgeryTokenAsync(Page);
        AssertRedirect(Page, await owner.PostFormAsync($"{Page}/publish", [new("__RequestVerificationToken", token)]));
        Assert.False((await SettingsAsync()).IsPublished);
        Assert.Null(FirstPublished());

        // Friday ends on the next day, Sunday is open all day, and the other days are closed.
        AssertRedirect(Page, await owner.PostFormAsync(Page, Form(token, new()
        {
            ["Days[4].IsClosed"] = "false", ["Days[4].Opens"] = "11:00", ["Days[4].Closes"] = "02:00",
            ["Days[6].IsClosed"] = "false", ["Days[6].Opens"] = "00:00", ["Days[6].Closes"] = "00:00"
        })));
        var saved = (await SettingsAsync()).Settings;
        Assert.Equal((true, true, true, false), (saved.OffersPickup, saved.OffersDelivery, saved.AcceptsCash, saved.AcceptsCard));
        Assert.Equal(("0212 000 00 00", "Kurgu Caddesi 1", 24.90m, 150.5m), (saved.ContactPhone, saved.PickupAddress, saved.DeliveryFee, saved.MinimumDeliveryAmount));
        Assert.Equal(["Kurgu Mahallesi", "Deneme Mahallesi"], saved.DeliveryAreas);
        Assert.Equal("0=00:00-00:00;5=11:00-02:00", saved.OpeningHours.ToString());

        page = await BodyAsync(await owner.GetAsync(Page));
        Assert.Contains("data-own-channel-state=\"stopped\"", page, StringComparison.Ordinal);
        Assert.Equal("24.90", ValueOf(page, "DeliveryFee"));
        Assert.Equal("02:00", ValueOf(page, "Days[4].Closes"));
        // A closed day offers the hours of an open one.
        Assert.Equal("11:00", ValueOf(page, "Days[0].Opens"));

        AssertRedirect(Page, await owner.PostFormAsync($"{Page}/publish", [new("__RequestVerificationToken", token)]));
        Assert.Contains("data-own-channel-state=\"published\"", await BodyAsync(await owner.GetAsync(Page)), StringComparison.Ordinal);
        var first = FirstPublished();
        Assert.NotNull(first);
        AssertRedirect(Page, await owner.PostFormAsync($"{Page}/stop", [new("__RequestVerificationToken", token)]));
        Assert.False((await SettingsAsync()).IsPublished);

        // The charge starts with the first time; publishing again is not a new start.
        AssertRedirect(Page, await owner.PostFormAsync($"{Page}/publish", [new("__RequestVerificationToken", token)]));
        Assert.Equal(first, FirstPublished());
    }

    private DateTime? FirstPublished()
    {
        DateTime? first = null;
        _web.Tenants.Seed(_web.AlphaId, db => first = db.OwnChannelSettings.Select(s => s.FirstPublishedAtUtc).SingleOrDefault());
        return first;
    }

    /// <summary>Nothing is stored, each field has its own sentence, and everything typed is still there.</summary>
    [Fact]
    public async Task ARefusedForm_KeepsWhatWasTyped_AndStoresNothing()
    {
        await OwnChannelTestKit.OpenAsync(_web, _web.AlphaId);
        using var owner = await SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(Page);

        var unreadable = await BodyAsync(await owner.PostFormAsync(Page, Form(token, new()
        {
            ["DeliveryFee"] = "1.250", ["MinimumDeliveryAmount"] = "100001", ["Days[1].IsClosed"] = "false", ["Days[1].Opens"] = "", ["PickupAddress"] = "Yeni <adres>"
        })));
        Assert.Equal(["DeliveryFee", "MinimumDeliveryAmount", "Days[1].Opens", "Days[1].Closes"], InvalidFields(unreadable));
        Assert.Equal(("1.250", "100001"), (ValueOf(unreadable, "DeliveryFee"), ValueOf(unreadable, "MinimumDeliveryAmount")));
        Assert.Contains("Yeni &lt;adres&gt;</textarea>", unreadable, StringComparison.Ordinal);

        Assert.Contains("Not saved. Correct the marked fields.", unreadable, StringComparison.Ordinal);

        // What only the service refuses comes back the same way. The page is published, so nothing may be missing.
        var missing = await BodyAsync(await owner.PostFormAsync(Page, Form(token, new() { ["AcceptsCash"] = "false", ["ContactPhone"] = "12", ["DeliveryAreas"] = "" })));
        Assert.Equal(["ContactPhone"], InvalidFields(missing));
        Assert.Contains("Not saved. Correct the marked fields.", missing, StringComparison.Ordinal);
        missing = await BodyAsync(await owner.PostFormAsync(Page, Form(token, new() { ["AcceptsCash"] = "false", ["ContactPhone"] = "", ["DeliveryAreas"] = "" })));
        Assert.Equal(["DeliveryAreas", "AcceptsCash", "ContactPhone"], InvalidFields(missing));
        Assert.Contains("Enter opening hours for at least one day.", missing, StringComparison.Ordinal);
        Assert.Contains("While the page is published, its details must stay complete.", missing, StringComparison.Ordinal);

        var stored = await SettingsAsync();
        Assert.True(stored.IsPublished);
        Assert.Equal((25m, "0212 000 00 00", "Kurgu Caddesi 1"), (stored.Settings.DeliveryFee, stored.Settings.ContactPhone, stored.Settings.PickupAddress));
    }

    /// <summary>Without delivery its fields are not on the screen: they refuse nothing and keep their stored values.</summary>
    [Fact]
    public async Task WithoutDelivery_ItsFieldsAreNotRead()
    {
        await OwnChannelTestKit.OpenAsync(_web, _web.AlphaId);
        using var owner = await SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(Page);

        AssertRedirect(Page, await owner.PostFormAsync(Page, Form(token, new()
        {
            ["OffersDelivery"] = "false", ["DeliveryFee"] = "abc", ["DeliveryAreas"] = "", ["Days[0].IsClosed"] = "false"
        })));

        var saved = (await SettingsAsync()).Settings;
        Assert.False(saved.OffersDelivery);
        Assert.Equal((25m, 2), (saved.DeliveryFee, saved.DeliveryAreas.Count));

        // A request without the whole week is not the page's form, and must not close the missing days.
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostFormAsync(Page, Form(token, []).Where(f => !f.Key.StartsWith("Days[6]", StringComparison.Ordinal)))).StatusCode);
        Assert.Equal("1=10:00-22:00", (await SettingsAsync()).Settings.OpeningHours.ToString());
    }

    /// <summary>The right is given before the release setting: the page can be prepared, says why it cannot be published, and cannot be.</summary>
    [Fact]
    public async Task UntilTheRelease_ThePageCanBePrepared_ButNotPublished()
    {
        await using var web = await TenantSessionWebHost.StartAsync();
        await OwnChannelTestKit.OpenAsync(web, web.AlphaId, published: false);
        using var owner = await SignInAsync(UserRole.Owner, web: web);

        Assert.Equal(["NotReleased"], Missing(await BodyAsync(await owner.GetAsync(Page))));
        await owner.PostFormAsync($"{Page}/publish", [new("__RequestVerificationToken", await owner.AntiforgeryTokenAsync(Page))]);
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

    /// <summary>The settings form as the browser sends it, complete but for the opening hours: every day is closed.</summary>
    private static Dictionary<string, string> Form(string token, Dictionary<string, string> changes)
    {
        var form = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["OffersPickup"] = "true",
            ["OffersDelivery"] = "true",
            ["AcceptsCash"] = "true",
            ["AcceptsCard"] = "false",
            ["ContactPhone"] = " 0212 000 00 00 ",
            ["PickupAddress"] = "Kurgu Caddesi 1",
            ["DeliveryFee"] = "24,90",
            ["MinimumDeliveryAmount"] = "150.5",
            ["DeliveryAreas"] = "Kurgu Mahallesi\r\n\r\n Deneme Mahallesi \r\nkurgu mahallesi"
        };
        for (var day = 0; day < 7; day++)
            (form[$"Days[{day}].IsClosed"], form[$"Days[{day}].Opens"], form[$"Days[{day}].Closes"]) = ("true", "10:00", "22:00");
        foreach (var (name, value) in changes)
            form[name] = value;
        return form;
    }

    private static string[] Missing(string page) => Regex.Matches(page, "data-missing=\"(\\w+)\"").Select(m => m.Groups[1].Value).ToArray();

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
            [new("name", "Yeni"), new("up", "true"), new("soldOut", "true"), .. token is null ? Array.Empty<KeyValuePair<string, string>>() : [new("__RequestVerificationToken", token)]];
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
