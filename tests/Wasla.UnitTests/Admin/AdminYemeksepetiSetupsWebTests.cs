using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;
using Wasla.Web.Areas.Admin.Models;

namespace Wasla.UnitTests.Admin;

/// <summary>
/// The Central Admin Yemeksepeti pages over real HTTP (WAS-328): the operator sees what to send to Yemeksepeti (the
/// restaurant, its code, the country, the Remote ID and the flow), records each step only from a state that allows it,
/// and sees the orders that arrived with an unknown Remote ID, identifiers only. Central Admins only, every step with the
/// antiforgery token. Synthetic values; SQLite does not prove SQL Server locking.
/// </summary>
public sealed class AdminYemeksepetiSetupsWebTests : IAsyncLifetime
{
    private readonly CentralTestDatabase _central = new();
    private readonly RecordingTenantDbFactory _tenants = new();
    private AdminWebHost _host = null!;
    private Guid _tenantId;

    public async ValueTask InitializeAsync()
    {
        _tenantId = _central.AddTenant("ornek-lokanta", name: "Örnek Lokanta").Id;
        _host = await AdminWebHost.StartAsync(_central, _tenants);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _tenants.Dispose();
        _central.Dispose();
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public async Task TheSetupPage_ShowsWhatToSendToYemeksepeti_InEveryCulture(string culture)
    {
        var id = AddSetup(YemeksepetiLinkStatus.SentToProvider);
        using var admin = await _host.SignedInAdminAsync(culture);

        var page = await admin.GetAsync($"/admin/yemeksepeti/{id}");

        Assert.Equal(HttpStatusCode.OK, page.Status);
        var send = Between(page.Body, "data-ys-send", "</dl>");
        Assert.Contains("Örnek Lokanta", WebUtility.HtmlDecode(send));
        Assert.Contains("wasla-ornek-lokanta", send);
        Assert.Contains(">ab12<", send);
        Assert.Contains(">TR<", send);
        Assert.Contains(">Direct<", send);
        Assert.Contains(Encoded(culture, "Admin.Yemeksepeti.Status.SentToProvider"), page.Body);
        Assert.Contains(Encoded(culture, "Admin.Yemeksepeti.Step.Mapped.Body.Open"), page.Body);
        Assert.Contains($"action=\"/admin/yemeksepeti/{id}/mapped\"", page.Body);
        Assert.Contains($"action=\"/admin/yemeksepeti/{id}/sent\"", page.Body);
        Assert.DoesNotMatch(new Regex(">[^<]*Admin\\.Yemeksepeti\\.[A-Za-z.]+[^<]*<"), page.Body);
        Assert.DoesNotMatch(new Regex("\\{[0-9]\\}"), page.Body);
        if (culture == "ar-SA")
            Assert.Contains("dir=\"rtl\"", page.Body);
    }

    [Fact]
    public async Task TheOperator_MovesASetupThroughItsSteps_AndAStaleStepIsRefused()
    {
        var id = AddSetup(YemeksepetiLinkStatus.Requested);
        using var admin = await _host.SignedInAdminAsync("en-US");

        await PostStepAsync(admin, id, "sent");
        Assert.Equal(YemeksepetiLinkStatus.SentToProvider, Setup(id).Status);

        await PostStepAsync(admin, id, "mapped");
        var mapped = Setup(id);
        Assert.Equal(YemeksepetiLinkStatus.AwaitingFirstOrder, mapped.Status);
        Assert.NotNull(mapped.MappedAtUtc);

        // A second operator's page still offers "mapped": the server refuses it and says the setup moved on.
        var stale = await PostStepAsync(admin, id, "mapped");
        Assert.Contains(Encoded("en-US", "Admin.Yemeksepeti.NotAllowed"), stale.Body);
        Assert.Equal(YemeksepetiLinkStatus.AwaitingFirstOrder, Setup(id).Status);

        await PostStepAsync(admin, id, "problem");
        var problem = Setup(id);
        Assert.Equal((YemeksepetiLinkStatus.Problem, YemeksepetiLinkProblem.FirstOrderNotRouted), (problem.Status, problem.Problem));
        var page = (await admin.GetAsync($"/admin/yemeksepeti/{id}")).Body;
        Assert.Contains(Encoded("en-US", "Admin.Yemeksepeti.Problem.FirstOrderNotRouted"), page);
        Assert.Contains(Encoded("en-US", "Admin.Yemeksepeti.Resend"), page);
        Assert.DoesNotContain($"/admin/yemeksepeti/{id}/mapped", page);
    }

    [Fact]
    public async Task AConnectedSetup_OffersNoStep()
    {
        var id = AddSetup(YemeksepetiLinkStatus.Connected);
        using var admin = await _host.SignedInAdminAsync("en-US");

        var page = (await admin.GetAsync($"/admin/yemeksepeti/{id}")).Body;

        Assert.DoesNotContain("data-ys-actions", page);
        Assert.Contains(Encoded("en-US", "Admin.Yemeksepeti.Step.FirstOrder.Title.Done"), page);
        var token = AdminBrowser.AntiforgeryTokenIn((await admin.GetAsync("/admin/yemeksepeti")).Body);
        var forced = await admin.PostAsync($"/admin/yemeksepeti/{id}/sent", token);
        Assert.Equal(HttpStatusCode.Redirect, forced.Status);
        Assert.Equal(YemeksepetiLinkStatus.Connected, Setup(id).Status);
    }

    [Fact]
    public async Task TheList_ShowsSetupsAndUnknownRemoteIdOrders_WithIdentifiersOnly()
    {
        AddSetup(YemeksepetiLinkStatus.Requested);
        using (var db = _central.CreateContext())
        {
            db.YemeksepetiUnroutedOrders.Add(new YemeksepetiUnroutedOrder
            {
                Id = Guid.NewGuid(),
                RemoteId = "wasla-typo",
                ExternalOrderId = "tok-lost",
                OrderCode = "c-1001",
                VendorCode = "ab12",
                IsTest = true,
                FirstReceivedAtUtc = DateTime.UtcNow.AddMinutes(-5),
                LastReceivedAtUtc = DateTime.UtcNow,
                Attempts = 3
            });
            db.SaveChanges();
        }

        using var admin = await _host.SignedInAdminAsync("tr-TR");
        var page = await admin.GetAsync("/admin/yemeksepeti");

        Assert.Equal(HttpStatusCode.OK, page.Status);
        var setups = Between(page.Body, "data-ys-setups", "</table>");
        Assert.Contains("wasla-ornek-lokanta", setups);
        Assert.Contains(Encoded("tr-TR", "Admin.Yemeksepeti.Status.Requested"), setups);
        var unrouted = WebUtility.HtmlDecode(Between(page.Body, "data-ys-unrouted", "</table>"));
        Assert.Contains("wasla-typo", unrouted);
        Assert.Contains("c-1001", unrouted);
        // The restaurant whose setup has the same Yemeksepeti code, as a hint.
        Assert.Contains("Örnek Lokanta", unrouted);
        Assert.Contains(">3<", unrouted);
        // The admin menu leads here.
        Assert.Contains("href=\"/admin/yemeksepeti\"", page.Body);
    }

    [Fact]
    public async Task WithoutSigningIn_OrWithoutAToken_NothingIsShownOrChanged()
    {
        var id = AddSetup(YemeksepetiLinkStatus.SentToProvider);
        using var anonymous = _host.NewBrowser();

        var list = await anonymous.GetAsync("/admin/yemeksepeti");
        var step = await anonymous.PostAsync($"/admin/yemeksepeti/{id}/mapped", null);

        Assert.Equal(HttpStatusCode.Redirect, list.Status);
        Assert.Contains("/admin/auth/login", list.Location!.OriginalString, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(HttpStatusCode.OK, step.Status);
        using var admin = await _host.SignedInAdminAsync("en-US");
        var noToken = await admin.PostAsync($"/admin/yemeksepeti/{id}/mapped", null);
        Assert.Equal(HttpStatusCode.BadRequest, noToken.Status);
        Assert.Equal(YemeksepetiLinkStatus.SentToProvider, Setup(id).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/admin/yemeksepeti/{Guid.NewGuid()}")).Status);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public void EveryTextTheOperatorPagesCanShow_ExistsInEveryCulture(string culture)
    {
        var values = XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!.Elements("data")
            .ToDictionary(e => e.Attribute("name")!.Value, e => e.Element("value")?.Value ?? string.Empty);

        Assert.All(AdminYemeksepetiPresentation.ResourceKeys(), key =>
            Assert.True(values.TryGetValue(key, out var value) && value.Length > 0, $"{culture} has no {key}."));
    }

    private async Task<AdminResponse> PostStepAsync(AdminBrowser admin, Guid id, string step)
    {
        var token = AdminBrowser.AntiforgeryTokenIn((await admin.GetAsync($"/admin/yemeksepeti/{id}")).Body);
        var response = await admin.PostAsync($"/admin/yemeksepeti/{id}/{step}", token);
        Assert.Equal(HttpStatusCode.Redirect, response.Status);
        return await admin.GetAsync($"/admin/yemeksepeti/{id}");
    }

    private Guid AddSetup(YemeksepetiLinkStatus status)
    {
        using var db = _central.CreateContext();
        var now = DateTime.UtcNow;
        var setup = new YemeksepetiRestaurantLink
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            RemoteId = "wasla-ornek-lokanta",
            RestaurantReference = "https://www.yemeksepeti.com/restaurant/ab12/ornek-lokanta",
            VendorCode = "ab12",
            Status = status,
            RequestedAtUtc = now.AddHours(-2),
            SentAtUtc = status == YemeksepetiLinkStatus.Requested ? null : now.AddHours(-1),
            MappedAtUtc = status is YemeksepetiLinkStatus.AwaitingFirstOrder or YemeksepetiLinkStatus.Connected ? now.AddMinutes(-30) : null,
            FirstOrderAtUtc = status == YemeksepetiLinkStatus.Connected ? now.AddMinutes(-5) : null,
            UpdatedAtUtc = now
        };
        db.YemeksepetiRestaurantLinks.Add(setup);
        db.SaveChanges();
        return setup.Id;
    }

    private YemeksepetiRestaurantLink Setup(Guid id)
    {
        using var db = _central.CreateContext();
        return db.YemeksepetiRestaurantLinks.AsNoTracking().Single(l => l.Id == id);
    }

    private static string Between(string html, string start, string end)
    {
        var from = html.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"{start} is not on the page.");
        var to = html.IndexOf(end, from, StringComparison.Ordinal);
        Assert.True(to > from, $"{end} does not follow {start}.");
        return html[from..to];
    }

    private static string Encoded(string culture, string key) =>
        System.Text.Encodings.Web.HtmlEncoder.Default.Encode(
            XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
                .Root!
                .Elements("data")
                .Where(element => element.Attribute("name")?.Value == key)
                .Select(element => element.Element("value")?.Value)
                .SingleOrDefault() ?? $"[missing {key} in {culture}]");
}
