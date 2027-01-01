using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Auth;
using Wasla.Web.Security;
using Wasla.Web.StatusPages;

namespace Wasla.UnitTests.Web;

/// <summary>One host for a class of status page tests, with the drawing chosen by the test.</summary>
public sealed class StatusPageHost : IAsyncLifetime
{
    internal TenantSessionWebHost Host { get; private set; } = null!;

    /// <summary>The position of the next drawing among those the page may show, wrapped around their number.</summary>
    public int Choice { get; set; }

    public async ValueTask InitializeAsync() =>
        Host = await TenantPostLoginRedirectTests.StartHostAsync(services =>
        {
            services.RemoveAll<StatusPageScenePicker>();
            services.AddSingleton(new StatusPageScenePicker(count => Choice % count));
        });

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

/// <summary>
/// The panel's own page for an empty 404 and for a form from an outdated page (WAS-118), through the real pipeline: tenant
/// resolution, the cookie scheme with session revalidation, the controllers and the compiled view, with two tenants.
/// The drawing is fixed by the test, so two answers can be compared byte for byte.
/// </summary>
public sealed class StatusPageWebTests : IClassFixture<StatusPageHost>
{
    private const string BodyMark = "class=\"wasla-status-page\"";
    private static readonly string[] Cultures = ["tr-TR", "en-US", "ar-SA", "ru-RU"];
    private static readonly KeyValuePair<string, string>[] Navigation =
    [
        new("Sec-Fetch-Mode", "navigate"), new("Sec-Fetch-Dest", "document"), new("Accept", "text/html,application/xhtml+xml,*/*;q=0.8")
    ];

    private readonly StatusPageHost _fixture;
    private readonly TenantSessionWebHost _host;

    public StatusPageWebTests(StatusPageHost fixture)
    {
        _fixture = fixture;
        _host = fixture.Host;
        fixture.Choice = 0;
    }

    // --- The choice of the drawing --------------------------------------------------------------------

    [Fact]
    public void Picker_NeverRepeatsTheLastDrawing_AndReachesEveryDrawingOfItsKind()
    {
        foreach (var kind in Enum.GetValues<StatusPageKind>())
        {
            var scenes = StatusPageScenePicker.ScenesOf(kind);
            foreach (var last in Enum.GetValues<StatusPageScene>())
            {
                var reached = new List<StatusPageScene>();
                var count = scenes.Contains(last) ? scenes.Count - 1 : scenes.Count;
                for (var i = 0; i < count; i++)
                {
                    var choice = i;
                    reached.Add(new StatusPageScenePicker(size =>
                    {
                        Assert.Equal(count, size);
                        return choice;
                    }).Pick(kind, last));
                }

                Assert.Equal(scenes.Where(scene => scene != last), reached);
            }
        }

        Assert.Equal([StatusPageScene.Bread, StatusPageScene.Milk], StatusPageScenePicker.ScenesOf(StatusPageKind.NotSaved));
        // Every other drawing is for a page that was not found.
        Assert.Equal(
            Enum.GetValues<StatusPageScene>().Except(StatusPageScenePicker.ScenesOf(StatusPageKind.NotSaved)).Order(),
            StatusPageScenePicker.ScenesOf(StatusPageKind.PageNotFound).Order());
    }

    // --- 404 ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("/no-such-page")]
    [InlineData("/print-bridge/devices/7d1b9f3a-0000-4000-8000-000000000001")]
    [InlineData("/settings/users/7d1b9f3a-0000-4000-8000-000000000001/edit")]
    // Answered by tenant resolution itself, before the tenant is looked up.
    [InlineData("/pilot")]
    public async Task AMissingPage_ShowsThePanelsPage_WithAWayBack(string path)
    {
        using var client = await SignedInAsync(UserRole.Owner);

        var response = await OpenAsync(client, path);
        var html = await HtmlAsync(response);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains(BodyMark, html, StringComparison.Ordinal);
        Assert.Contains("data-status-kind=\"PageNotFound\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/auth/login\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/orders\"", html, StringComparison.Ordinal);
        Assert.True(response.Headers.CacheControl?.NoStore);

        // The way back works: the sign-in page leads this signed-in user on to the panel.
        var back = await client.GetAsync("/auth/login");
        Assert.Equal("/dashboard", back.Headers.Location?.OriginalString);
    }

