using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Web.Ui;

namespace Wasla.UnitTests.Admin;

/// <summary>
/// The Central Admin store change pages over real HTTP (WAS-347): the Wasla team sees every restaurant's requests, applies
/// one (the connection's store changes) or turns it down with a note, only while it is open. Central Admins only, every
/// decision with the antiforgery token. Synthetic values; SQLite does not prove SQL Server locking.
/// </summary>
public sealed class AdminStoreChangesWebTests : IAsyncLifetime
{
    private readonly CentralTestDatabase _central = new();
    private readonly RecordingTenantDbFactory _tenants = new();
    private AdminWebHost _host = null!;
    private Guid _tenantId;
    private Guid _connectionId;

    public async ValueTask InitializeAsync()
    {
        _tenantId = _central.AddTenant("ornek-lokanta", name: "Örnek Lokanta").Id;
        _tenants.CreateTenantDatabase(_tenantId);
        var connection = new PlatformConnection
        {
            Platform = FoodPlatform.TrendyolYemek,
            StoreId = "TY-STORE-1",
            SupplierId = "SUP-1",
            EncryptedApiKey = "old-key",
            EncryptedApiSecret = "old-secret",
            IsActive = true,
            LastSuccessfulSync = DateTime.UtcNow.AddHours(-1),
            CreatedAt = DateTime.UtcNow.AddDays(-2),
            UpdatedAt = DateTime.UtcNow.AddDays(-2)
        };
        _tenants.Seed(_tenantId, db => db.PlatformConnections.Add(connection));
        _connectionId = connection.Id;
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
    public async Task TheListAndTheRequestPage_ShowTheRequest_InEveryCulture(string culture)
    {
        var id = AddRequest();
        using var admin = await _host.SignedInAdminAsync(culture);

        var list = await admin.GetAsync("/admin/store-change-requests");
        var page = await admin.GetAsync($"/admin/store-change-requests/{id}");

        Assert.Equal(HttpStatusCode.OK, list.Status);
        var rows = WebUtility.HtmlDecode(Between(list.Body, "data-store-change-requests", "</table>"));
        Assert.Contains("Örnek Lokanta", rows);
        Assert.Contains("TY-STORE-2", rows);
        Assert.Contains($"href=\"/admin/store-change-requests/{id}\"", list.Body);
        Assert.Contains("href=\"/admin/store-change-requests\"", list.Body);
        Assert.Contains(Encoded(culture, "Admin.StoreChanges.Status.Open"), list.Body);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        var detail = WebUtility.HtmlDecode(Between(page.Body, "data-store-change-detail", "</dl>"));
        Assert.Contains("TY-STORE-1", detail);
        Assert.Contains("TY-STORE-2", detail);
        Assert.Contains("Şubemiz taşındı", detail);
        Assert.Contains($"action=\"/admin/store-change-requests/{id}/apply\"", page.Body);
        Assert.Contains($"action=\"/admin/store-change-requests/{id}/decline\"", page.Body);
        Assert.Contains(Encoded(culture, "Admin.StoreChanges.ApplyBody"), page.Body);
        Assert.DoesNotMatch(new Regex(">[^<]*Admin\\.StoreChanges\\.[A-Za-z.]+[^<]*<"), page.Body);
        Assert.DoesNotMatch(new Regex("\\{[0-9]\\}"), page.Body);
        Assert.DoesNotContain("old-key", page.Body);
        if (culture == "ar-SA")
            Assert.Contains("dir=\"rtl\"", page.Body);
    }

    [Fact]
    public async Task Applying_ChangesTheConnectionsStore_AndTheRequestCannotBeDecidedAgain()
    {
        var id = AddRequest();
        using var admin = await _host.SignedInAdminAsync("en-US");

        var applied = await PostAsync(admin, id, "apply");

        Assert.Equal(HttpStatusCode.Redirect, applied.Status);
        var page = (await admin.GetAsync($"/admin/store-change-requests/{id}")).Body;
        Assert.Contains(Encoded("en-US", "Admin.StoreChanges.Done.Applied"), page);
        Assert.DoesNotContain("data-store-change-apply", page);
        var connection = Connection();
        Assert.Equal((_connectionId, "TY-STORE-2", "SUP-1", "old-key"), (connection.Id, connection.StoreId, connection.SupplierId, connection.EncryptedApiKey));
        var request = Request(id);
        Assert.Equal(StoreChangeRequestStatus.Applied, request.Status);
        Assert.NotNull(request.DecidedByAdminUserId);

        // A second operator's page still offers both actions: the server refuses them.
        var again = await PostAsync(admin, id, "decline", new Dictionary<string, string> { ["note"] = "late" });
        Assert.Equal(HttpStatusCode.Redirect, again.Status);
        Assert.Contains(Encoded("en-US", "Admin.StoreChanges.Error.NotOpen"), (await admin.GetAsync($"/admin/store-change-requests/{id}")).Body);
        Assert.Equal(StoreChangeRequestStatus.Applied, Request(id).Status);
    }

    [Fact]
    public async Task TurningDown_NeedsANote_AndKeepsTheConnectionAsItIs()
    {
        var id = AddRequest();
        using var admin = await _host.SignedInAdminAsync("en-US");

        var withoutNote = await PostAsync(admin, id, "decline", new Dictionary<string, string> { ["note"] = " " });
        Assert.Equal(HttpStatusCode.OK, withoutNote.Status);
        Assert.Contains(Encoded("en-US", "Admin.StoreChanges.Error.NoteRequired"), withoutNote.Body);
        Assert.Equal(StoreChangeRequestStatus.Open, Request(id).Status);

        var declined = await PostAsync(admin, id, "decline", new Dictionary<string, string> { ["note"] = "That store is not yours." });
        Assert.Equal(HttpStatusCode.Redirect, declined.Status);
        var request = Request(id);
        Assert.Equal((StoreChangeRequestStatus.Declined, "That store is not yours."), (request.Status, request.DecisionNote));
        Assert.Equal("TY-STORE-1", Connection().StoreId);
    }

    [Fact]
    public async Task WithoutSigningIn_OrWithoutAToken_NothingIsShownOrChanged()
    {
        var id = AddRequest();
        using var anonymous = _host.NewBrowser();

        var list = await anonymous.GetAsync("/admin/store-change-requests");
        var apply = await anonymous.PostAsync($"/admin/store-change-requests/{id}/apply", null);

        Assert.Equal(HttpStatusCode.Redirect, list.Status);
        Assert.Contains("/admin/login", list.Location!.OriginalString, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(HttpStatusCode.OK, apply.Status);
        using var admin = await _host.SignedInAdminAsync("en-US");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync($"/admin/store-change-requests/{id}/apply", null)).Status);
        Assert.Equal(StoreChangeRequestStatus.Open, Request(id).Status);
        Assert.Equal("TY-STORE-1", Connection().StoreId);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/admin/store-change-requests/{Guid.NewGuid()}")).Status);
    }

