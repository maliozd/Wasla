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
/// The store lock and the store change request of WAS-347 through the real tenant application
/// (<see cref="TenantSessionWebHost"/>: tenant resolution, cookie scheme, role policies, antiforgery, controllers, Razor
/// views and services over SQLite): after the first connection the store fields are read-only and the server refuses
/// another store; the Owner sends a request, sees its status and withdraws it; other roles and other tenants reach
/// nothing; every text exists in every culture. Synthetic values only.
/// </summary>
public sealed class StoreChangeRequestWebTests : IAsyncLifetime
{
    private const string Link = "https://www.yemeksepeti.com/restaurant/ab12/ornek-lokanta";
    private const string NewLink = "https://www.yemeksepeti.com/restaurant/cd34/ornek-lokanta-kadikoy";

    private TenantSessionWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantSessionWebHost.StartAsync();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("tr-TR", "ltr")]
    [InlineData("en-US", "ltr")]
    [InlineData("ar-SA", "rtl")]
    [InlineData("ru-RU", "ltr")]
    public async Task ALockedConnection_ShowsItsStoreReadOnly_AndTheRequestCard_InEveryCulture(string culture, string direction)
    {
        var id = SeedTrendyol(_host.AlphaId, synced: true);
        using var owner = await OwnerAsync(culture);

        var html = await HtmlAsync(owner, Edit(id));

        Assert.Contains($"dir=\"{direction}\"", html);
        Assert.Matches(ReadOnlyInput("StoreId"), html);
        Assert.Matches(ReadOnlyInput("SupplierId"), html);
        var card = Between(html, "data-store-change-card", "</section>");
        Assert.Contains($"href=\"/platform-connections/{id}/store-change\"", card);
        foreach (var key in new[]
                 {
                     "PlatformConnections.StoreLockedHelp", "PlatformConnections.StoreChange.Group",
                     "PlatformConnections.StoreChange.Description", "PlatformConnections.StoreChange.RequestTitle",
                     "PlatformConnections.StoreChange.RequestAction"
                 })
            Assert.Contains(Encoded(culture, key), html);
        AssertNoRawKeys(html);

        // The request form in the same culture: the new store, the supplier and a reason, nothing else.
        var form = await HtmlAsync(owner, $"/platform-connections/{id}/store-change");
        Assert.Contains($"dir=\"{direction}\"", form);
        var fields = Regex.Matches(Between(form, "data-store-change-form", "</form>"), "name=\"([^\"]+)\"")
            .Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "Reason", "StoreId", "SupplierId", "__RequestVerificationToken" }, fields);
        Assert.Contains(Encoded(culture, "PlatformConnections.StoreChange.FormTitle"), form);
        Assert.Contains(Encoded(culture, "PlatformConnections.StoreChange.NewStoreId"), form);
        Assert.Contains("TY-STORE-1", Between(form, "data-store-change-current", "</dl>"));
        AssertNoRawKeys(form);
    }

    [Fact]
    public async Task AnEditThatChangesALockedStore_IsRefused_AndNothingIsWritten()
    {
        var id = SeedTrendyol(_host.AlphaId, synced: true);
        using var owner = await OwnerAsync("en-US");
        var token = await owner.AntiforgeryTokenAsync(Edit(id));

        var response = await owner.PostFormAsync(Edit(id), new Dictionary<string, string>
        {
            ["Platform"] = nameof(FoodPlatform.TrendyolYemek),
            ["StoreId"] = "TY-STORE-9",
            ["SupplierId"] = "SUP-1",
            ["ApiKey"] = "typed-new-key",
            ["__RequestVerificationToken"] = token
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains(Encoded("en-US", "PlatformConnections.StoreLocked"), html);
        // The page shows the stored store again, never the refused one.
        Assert.DoesNotContain("TY-STORE-9", html);
        var stored = Read(_host.AlphaId, id);
        Assert.Equal(("TY-STORE-1", "SUP-1", "old-key"), (stored.StoreId, stored.SupplierId, stored.EncryptedApiKey));
    }

    [Fact]
    public async Task TheOwner_SendsARequest_SeesItsStatus_AndWithdrawsIt()
    {
        var id = SeedTrendyol(_host.AlphaId, synced: true);
        using var owner = await OwnerAsync("tr-TR");

        var sent = await PostRequestAsync(owner, id, new() { ["StoreId"] = "TY-STORE-2", ["SupplierId"] = "", ["Reason"] = "Şubemiz taşındı" });

        AssertRedirectsTo(sent, Edit(id));
        var stored = Assert.Single(Requests());
        Assert.Equal((_host.AlphaId, id, StoreChangeRequestStatus.Open, "TY-STORE-2"), (stored.TenantId, stored.ConnectionId, stored.Status, stored.RequestedStoreId));
        Assert.Null(stored.RequestedSupplierId);
        Assert.NotNull(stored.RequestedByUserId);

        var page = await HtmlAsync(owner, Edit(id));
        var card = Between(page, "data-store-change-card", "</section>");
        Assert.Contains(Encoded("tr-TR", "PlatformConnections.StoreChange.OpenTitle"), card);
        Assert.Contains(">TY-STORE-2<", card);
        Assert.Contains($"action=\"/platform-connections/{id}/store-change/withdraw\"", card);
        Assert.DoesNotContain("data-store-change-request>", card);
        // While it is open the form is not offered again.
        AssertRedirectsTo(await owner.GetAsync($"/platform-connections/{id}/store-change"), Edit(id));

        var token = await owner.AntiforgeryTokenAsync(Edit(id));
        AssertRedirectsTo(await owner.PostFormAsync($"/platform-connections/{id}/store-change/withdraw",
            new Dictionary<string, string> { ["__RequestVerificationToken"] = token }), Edit(id));

        Assert.Equal(StoreChangeRequestStatus.Withdrawn, Assert.Single(Requests()).Status);
        var after = Between(await HtmlAsync(owner, Edit(id)), "data-store-change-card", "</section>");
        Assert.Contains("data-store-change-status=\"Withdrawn\"", after);
        Assert.Contains(Encoded("tr-TR", "PlatformConnections.StoreChange.Last.Withdrawn"), after);
        Assert.Contains($"href=\"/platform-connections/{id}/store-change\"", after);
        Assert.Equal("TY-STORE-1", Read(_host.AlphaId, id).StoreId);
    }

    [Fact]
    public async Task ATurnedDownRequest_ShowsTheTeamsNote_OnTheConnectionPage()
    {
        var id = SeedTrendyol(_host.AlphaId, synced: true);
        using var owner = await OwnerAsync("en-US");
        await PostRequestAsync(owner, id, new() { ["StoreId"] = "TY-STORE-2", ["Reason"] = "moved" });
        using (var central = _host.Central.CreateContext())
            central.StoreChangeRequests.ExecuteUpdate(s => s
                .SetProperty(r => r.Status, StoreChangeRequestStatus.Declined)
                .SetProperty(r => r.DecisionNote, "That store belongs to another business <b>."));

        var card = Between(await HtmlAsync(owner, Edit(id)), "data-store-change-card", "</section>");

        Assert.Contains("data-store-change-status=\"Declined\"", card);
        Assert.Contains("That store belongs to another business &lt;b&gt;.", card);
    }

    [Fact]
    public async Task AFieldProblem_IsExplainedOnTheForm_AndNothingIsSent()
    {
        var id = SeedTrendyol(_host.AlphaId, synced: true);
        using var owner = await OwnerAsync("en-US");

        var missingReason = await PostRequestAsync(owner, id, new() { ["StoreId"] = "TY-STORE-2", ["Reason"] = "" });
        var sameStore = await PostRequestAsync(owner, id, new() { ["StoreId"] = "TY-STORE-1", ["Reason"] = "x" });

        Assert.Equal(HttpStatusCode.OK, missingReason.StatusCode);
        Assert.Contains(Encoded("en-US", "PlatformConnections.StoreChange.Error.ReasonRequired"), await missingReason.Content.ReadAsStringAsync(Ct));
        Assert.Contains(Encoded("en-US", "PlatformConnections.StoreChange.Error.SameStore"), await sameStore.Content.ReadAsStringAsync(Ct));
        Assert.Empty(Requests());
    }

    [Fact]
    public async Task AConnectionNotLockedYet_OffersNoRequest_AndRefusesOne()
    {
        var id = SeedTrendyol(_host.AlphaId, synced: false);
        using var owner = await OwnerAsync("en-US");

        var html = await HtmlAsync(owner, Edit(id));
        Assert.DoesNotContain("data-store-change-card", html);
        Assert.DoesNotMatch(ReadOnlyInput("StoreId"), html);
        AssertRedirectsTo(await owner.GetAsync($"/platform-connections/{id}/store-change"), Edit(id));

        var refused = await PostRequestAsync(owner, id, new() { ["StoreId"] = "TY-STORE-2", ["Reason"] = "x" });
        AssertRedirectsTo(refused, Edit(id));
        Assert.Empty(Requests());
    }

    [Theory]
    [InlineData(UserRole.Manager)]
    [InlineData(UserRole.Kitchen)]
    [InlineData(UserRole.Cashier)]
    [InlineData(UserRole.Viewer)]
    public async Task OtherRoles_CannotOpenSendOrWithdrawARequest(UserRole role)
    {
        var id = SeedTrendyol(_host.AlphaId, synced: true);
        _host.SeedUser(_host.AlphaId, "staff@alpha.test", role);
        using var staff = _host.Client(TenantSessionWebHost.AlphaHost);
        await staff.LoginAsync("staff@alpha.test");
        var token = await staff.AntiforgeryTokenAsync("/orders/live-display");

        AssertRedirectsTo(await staff.GetAsync($"/platform-connections/{id}/store-change"), "/auth/access-denied");
        AssertRedirectsTo(await staff.PostFormAsync($"/platform-connections/{id}/store-change", new Dictionary<string, string>
        {
            ["StoreId"] = "TY-STORE-2",
            ["Reason"] = "x",
            ["__RequestVerificationToken"] = token
        }), "/auth/access-denied");
        AssertRedirectsTo(await staff.PostFormAsync($"/platform-connections/{id}/store-change/withdraw",
            new Dictionary<string, string> { ["__RequestVerificationToken"] = token }), "/auth/access-denied");

        Assert.Empty(Requests());
    }

    [Fact]
    public async Task AnotherTenantsOwner_GetsNotFound_ForThisConnection_AndNothingIsSent()
    {
        var alphaConnection = SeedTrendyol(_host.AlphaId, synced: true);
        _host.SeedUser(_host.BetaId, "owner@beta.test", UserRole.Owner);
        using var beta = _host.Client(TenantSessionWebHost.BetaHost);
        await beta.LoginAsync("owner@beta.test");
        var token = await beta.AntiforgeryTokenAsync("/platform-connections");

        Assert.Equal(HttpStatusCode.NotFound, (await beta.GetAsync($"/platform-connections/{alphaConnection}/store-change")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await beta.PostFormAsync($"/platform-connections/{alphaConnection}/store-change", new Dictionary<string, string>
        {
            ["StoreId"] = "TY-STORE-2",
            ["Reason"] = "x",
            ["__RequestVerificationToken"] = token
        })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await beta.PostFormAsync($"/platform-connections/{alphaConnection}/store-change/withdraw",
            new Dictionary<string, string> { ["__RequestVerificationToken"] = token })).StatusCode);

        Assert.Empty(Requests());
    }

    [Fact]
    public async Task WithoutAnAntiforgeryToken_NothingIsSent()
    {
        var id = SeedTrendyol(_host.AlphaId, synced: true);
        using var owner = await OwnerAsync("en-US");

        var response = await owner.PostFormAsync($"/platform-connections/{id}/store-change",
            new Dictionary<string, string> { ["StoreId"] = "TY-STORE-2", ["Reason"] = "x" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(Requests());
    }

    [Theory]
    [InlineData("tr-TR", "ltr")]
    [InlineData("ar-SA", "rtl")]
    public async Task AMappedYemeksepetiSetup_OffersTheRequest_WithTheLinkOnly_AndNeverShowsTheRemoteId(string culture, string direction)
    {
        using var owner = await OwnerAsync(culture);
        var token = await owner.AntiforgeryTokenAsync("/platform-connections/yemeksepeti");
        await owner.PostFormAsync("/platform-connections/yemeksepeti", new Dictionary<string, string>
        {
            ["RestaurantReference"] = Link,
            ["IsCorrection"] = "false",
            ["__RequestVerificationToken"] = token
        });
        var connectionId = Read(_host.AlphaId, FoodPlatform.Yemeksepeti).Id;
        var remoteId = Read(_host.AlphaId, FoodPlatform.Yemeksepeti).StoreId;

        // Before mapping: the restaurant corrects its link itself, no request is offered.
        Assert.DoesNotContain("data-store-change-card", await HtmlAsync(owner, "/platform-connections/yemeksepeti"));

        using (var central = _host.Central.CreateContext())
            central.YemeksepetiRestaurantLinks.ExecuteUpdate(s => s.SetProperty(l => l.Status, YemeksepetiLinkStatus.AwaitingFirstOrder));

        var page = await HtmlAsync(owner, "/platform-connections/yemeksepeti");
        Assert.Contains($"href=\"/platform-connections/{connectionId}/store-change\"", Between(page, "data-store-change-card", "</section>"));

        var form = await HtmlAsync(owner, $"/platform-connections/{connectionId}/store-change");
        Assert.Contains($"dir=\"{direction}\"", form);
        var fields = Regex.Matches(Between(form, "data-store-change-form", "</form>"), "name=\"([^\"]+)\"")
            .Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "Reason", "RestaurantReference", "__RequestVerificationToken" }, fields);
        Assert.Contains(Link, form);
        Assert.DoesNotContain(remoteId, form);

        var sent = await PostRequestAsync(owner, connectionId, new() { ["RestaurantReference"] = NewLink, ["Reason"] = "Şube değişti" });
        AssertRedirectsTo(sent, "/platform-connections/yemeksepeti");
        var stored = Assert.Single(Requests());
        Assert.Equal((FoodPlatform.Yemeksepeti, "cd34", NewLink), (stored.Platform, stored.RequestedStoreId, stored.RequestedReference));

        var after = await HtmlAsync(owner, "/platform-connections/yemeksepeti");
        Assert.Contains(NewLink, Between(after, "data-store-change-card", "</section>"));
        Assert.DoesNotContain(remoteId, after);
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

    private static async Task<HttpResponseMessage> PostRequestAsync(TenantSessionClient client, Guid connectionId, Dictionary<string, string> fields)
    {
        fields["__RequestVerificationToken"] = await client.AntiforgeryTokenAsync("/platform-connections");
        return await client.PostFormAsync($"/platform-connections/{connectionId}/store-change", fields);
    }

    private static string Edit(Guid id) => $"/platform-connections/{id}/edit";

    /// <summary>An input with this name that carries the readonly attribute, in any attribute order.</summary>
    private static Regex ReadOnlyInput(string name) => new($"<input(?=[^>]*\\sname=\"{name}\")(?=[^>]*\\sreadonly[\\s=/>])[^>]*>");

    private Guid SeedTrendyol(Guid tenantId, bool synced)
    {
        var connection = new PlatformConnection
        {
            Platform = FoodPlatform.TrendyolYemek,
            StoreId = "TY-STORE-1",
            SupplierId = "SUP-1",
            EncryptedApiKey = "old-key",
            EncryptedApiSecret = "old-secret",
            EncryptionKeyVersion = 1,
            IsActive = true,
            LastSyncAttempt = synced ? DateTime.UtcNow.AddMinutes(-1) : null,
            LastSuccessfulSync = synced ? DateTime.UtcNow.AddMinutes(-1) : null,
            CreatedAt = DateTime.UtcNow.AddDays(-3),
            UpdatedAt = DateTime.UtcNow.AddDays(-3)
        };
        _host.Tenants.Seed(tenantId, db => db.PlatformConnections.Add(connection));
        return connection.Id;
    }

    private List<StoreChangeRequest> Requests()
    {
        using var central = _host.Central.CreateContext();
        return central.StoreChangeRequests.AsNoTracking().ToList();
    }

    private PlatformConnection Read(Guid tenantId, Guid id)
    {
        using var db = TenantDb(tenantId);
        return db.PlatformConnections.AsNoTracking().Single(c => c.Id == id);
    }

    private PlatformConnection Read(Guid tenantId, FoodPlatform platform)
    {
        using var db = TenantDb(tenantId);
        return db.PlatformConnections.AsNoTracking().Single(c => c.Platform == platform);
    }

    private TenantDbContext TenantDb(Guid tenantId) =>
        new(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(_host.Tenants.ConnectionStringFor(tenantId)).Options);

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

    private static void AssertNoRawKeys(string html)
    {
        Assert.DoesNotMatch(new Regex(">[^<]*PlatformConnections\\.[A-Za-z.]+[^<]*<"), html);
        Assert.DoesNotMatch(new Regex("\\{[0-9]\\}"), html);
    }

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