    /// <summary>
    /// An order of another restaurant, an order that never existed and a malformed id: the same status, the same headers
    /// and the same bytes, so the answer does not say which one it was.
    /// </summary>
    [Fact]
    public async Task ForeignUnknownAndMalformedOrders_GetTheSameAnswer()
    {
        var foreign = SeedOrder(_host.BetaId);
        var beta = _host.SeedUser(_host.BetaId, NewEmail(), UserRole.Owner);
        using (var owner = _host.Client(TenantSessionWebHost.BetaHost))
        {
            // The order is real: its own restaurant opens it.
            await owner.LoginAsync(beta.Email);
            Assert.Equal(HttpStatusCode.OK, (await OpenAsync(owner, $"/orders/details/{foreign:D}")).StatusCode);
        }

        using var client = await SignedInAsync(UserRole.Owner);
        var answers = new List<(HttpStatusCode Status, string Headers, string Html)>();
        foreach (var id in new[] { foreign.ToString("D"), Guid.NewGuid().ToString("D"), "not-an-order" })
        {
            client.Cookies.Remove(StatusPageMiddleware.LastSceneCookie);
            var response = await OpenAsync(client, $"/orders/details/{id}");
            var html = await HtmlAsync(response);
            Assert.DoesNotContain(id, html, StringComparison.OrdinalIgnoreCase);
            answers.Add((response.StatusCode, Headers(response), html));
        }

        Assert.Equal(HttpStatusCode.NotFound, answers[0].Status);
        Assert.Contains("data-status-kind=\"OrderNotFound\"", answers[0].Html, StringComparison.Ordinal);
        Assert.Contains("href=\"/orders\"", answers[0].Html, StringComparison.Ordinal);
        Assert.Contains("href=\"/orders/live-display\"", answers[0].Html, StringComparison.Ordinal);
        Assert.Equal(answers[0], answers[1]);
        Assert.Equal(answers[0], answers[2]);
        Assert.DoesNotContain(_host.BetaId.ToString("D"), answers[0].Html, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Without a sign-in no order is looked up: a well-formed id leads to the sign-in page, foreign or not.</summary>
    [Fact]
    public async Task WithoutASignIn_AnOrderAddressSaysNothingAboutTheOrder()
    {
        var foreign = SeedOrder(_host.BetaId);
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);

        foreach (var id in new[] { foreign, Guid.NewGuid() })
        {
            var response = await OpenAsync(client, $"/orders/details/{id:D}");
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.StartsWith("/auth/login?", new Uri(_host.BaseAddress, response.Headers.Location!).PathAndQuery, StringComparison.Ordinal);
        }

        var malformed = await OpenAsync(client, "/orders/details/not-an-order");
        var html = await HtmlAsync(malformed);
        Assert.Equal(HttpStatusCode.NotFound, malformed.StatusCode);
        Assert.Contains("data-status-kind=\"OrderNotFound\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("/orders/live-display", html, StringComparison.Ordinal);
    }

    // --- What keeps its own answer --------------------------------------------------------------------

    [Fact]
    public async Task ScriptsAndSubresources_KeepTheEmptyAnswer()
    {
        using var client = await SignedInAsync(UserRole.Owner);
        KeyValuePair<string, string>[][] requests =
        [
            [new("Sec-Fetch-Mode", "cors"), new("Sec-Fetch-Dest", "empty"), new("Accept", "text/html")],
            [new("Sec-Fetch-Mode", "navigate"), new("Sec-Fetch-Dest", "iframe"), new("Accept", "text/html")],
            [new("Accept", "application/json")],
            // The branch card's fragment request in a browser without Sec-Fetch headers.
            [new("Accept", "text/html"), new("X-Requested-With", "XMLHttpRequest")],
            []
        ];

        foreach (var headers in requests)
        {
            foreach (var path in new[] { "/no-such-page", $"/orders/{Guid.NewGuid():D}/detail-panel" })
            {
                var response = await client.SendAsync(HttpMethod.Get, path, null, headers);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                Assert.Empty(await HtmlAsync(response));
                Assert.DoesNotContain(client.LastSetCookies, c => c.StartsWith(StatusPageMiddleware.LastSceneCookie, StringComparison.Ordinal));
            }
        }
    }

    /// <summary>A plain HTTP address sends no Sec-Fetch headers; what the browser accepts decides there.</summary>
    [Fact]
    public async Task ABrowserWithoutSecFetchHeaders_GetsThePage()
    {
        using var client = await SignedInAsync(UserRole.Owner);

        var response = await client.SendAsync(HttpMethod.Get, "/no-such-page", null, [new("Accept", "text/html,application/xhtml+xml")]);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains(BodyMark, await HtmlAsync(response), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(TenantSessionWebHost.AlphaHost, "/api/print-bridge/setup/no-such-endpoint")]
    [InlineData(TenantSessionWebHost.AlphaHost, "/admin/no-such-page")]
    // The application entry: the pilot application does not exist there.
    [InlineData("app.wasla.local", "/pilot")]
    public async Task PrintBridgeCentralAdminAndTheApplicationHost_AreLeftAlone(string host, string path)
    {
        using var client = _host.Client(host);

        var response = await OpenAsync(client, path);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await HtmlAsync(response));
    }

    // --- 400: a form from an outdated page ------------------------------------------------------------

    [Fact]
    public async Task AFormFromAnEarlierSignIn_SaysThatNothingWasSaved()
    {
        using var client = await SignedInAsync(UserRole.Owner);
        var token = await client.AntiforgeryTokenAsync("/settings/users/create");
        // Another person signs in, in the same browser; the first tab stays open.
        var second = _host.SeedUser(_host.AlphaId, NewEmail(), UserRole.Owner);
        client.Cookies.Remove(TenantAuthCookieNames.Active);
        await client.LoginAsync(second.Email);

        var response = await client.SendAsync(HttpMethod.Post, "/settings/users/create", new FormUrlEncodedContent(
        [
            new("FullName", "Never Saved"), new("Email", "never@alpha.test"), new("Role", nameof(UserRole.Cashier)),
            new("Password", "Another-Horse-9"), new("ConfirmPassword", "Another-Horse-9"), new("__RequestVerificationToken", token)
        ]), Navigation);
        var html = await HtmlAsync(response);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("data-status-kind=\"NotSaved\"", html, StringComparison.Ordinal);
        Assert.Contains("NOT SAVED", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/auth/login\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("never@alpha.test", html, StringComparison.Ordinal);
        using var db = Alpha();
        Assert.False(db.AppUsers.Any(u => u.Email == "never@alpha.test"));
    }

    [Fact]
    public async Task ARefusedFormFromAScript_KeepsTheEmptyAnswer()
    {
        using var client = await SignedInAsync(UserRole.Owner);

        var response = await client.SendAsync(HttpMethod.Post, "/settings/users/create", new FormUrlEncodedContent([]),
            [new("Sec-Fetch-Mode", "cors"), new("Sec-Fetch-Dest", "empty")]);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await HtmlAsync(response));
    }

    /// <summary>Two sign-in tabs: the second one's form is outdated once the first has signed in, and leads to the panel.</summary>
    [Theory]
    [InlineData("/orders", "/auth/login?returnUrl=%2Forders", "/orders")]
    [InlineData("https://evil.example/", "/auth/login?returnUrl=https%3A%2F%2Fevil.example%2F", "/dashboard")]
    [InlineData(null, "/auth/login", "/dashboard")]
    public async Task ASecondSignInTab_GoesOnToThePanel(string? returnUrl, string redirect, string destination)
    {
        var owner = _host.SeedUser(_host.AlphaId, NewEmail(), UserRole.Owner);
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        var token = await client.AntiforgeryTokenAsync("/auth/login");
        await client.LoginAsync(owner.Email);
        var form = new List<KeyValuePair<string, string>>
        {
            new("Email", owner.Email), new("Password", TenantSessionWebHost.Password), new("__RequestVerificationToken", token)
        };
        if (returnUrl is not null)
            form.Add(new("ReturnUrl", returnUrl));

        var response = await client.SendAsync(HttpMethod.Post, "/auth/login", new FormUrlEncodedContent(form), Navigation);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(redirect, response.Headers.Location?.OriginalString);
        Assert.Equal(destination, (await client.GetAsync(redirect)).Headers.Location?.OriginalString);
    }

    // --- Texts and drawings ---------------------------------------------------------------------------

    [Fact]
    public async Task EveryDrawing_HasItsTextInEveryLanguage_AndNeverComesTwiceInARow()
    {
        using var client = await SignedInAsync(UserRole.Owner);
        foreach (var culture in Cultures)
        {
            SetCulture(client, culture);
            var titles = new Dictionary<string, string>();
            string? last = null;
            for (var i = 0; titles.Count < Enum.GetValues<StatusPageScene>().Length; i++)
            {
                Assert.True(i < 200, $"{culture}: only {string.Join(", ", titles.Keys.Order())} came in 200 answers.");
                // Every fourth answer is a refused form, taking its two drawings in turn.
                var notSaved = i % 4 == 3;
                _fixture.Choice = notSaved ? i / 4 : i;
                var response = notSaved
                    ? await client.SendAsync(HttpMethod.Post, "/settings/users/create", new FormUrlEncodedContent([]), Navigation)
                    : await OpenAsync(client, "/no-such-page");
                var html = await HtmlAsync(response);

                Assert.Contains($"lang=\"{culture}\" dir=\"{(culture == "ar-SA" ? "rtl" : "ltr")}\"", html, StringComparison.Ordinal);
                // A missing text would show its key.
                Assert.DoesNotContain("StatusPage.", html, StringComparison.Ordinal);
                var scene = Regex.Match(html, "data-scene=\"([a-z]+)\"").Groups[1].Value;
                Assert.NotEqual(last, scene);
                last = scene;
                titles[scene] = Regex.Match(html, "<h1>(.+?)</h1>").Groups[1].Value;
                // The small number stands above the title only where the drawing does not show it.
                Assert.Equal(scene is "bag" or "cat" or "fridge" or "tea", html.Contains("wasla-status-page__code\">404<", StringComparison.Ordinal));

                foreach (Match image in Regex.Matches(html, "src=\"(/images/status-pages/[a-z]+\\.svg)\""))
                    Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(image.Groups[1].Value)).StatusCode);
            }

            Assert.Equal(Enum.GetNames<StatusPageScene>().Select(n => n.ToLowerInvariant()).Order(), titles.Keys.Order());
            Assert.Equal(titles.Count, titles.Values.Distinct().Count());
        }
    }

