using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.Signup;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>
/// The order page at the root of a restaurant's short address (<c>{slug}.wasla.local</c>, WAS-429), through the real pipeline.
/// That no other route of the application answers there is <see cref="Routing.TenantHostPublicSiteTests"/>.
/// </summary>
public sealed class OrderPageHostWebTests : IAsyncLifetime
{
    private const string Own = "alpha.wasla.local";
    private const string Panel = TenantSessionWebHost.AlphaHost;

    private TenantSessionWebHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _host = await TenantSessionWebHost.StartAsync(configuration: new Dictionary<string, string?>(OwnChannelTestKit.Released)
        {
            ["Wasla:TenantOnboarding:OrderPageBaseDomain"] = "wasla.local"
        });
        await OwnChannelTestKit.OpenAsync(_host, _host.AlphaId);
        _host.Tenants.Seed(_host.AlphaId, db => db.RestaurantLogos.Add(new() { Id = OwnChannelSettings.SingletonId, Content = [1, 2, 3], ContentType = "image/png", Version = "v1" }));
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData(Own)]
    [InlineData("ALPHA.Wasla.Local")]
    [InlineData("alpha.wasla.local.")]
    public async Task ACustomer_OrdersAtTheRoot_AndEveryLinkStaysThere(string host)
    {
        using var client = _host.Client(host);

        var page = await client.GetAsync("/");
        var html = await BodyAsync(page);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("noindex", Assert.Single(page.Headers.GetValues("X-Robots-Tag")));
        Assert.Contains("Karışık Pizza", html);
        Assert.Contains("action=\"/submit\"", html);
        Assert.Contains("href=\"/status\"", html);
        Assert.Contains("returnUrl=%2F\"", html);
        var logo = await client.GetAsync(Regex.Match(html, "src=\"(/logo[^\"]*)\"").Groups[1].Value);
        Assert.Equal((HttpStatusCode.OK, "image/png"), (logo.StatusCode, logo.Content.Headers.ContentType?.MediaType));

        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(HttpMethod.Post, "/submit", JsonContent.Create(StorefrontWebTests.Order()))).StatusCode);
        var answer = await StorefrontWebTests.SubmitAsync(client, StorefrontWebTests.Order(), at: "");
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var placed = await answer.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.StartsWith("/status#", placed.GetProperty("statusUrl").GetString());

        var status = await BodyAsync(await client.GetAsync("/status"));
        Assert.Contains("data-url=\"/status/data\"", status);
        Assert.Contains("href=\"/\"", status);
        Assert.Contains("returnUrl=%2Fstatus", status);
        var read = await StorefrontWebTests.ReadStatusAsync(client, placed.GetProperty("statusKey").GetString()!, at: "");
        Assert.Contains("data-state=\"New\"", await BodyAsync(read));

        // The language is chosen on this address and leads back to it.
        Assert.Equal("/status", (await client.GetAsync("/culture/set?culture=ar-SA&returnUrl=%2Fstatus")).Headers.Location!.OriginalString);
        Assert.Contains("dir=\"rtl\"", await BodyAsync(await client.GetAsync("/")));
        Assert.DoesNotContain("/order", html + status + placed);
    }

    [Fact]
    public async Task ThePanelsAddress_LeadsToTheShortOne_AndAnOpenPageStillFinishes()
    {
        using var client = _host.Client(Panel);

        foreach (var (asked, led) in new[] { ("/order", ""), ("/order?utm_source=kart", "?utm_source=kart"), ("/order/status", "/status") })
        {
            var answer = await client.GetAsync(asked);
            Assert.Equal((HttpStatusCode.Redirect, "http://" + Own + led), (answer.StatusCode, answer.Headers.Location!.OriginalString));
        }

        // A page that was opened before the address moved sends its order and follows it where it is.
        var token = await client.AntiforgeryTokenAsync("/auth/login");
        var placed = await StorefrontWebTests.SubmitAsync(client, StorefrontWebTests.Order(), token);
        Assert.Equal(HttpStatusCode.OK, placed.StatusCode);
        var key = (await placed.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("statusKey").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await StorefrontWebTests.ReadStatusAsync(client, key)).StatusCode);
    }

    /// <summary>The same answers as on the panel's address: who has no page there has none here.</summary>
    [Fact]
    public async Task WithoutAPage_TheAnswersAreThoseOfToday()
    {
        // A restaurant without the channel, and one whose right ended.
        using var beta = _host.Client("beta.wasla.local");
        await AssertClosedAsync(beta);
        using var alpha = _host.Client(Own);
        await OwnChannelTestKit.SetRightAsync(_host, _host.AlphaId, false);
        await AssertClosedAsync(alpha);

        // No restaurant, a registration that waits, a name that is nobody's, and a name in front of the restaurant's.
        var applicant = new SentinelApplicant(PendingRegistrationStatus.PaymentSucceeded);
        await using (var central = _host.Central.CreateContext())
        {
            central.PendingRegistrations.Add(applicant.Entity);
            await central.SaveChangesAsync(Ct);
        }
        foreach (var host in new[] { "nobody.wasla.local", $"{applicant.Entity.Slug}.wasla.local", "mail.wasla.local", "a.alpha.wasla.local" })
            await AssertUnknownAsync(host);

        // A restaurant that Wasla Orders no longer serves, on a host that has not looked it up yet.
        await using var other = await TenantSessionWebHost.StartAsync(configuration: new Dictionary<string, string?> { ["Wasla:TenantOnboarding:OrderPageBaseDomain"] = "wasla.local" });
        await using (var central = other.Central.CreateContext())
            await central.Tenants.Where(t => t.Id == other.BetaId).ExecuteUpdateAsync(s => s.SetProperty(t => t.Product, TenantProduct.Pos), Ct);
        await AssertUnknownAsync("beta.wasla.local", other);

        async Task AssertClosedAsync(TenantSessionClient client)
        {
            var closed = await client.GetAsync("/");
            Assert.Equal(HttpStatusCode.NotFound, closed.StatusCode);
            Assert.Contains("not taking orders", await BodyAsync(closed));
        }

        async Task AssertUnknownAsync(string name, TenantSessionWebHost? at = null)
        {
            using var client = (at ?? _host).Client(name);
            foreach (var path in new[] { "/", "/status", "/auth/login", $"/signup/pending/{applicant.Id}" })
                Assert.Equal("/tenant-not-found?host=" + name, (await client.GetAsync(path)).Headers.Location?.OriginalString);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/tenant-not-found?host=" + name)).StatusCode);
        }
    }

    [Fact]
    public async Task AnAddressWithoutAPage_LeadsBackToTheMenu_AndSaysNothingOfThePanel()
    {
        using var client = _host.Client(Own);

        foreach (var path in new[] { "/menu", "/order", "/order/status", "/dashboard", "/auth/login", "/admin", "/api/print-bridge/jobs/claim" })
        {
            var answer = await client.SendAsync(HttpMethod.Get, path, null, [new("Accept", "text/html")]);
            var html = await BodyAsync(answer);
            Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
            Assert.Contains("There is no page at this address", html);
            Assert.Contains("<bdi>Restaurant alpha</bdi>", html);
            Assert.Equal(["/"], Regex.Matches(html, "<a class=\"sf-link\" href=\"([^\"]*)\"").Select(m => m.Groups[1].Value));
            Assert.DoesNotContain("wasla-status-page", html);
        }

        // The unknown-restaurant page is not this restaurant's.
        Assert.Equal("/", (await client.GetAsync("/tenant-not-found?host=" + Own)).Headers.Location?.OriginalString);
    }

    /// <summary>A session belongs to the host it was made on. No cookie names a wider domain, and one that is brought along opens nothing.</summary>
    [Fact]
    public async Task NoCookie_ReachesOverFromThePanel_OrTheMarketingSite()
    {
        _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        using var panel = _host.Client(Panel);
        using var marketing = _host.Client("wasla.local");
        using var own = _host.Client(Own);
        var set = new List<string>();

        await panel.LoginAsync("owner@alpha.test");
        set.AddRange(panel.LastSetCookies);
        foreach (var (client, path) in new[] { (panel, "/own-channel"), (panel, "/culture/set?culture=ru-RU&returnUrl=/"), (marketing, "/signup"), (marketing, "/culture/set?culture=ru-RU&returnUrl=/"), (own, "/"), (own, "/culture/set?culture=ru-RU&returnUrl=/") })
        {
            await client.GetAsync(path);
            set.AddRange(client.LastSetCookies);
        }

        Assert.True(set.Count >= 5, string.Join('\n', set.Select(c => c.Split('=')[0])));
        Assert.All(set, c => Assert.DoesNotContain("domain=", c, StringComparison.OrdinalIgnoreCase));

        using var carried = panel.ReplayTo(_host.BaseAddress, Own);
        Assert.Equal(HttpStatusCode.NotFound, (await carried.GetAsync("/own-channel")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await carried.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task BothAddresses_ShareTheLimitOfOrders()
    {
        using var own = _host.Client(Own);
        using var panel = _host.Client(Panel);
        var onOwn = await StorefrontWebTests.TokenAsync(own, at: "");
        var onPanel = await panel.AntiforgeryTokenAsync("/auth/login");
        var answers = new List<HttpStatusCode>();
        for (var i = 0; i < 7; i++)
        {
            answers.Add((await StorefrontWebTests.SubmitAsync(own, StorefrontWebTests.Order(total: 1m), onOwn, at: "")).StatusCode);
            answers.Add((await StorefrontWebTests.SubmitAsync(panel, StorefrontWebTests.Order(total: 1m), onPanel)).StatusCode);
        }

        Assert.Equal(10, answers.Count(a => a == HttpStatusCode.Conflict));
        Assert.Equal(4, answers.Count(a => a == HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public async Task ThePanel_ShowsTheShortAddress_Everywhere()
    {
        _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        _host.SeedUser(_host.BetaId, "owner@beta.test", UserRole.Owner);
        using var owner = _host.Client(Panel);
        await owner.LoginAsync("owner@alpha.test");

        var setup = await BodyAsync(await owner.GetAsync("/own-channel"));
        Assert.Contains("data-order-page-link>alpha<span>.wasla.local</span>", setup);
        Assert.Contains("data-copy=\"http://alpha.wasla.local\"", setup);
        Assert.DoesNotContain("app.wasla.local/order", setup);
        Assert.DoesNotContain("app.wasla.local/order", await BodyAsync(await owner.GetAsync("/own-channel/preview")));
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/own-channel/qr")).StatusCode);

        using var other = _host.Client(TenantSessionWebHost.BetaHost);
        await other.LoginAsync("owner@beta.test");
        Assert.Contains(">beta.wasla.local</bdi>", await BodyAsync(await other.GetAsync("/own-channel/introduction")));
    }

    private static async Task<string> BodyAsync(HttpResponseMessage response) =>
        WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
}