    [Fact]
    public async Task ATenantSessionWithAForgedAdminRole_ReachesNothing()
    {
        var id = AddRequest();
        using var browser = _host.NewBrowser();
        await browser.SignInTenantUserAsync(_tenantId);

        var list = await browser.GetAsync("/admin/store-change-requests");

        Assert.NotEqual(HttpStatusCode.OK, list.Status);
        Assert.Equal(StoreChangeRequestStatus.Open, Request(id).Status);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public void EveryTextTheStoreChangePagesCanShow_ExistsInEveryCulture(string culture)
    {
        var values = XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!.Elements("data")
            .ToDictionary(e => e.Attribute("name")!.Value, e => e.Element("value")?.Value ?? string.Empty);

        Assert.All(StoreChangePresentation.ResourceKeys(), key =>
            Assert.True(values.TryGetValue(key, out var value) && value.Length > 0, $"{culture} has no {key}."));
    }

    private async Task<AdminResponse> PostAsync(AdminBrowser admin, Guid id, string action, IReadOnlyDictionary<string, string>? fields = null)
    {
        var token = AdminBrowser.AntiforgeryTokenIn((await admin.GetAsync($"/admin/store-change-requests/{id}")).Body);
        return fields is null
            ? await admin.PostAsync($"/admin/store-change-requests/{id}/{action}", token)
            : await admin.PostFormAsync($"/admin/store-change-requests/{id}/{action}", fields, token);
    }

    private Guid AddRequest()
    {
        using var db = _central.CreateContext();
        var now = DateTime.UtcNow;
        var request = new StoreChangeRequest
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            Platform = FoodPlatform.TrendyolYemek,
            ConnectionId = _connectionId,
            CurrentStoreId = "TY-STORE-1",
            CurrentSupplierId = "SUP-1",
            RequestedStoreId = "TY-STORE-2",
            Reason = "Şubemiz taşındı",
            Status = StoreChangeRequestStatus.Open,
            RequestedAtUtc = now.AddMinutes(-10),
            UpdatedAtUtc = now.AddMinutes(-10)
        };
        db.StoreChangeRequests.Add(request);
        db.SaveChanges();
        return request.Id;
    }

    private StoreChangeRequest Request(Guid id)
    {
        using var db = _central.CreateContext();
        return db.StoreChangeRequests.AsNoTracking().Single(r => r.Id == id);
    }

    private PlatformConnection Connection()
    {
        using var db = new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(_tenants.ConnectionStringFor(_tenantId)).Options);
        return db.PlatformConnections.AsNoTracking().Single(c => c.Id == _connectionId);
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