    private static string NewEmail() => $"{Guid.NewGuid():N}@restaurant.test";

    private async Task<TenantSessionClient> SignedInAsync(UserRole role)
    {
        var user = _host.SeedUser(_host.AlphaId, NewEmail(), role);
        var client = _host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(user.Email);
        return client;
    }

    private static Task<HttpResponseMessage> OpenAsync(TenantSessionClient client, string path) =>
        client.SendAsync(HttpMethod.Get, path, null, Navigation);

    private static Task<string> HtmlAsync(HttpResponseMessage response) =>
        response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

    /// <summary>Every header but the time of the answer.</summary>
    private static string Headers(HttpResponseMessage response) =>
        string.Join('\n', response.Headers.Concat(response.Content.Headers)
            .Where(h => h.Key != "Date")
            .OrderBy(h => h.Key, StringComparer.Ordinal)
            .Select(h => $"{h.Key}: {string.Join(", ", h.Value)}"));

    private static void SetCulture(TenantSessionClient client, string culture) =>
        client.Cookies[CookieRequestCultureProvider.DefaultCookieName] =
            Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)));

    private Wasla.Infrastructure.Persistence.Tenant.TenantDbContext Alpha() =>
        new(new DbContextOptionsBuilder<Wasla.Infrastructure.Persistence.Tenant.TenantDbContext>()
            .UseSqlite(_host.Tenants.ConnectionStringFor(_host.AlphaId)).Options);

    private Guid SeedOrder(Guid tenantId)
    {
        var id = Guid.NewGuid();
        var code = $"TY-{id:N}";
        _host.Tenants.Seed(tenantId, db => db.Orders.Add(new Order
        {
            Id = id,
            Platform = FoodPlatform.TrendyolYemek,
            ExternalOrderId = code,
            ExternalOrderCode = code,
            IdempotencyKey = $"TrendyolYemek:{code}",
            StoreId = "store-1",
            InternalStatus = OrderStatus.New,
            PlatformStatus = "Created",
            CustomerName = "Derya Polat",
            CustomerPhone = "+90 500 000 00 09",
            CustomerAddress = "Örnek Mah. Deneme Sok. No: 5",
            TotalAmount = 210m,
            PaymentMethod = PaymentMethod.OnlinePayment,
            PaymentStatus = PaymentStatus.Paid,
            CreatedAtPlatform = DateTime.UtcNow,
            ReceivedAt = DateTime.UtcNow,
            RawPayloadJson = "{}",
            Items = [new OrderItem { ProductName = "Mercimek Çorbası", Quantity = 2, UnitPrice = 105m, TotalPrice = 210m }]
        }));
        return id;
    }
}
