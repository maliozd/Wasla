using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Localization;
using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The restaurant's Yemeksepeti page (WAS-328, Figma 2812:5535) through the real tenant application
/// (<see cref="TenantSessionWebHost"/>: real tenant resolution, cookie scheme, role policies, antiforgery, controllers,
/// Razor views and services over SQLite): the restaurant gives only its link or code, never a credential or a Remote ID;
/// each setup state reads as the design says in every culture; only an Owner of the tenant reaches it. Synthetic values.
/// </summary>
public sealed class YemeksepetiConnectionWebTests : IAsyncLifetime
{
    private const string Page = "/platform-connections/yemeksepeti";
    private const string Link = "https://www.yemeksepeti.com/restaurant/ab12/ornek-lokanta";

    private TenantSessionWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantSessionWebHost.StartAsync();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("tr-TR", "ltr")]
    [InlineData("en-US", "ltr")]
    [InlineData("ar-SA", "rtl")]
    [InlineData("ru-RU", "ltr")]
    public async Task TheForm_AsksOnlyForTheLinkOrCode_InEveryCulture(string culture, string direction)
    {
        using var owner = await OwnerAsync(culture);

        var html = await HtmlAsync(owner, Page);

        Assert.Contains($"dir=\"{direction}\"", html);
        var form = Between(html, $"action=\"{Page}\"", "</form>");
        var fields = Regex.Matches(form, "name=\"([^\"]+)\"").Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "IsCorrection", "RestaurantReference", "__RequestVerificationToken" }, fields);
        // A link or a code, never a Wasla login: no password field, and the browser must not fill one in.
        Assert.DoesNotContain("type=\"password\"", form);
        var input = Regex.Match(form, "<input\\b[^>]*name=\"RestaurantReference\"[^>]*>").Value;
        Assert.Contains("autocomplete=\"off\"", input);
        Assert.Contains("type=\"text\"", input);
        foreach (var key in new[]
                 {
                     "PlatformConnections.Yemeksepeti.ConnectTitle", "PlatformConnections.Yemeksepeti.ConnectIntro",
                     "PlatformConnections.Yemeksepeti.ReferenceLabel", "PlatformConnections.Yemeksepeti.ReferenceHelp",
                     "PlatformConnections.Yemeksepeti.Submit", "PlatformConnections.Yemeksepeti.WhatNext",
                     "PlatformConnections.Yemeksepeti.Step.Mapping.Body.Open", "PlatformConnections.Yemeksepeti.Step.Connected.Title"
                 })
            Assert.Contains(Encoded(culture, key), html);
        AssertNoRawKeys(html);
        foreach (var absent in new[] { "ApiKey", "ApiSecret", "StoreId", "Remote ID", "client id", "chain" })
            Assert.DoesNotContain(absent, form, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ALink_StartsTheSetup_AndThePageShowsItsStatus_WithoutTheRemoteIdOrACredential()
    {
        using var owner = await OwnerAsync("tr-TR");

        var response = await PostAsync(owner, Link);

        AssertRedirectsTo(response, Page);
        var setup = Assert.Single(Setups());
        var connection = Assert.Single(Connections(_host.AlphaId));
        Assert.Equal(setup.RemoteId, connection.StoreId);
        Assert.Equal((string.Empty, string.Empty), (connection.EncryptedApiKey, connection.EncryptedApiSecret));

        var html = await HtmlAsync(owner, Page);
        Assert.Contains("data-ys-state=\"AwaitingApproval\"", html);
        Assert.Contains(Encoded("tr-TR", "PlatformConnections.Status.AwaitingApproval"), html);
        Assert.Contains(Encoded("tr-TR", "PlatformConnections.Yemeksepeti.Subtitle.AwaitingApproval"), html);
        Assert.Contains("data-ys-step=\"Mapping\" data-ys-step-state=\"Current\"", html);
        Assert.Contains(Encoded("tr-TR", "PlatformConnections.Yemeksepeti.Step.Mapping.Body.Open"), html);
        Assert.Contains(Link, html);
        Assert.DoesNotContain(setup.RemoteId, html);

        var list = await HtmlAsync(owner, "/platform-connections");
        var row = Between(list, $"data-connection-id=\"{connection.Id}\"", "</li>");
        Assert.Contains("data-pc-state=\"AwaitingApproval\"", row);
        Assert.Contains($"href=\"{Page}\"", row);
        Assert.DoesNotContain(setup.RemoteId, list);
    }

    [Theory]
    [InlineData("", "PlatformConnections.Yemeksepeti.Error.Required")]
    [InlineData("https://www.trendyol.com/restaurant/ab12/x", "PlatformConnections.Yemeksepeti.Error.NotRecognised")]
    public async Task AnUnusableLink_IsExplained_AndNothingIsCreated(string input, string messageKey)
    {
        using var owner = await OwnerAsync("en-US");

        var response = await PostAsync(owner, input);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(Encoded("en-US", messageKey), await response.Content.ReadAsStringAsync(Ct));
        Assert.Empty(Setups());
        Assert.Empty(Connections(_host.AlphaId));
    }

    public static TheoryData<YemeksepetiLinkStatus, YemeksepetiLinkProblem?, string, string, bool> States => new()
    {
        { YemeksepetiLinkStatus.SentToProvider, null, "AwaitingApproval", "PlatformConnections.Status.AwaitingApproval", false },
        { YemeksepetiLinkStatus.AwaitingFirstOrder, null, "AwaitingFirstOrder", "PlatformConnections.Status.AwaitingFirstOrder", false },
        { YemeksepetiLinkStatus.Connected, null, "Ready", "PlatformConnections.Status.Ready", false },
        { YemeksepetiLinkStatus.Problem, YemeksepetiLinkProblem.RestaurantNotFound, "Error", "PlatformConnections.Status.Error", true },
        { YemeksepetiLinkStatus.Problem, YemeksepetiLinkProblem.FirstOrderNotRouted, "Error", "PlatformConnections.Status.Error", false }
    };

    [Theory]
    [MemberData(nameof(States))]
    public async Task EachSetupState_ReadsAsTheDesignSays(
        YemeksepetiLinkStatus status, YemeksepetiLinkProblem? problem, string state, string badgeKey, bool restaurantFixes)
    {
        using var owner = await OwnerAsync("tr-TR");
        await PostAsync(owner, Link);
        SetStatus(status, problem);
        if (status == YemeksepetiLinkStatus.Connected)
            SeedOrder(Assert.Single(Setups()).RemoteId, new DateTime(2026, 12, 21, 10, 58, 0, DateTimeKind.Utc));

        var html = await HtmlAsync(owner, Page);

        Assert.Contains($"data-ys-state=\"{state}\"", html);
        Assert.Contains(Encoded("tr-TR", badgeKey), html);
        Assert.Equal(restaurantFixes, html.Contains($"href=\"{Page}/correct\"", StringComparison.Ordinal) && html.Contains(Encoded("tr-TR", "PlatformConnections.Yemeksepeti.Fix"), StringComparison.Ordinal));
        if (problem is { } p)
        {
            var reason = p == YemeksepetiLinkProblem.RestaurantNotFound ? "RestaurantNotFound" : "FirstOrderNotRouted";
            Assert.Contains(Encoded("tr-TR", $"PlatformConnections.Yemeksepeti.Problem.{reason}"), html);
            Assert.Contains(Encoded("tr-TR", $"PlatformConnections.Yemeksepeti.Problem.{reason}.Action"), html);
            Assert.Contains("data-ys-step-state=\"Problem\"", html);
        }

        if (status == YemeksepetiLinkStatus.Connected)
        {
            Assert.DoesNotContain("data-ys-step-state=\"Current\"", html);
            Assert.Contains(Encoded("tr-TR", "PlatformConnections.Time.LastOrder"), html);
            // 10:58 UTC is 13:58 in Türkiye.
            Assert.Contains("13:58", html);
        }

        AssertNoRawKeys(html);
    }

    [Fact]
    public async Task TheRestaurantCorrectsItsLink_BeforeMapping_KeepingItsRemoteId()
    {
        using var owner = await OwnerAsync("tr-TR");
        await PostAsync(owner, "aa11");
        SetStatus(YemeksepetiLinkStatus.Problem, YemeksepetiLinkProblem.RestaurantNotFound);
        var remoteId = Assert.Single(Setups()).RemoteId;

        var form = await HtmlAsync(owner, $"{Page}/correct");
        Assert.Contains("value=\"aa11\"", Regex.Match(form, "<input\\b[^>]*name=\"RestaurantReference\"[^>]*>").Value);
        Assert.Contains(Encoded("tr-TR", "PlatformConnections.Yemeksepeti.Resubmit"), form);

        AssertRedirectsTo(await PostAsync(owner, Link, correction: true), Page);

        var setup = Assert.Single(Setups());
        Assert.Equal((remoteId, "ab12", YemeksepetiLinkStatus.Requested), (setup.RemoteId, setup.VendorCode, setup.Status));

        // Once mapped, the correction form leads back to the page and a posted correction changes nothing.
        SetStatus(YemeksepetiLinkStatus.AwaitingFirstOrder, null);
        var closed = await owner.GetAsync($"{Page}/correct");
        AssertRedirectsTo(closed, Page);
        var refused = await PostAsync(owner, "zz99", correction: true);
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains(Encoded("tr-TR", "PlatformConnections.Yemeksepeti.Error.NotCorrectable"), await refused.Content.ReadAsStringAsync(Ct));
        Assert.Equal("ab12", Assert.Single(Setups()).VendorCode);
    }

    [Fact]
    public async Task TheGenericForms_LeadToThisPage_AndNeverEditAYemeksepetiConnection()
    {
        using var owner = await OwnerAsync("tr-TR");
        await PostAsync(owner, Link);
        var id = Assert.Single(Connections(_host.AlphaId)).Id;

        AssertRedirectsTo(await owner.GetAsync("/platform-connections/create?platform=Yemeksepeti"), Page);
        AssertRedirectsTo(await owner.GetAsync($"/platform-connections/{id}/edit"), Page);

        var token = await owner.AntiforgeryTokenAsync(Page);
        var edit = await owner.PostFormAsync($"/platform-connections/{id}/edit", new Dictionary<string, string>
        {
            ["Platform"] = nameof(FoodPlatform.Yemeksepeti),
            ["StoreId"] = "wasla-other",
            ["ApiKey"] = "plugin-user",
            ["ApiSecret"] = "plugin-password",
            ["__RequestVerificationToken"] = token
        });

        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        var row = Assert.Single(Connections(_host.AlphaId));
        Assert.Equal((Assert.Single(Setups()).RemoteId, string.Empty, string.Empty), (row.StoreId, row.EncryptedApiKey, row.EncryptedApiSecret));
    }

    /// <summary>
    /// WAS-343: no restaurant-facing way to stop order intake remains. The page has no intake switch, only the row that
    /// says how to stop orders (with no Store status link: Wasla cannot close a Yemeksepeti store yet), and the switch's
    /// endpoints are gone, so the connection stays active.
    /// </summary>
    [Fact]
    public async Task ThereIsNoOrderIntakeSwitch_OnThePageOrBehindIt()
    {
        using var owner = await OwnerAsync("en-US");
        await PostAsync(owner, Link);
        var id = Assert.Single(Connections(_host.AlphaId)).Id;

        var html = await HtmlAsync(owner, Page);
        Assert.Contains(Encoded("en-US", "Settings.OrderIntake.Description"), html);
        Assert.DoesNotContain("role=\"switch\"", html);
        Assert.DoesNotContain("data-order-intake-store-status", html);

        var token = await owner.AntiforgeryTokenAsync(Page);
        foreach (var path in new[] { "deactivate", "activate", "toggle-active" })
        {
            var response = await owner.PostFormAsync($"/platform-connections/{id}/{path}", new Dictionary<string, string>
            {
                ["isActive"] = "false",
                ["__RequestVerificationToken"] = token
            });
            Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"{path}: HTTP {(int)response.StatusCode}");
        }
        Assert.True(Assert.Single(Connections(_host.AlphaId)).IsActive);
    }

    [Fact]
    public async Task RemoveWorksOnThePage_AndRemovalRetiresTheSetup()
    {
        using var owner = await OwnerAsync("en-US");
        await PostAsync(owner, Link);
        var id = Assert.Single(Connections(_host.AlphaId)).Id;

        var html = await HtmlAsync(owner, Page);
        var dialog = Between(html, $"id=\"pc-remove-{id}\"", "</form>");
        Assert.Contains(Link, dialog);
        Assert.DoesNotContain(Assert.Single(Setups()).RemoteId, dialog);

        var token = await owner.AntiforgeryTokenAsync(Page);
        AssertRedirectsTo(await owner.PostFormAsync($"/platform-connections/{id}/remove", new Dictionary<string, string> { ["__RequestVerificationToken"] = token }), "/platform-connections");

        Assert.Empty(Connections(_host.AlphaId));
        Assert.NotNull(Assert.Single(Setups()).RetiredAtUtc);
        // The page offers the form again.
        Assert.Contains($"action=\"{Page}\"", await HtmlAsync(owner, Page));
    }

    [Theory]
    [InlineData(UserRole.Manager)]
    [InlineData(UserRole.Kitchen)]
    [InlineData(UserRole.Cashier)]
    [InlineData(UserRole.Viewer)]
    public async Task OtherRoles_CannotOpenOrSubmitThePage(UserRole role)
    {
        _host.SeedUser(_host.AlphaId, "staff@alpha.test", role);
        using var staff = _host.Client(TenantSessionWebHost.AlphaHost);
        await staff.LoginAsync("staff@alpha.test");
        var token = await staff.AntiforgeryTokenAsync("/orders/live-display");

        AssertRedirectsTo(await staff.GetAsync(Page), "/auth/access-denied");
        AssertRedirectsTo(await staff.PostFormAsync(Page, new Dictionary<string, string>
        {
            ["RestaurantReference"] = Link,
            ["__RequestVerificationToken"] = token
        }), "/auth/access-denied");

        Assert.Empty(Setups());
        Assert.Empty(Connections(_host.AlphaId));
    }

    [Fact]
    public async Task WithoutAnAntiforgeryToken_NothingIsRequested()
    {
        using var owner = await OwnerAsync("tr-TR");

        var response = await owner.PostFormAsync(Page, new Dictionary<string, string> { ["RestaurantReference"] = Link });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(Setups());
    }

    [Fact]
    public async Task AnotherTenantsOwner_SeesOnlyTheirOwnPage()
    {
        using var alpha = await OwnerAsync("tr-TR");
        await PostAsync(alpha, Link);

        _host.SeedUser(_host.BetaId, "owner@beta.test", UserRole.Owner);
        using var beta = _host.Client(TenantSessionWebHost.BetaHost);
        await beta.LoginAsync("owner@beta.test");

        var html = await HtmlAsync(beta, Page);

        // Beta has no setup of its own: it is offered the form, and nothing of Alpha's.
        Assert.Contains($"action=\"{Page}\"", html);
        Assert.DoesNotContain(Link, html);
        Assert.DoesNotContain("data-ys-state", html);
        Assert.Empty(Connections(_host.BetaId));
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public async Task TheHelpTopic_DescribesTheLinkFlow_NotChainOrClientIds(string culture)
    {
        using var owner = await OwnerAsync(culture);

        var topic = Between(await HtmlAsync(owner, "/help"), "id=\"help-yemeksepeti\"", "</article>");

        Assert.Contains(Encoded(culture, "PlatformConnections.Yemeksepeti.Submit"), topic);
        Assert.Contains(Encoded(culture, "PlatformConnections.Status.Ready"), topic);
        foreach (var retired in new[] { "chain", "client id", "client secret", "client ID", "vendor id", "Store Id" })
            Assert.DoesNotContain(retired, topic, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex("\\{[0-9]\\}"), topic);
    }

    private async Task<TenantSessionClient> OwnerAsync(string culture)
    {
        _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        var client = _host.Client(TenantSessionWebHost.AlphaHost);
        client.Cookies[CookieRequestCultureProvider.DefaultCookieName] =
            Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)));
        await client.LoginAsync("owner@alpha.test");
        return client;
    }

    private static async Task<HttpResponseMessage> PostAsync(TenantSessionClient client, string reference, bool correction = false)
    {
        var token = await client.AntiforgeryTokenAsync(correction ? "/platform-connections" : Page);
        return await client.PostFormAsync(Page, new Dictionary<string, string>
        {
            ["RestaurantReference"] = reference,
            ["IsCorrection"] = correction ? "true" : "false",
            ["__RequestVerificationToken"] = token
        });
    }

    private void SetStatus(YemeksepetiLinkStatus status, YemeksepetiLinkProblem? problem)
    {
        using var central = _host.Central.CreateContext();
        central.YemeksepetiRestaurantLinks
            .Where(l => l.RetiredAtUtc == null)
            .ExecuteUpdate(s => s.SetProperty(l => l.Status, status).SetProperty(l => l.Problem, problem));
    }

    private void SeedOrder(string remoteId, DateTime receivedAt) =>
        _host.Tenants.Seed(_host.AlphaId, db => db.Orders.Add(new Order
        {
            Platform = FoodPlatform.Yemeksepeti,
            ExternalOrderId = "ys-synthetic-1",
            ExternalOrderCode = "ys-synthetic-1",
            IdempotencyKey = "Yemeksepeti:ys-synthetic-1",
            StoreId = remoteId,
            CustomerName = "Synthetic",
            RawPayloadJson = "{}",
            ReceivedAt = receivedAt
        }));

    private List<YemeksepetiRestaurantLink> Setups()
    {
        using var central = _host.Central.CreateContext();
        return central.YemeksepetiRestaurantLinks.AsNoTracking().ToList();
    }

    private List<PlatformConnection> Connections(Guid tenantId)
    {
        using var db = new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(_host.Tenants.ConnectionStringFor(tenantId)).Options);
        return db.PlatformConnections.AsNoTracking().ToList();
    }

    private static async Task<string> HtmlAsync(TenantSessionClient client, string path)
    {
        var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    private static void AssertRedirectsTo(HttpResponseMessage response, string path)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        var target = location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString.Split('?')[0];
        Assert.Equal(path, target);
    }

    private static void AssertNoRawKeys(string html) =>
        Assert.DoesNotMatch(new Regex(">[^<]*PlatformConnections\\.[A-Za-z.]+[^<]*<"), html);

    private static string Between(string html, string start, string end)
    {
        var from = html.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"{start} is not on the page.");
        var to = html.IndexOf(end, from, StringComparison.Ordinal);
        Assert.True(to > from, $"{end} does not follow {start}.");
        return html[from..to];
    }

    /// <summary>A resource value as Razor writes it into the page (HTML-encoded).</summary>
    private static string Encoded(string culture, string key) =>
        System.Text.Encodings.Web.HtmlEncoder.Default.Encode(
            XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
                .Root!
                .Elements("data")
                .Where(element => element.Attribute("name")?.Value == key)
                .Select(element => element.Element("value")?.Value)
                .SingleOrDefault() ?? $"[missing {key} in {culture}]");
}
