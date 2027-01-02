using System.Net;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>WAS-412: a business's right to the own order channel on its Central Admin page, and who may change it.</summary>
public sealed class OwnChannelRightAdminWebTests : IAsyncLifetime
{
    private readonly CentralTestDatabase _central = new();
    private readonly RecordingTenantDbFactory _tenants = new();
    private AdminWebHost _host = null!;
    private Guid _tenant;

    public async ValueTask InitializeAsync()
    {
        _tenant = _central.AddTenant("bravo-pide", name: "Bravo & Pide").Id;
        _tenants.CreateTenantDatabase(_tenant);
        _host = await AdminWebHost.StartAsync(_central, _tenants);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _tenants.Dispose();
        _central.Dispose();
    }

    [Fact]
    public async Task OnlyACentralAdmin_WithTheToken_GivesAndEndsTheRight_AndEachChangeIsRecorded()
    {
        using var anonymous = _host.NewBrowser();
        Assert.Equal(HttpStatusCode.Redirect, (await anonymous.PostFormAsync(Address(_tenant), Form("true"), null)).Status);

        using var admin = await _host.SignedInAdminAsync("en-US");
        var page = await DetailsAsync(admin);
        Assert.Contains("data-own-channel=\"none\"", page, StringComparison.Ordinal);
        Assert.Contains($"An add-on of {OwnChannelTestKit.Price} a month, VAT included.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("endOwnChannelModal", page, StringComparison.Ordinal);

        var token = AdminBrowser.AntiforgeryTokenIn(page);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostFormAsync(Address(_tenant), Form("true"), null)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync(Address(_tenant), token)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostFormAsync(Address(Guid.NewGuid()), Form("true"), token)).Status);
        Assert.Empty(Changes());

        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostFormAsync(Address(_tenant), Form("true"), token)).Status);
        page = await DetailsAsync(admin);
        Assert.Contains("Web orders are open.", page, StringComparison.Ordinal);
        Assert.Contains("data-own-channel=\"granted\"", page, StringComparison.Ordinal);
        // Ending it asks first: the page's button opens the question, whose own form sends it.
        Assert.Contains("data-bs-target=\"#endOwnChannelModal\"", page, StringComparison.Ordinal);
        Assert.Contains("Close web orders for Bravo &amp; Pide?", page, StringComparison.Ordinal);

        // Given twice is one change.
        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostFormAsync(Address(_tenant), Form("true"), token)).Status);
        Assert.Equal([true], Changes());

        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostFormAsync(Address(_tenant), Form("false"), token)).Status);
        page = await DetailsAsync(admin);
        Assert.Contains("data-own-channel=\"none\"", page, StringComparison.Ordinal);
        Assert.Contains("data-own-channel-by=\"Team\"", page, StringComparison.Ordinal);
        Assert.Equal([true, false], Changes());

        using var db = _central.CreateContext();
        var adminId = db.CentralAdminUsers.Single(a => a.Email == AdminWebHost.AdminEmail).Id;
        Assert.All(db.OwnChannelRightChanges, c => Assert.Equal((_tenant, adminId), (c.TenantId, c.AdminUserId)));
    }

    /// <summary>A business that Wasla Orders does not serve is offered nothing to open, and a right it still has can be ended.</summary>
    [Fact]
    public async Task ABusinessThatIsNotOnOrders_GetsNoRight_AndCanStillLoseOne()
    {
        SetProduct(TenantProduct.Pos, hasRight: false);
        using var admin = await _host.SignedInAdminAsync("en-US");
        var page = await DetailsAsync(admin);
        Assert.DoesNotContain(Address(_tenant), page, StringComparison.Ordinal);
        Assert.Contains("Web orders can only be opened for a business that uses Wasla Orders.", page, StringComparison.Ordinal);

        // A request made without the page is refused too.
        var token = AdminBrowser.AntiforgeryTokenIn(page);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostFormAsync(Address(_tenant), Form("true"), token)).Status);
        Assert.Empty(Changes());

        SetProduct(TenantProduct.Pos, hasRight: true);
        Assert.Contains("endOwnChannelModal", await DetailsAsync(admin), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostFormAsync(Address(_tenant), Form("false"), token)).Status);
        Assert.Equal([false], Changes());
    }

    /// <summary>WAS-410: a request waits on its own list and on the business's page, approving it publishes the order page.</summary>
    [Fact]
    public async Task ARequest_WaitsInTheList_UntilItIsApproved()
    {
        using var anonymous = _host.NewBrowser();
        Assert.Equal(HttpStatusCode.Redirect, (await anonymous.GetAsync(List)).Status);
        using var admin = await _host.SignedInAdminAsync("en-US");
        Assert.Contains("data-own-channel-requests-empty", (await admin.GetAsync(List)).Body, StringComparison.Ordinal);

        SetProduct(TenantProduct.Orders, hasRight: true);
        var inactive = _central.AddTenant("kapali", name: "Kapalı", isActive: false).Id;
        var pos = _central.AddTenant("kasa", name: "Kasa").Id;
        using (var db = _central.CreateContext())
        {
            foreach (var other in db.Tenants.Where(t => t.Id == pos || t.Id == inactive))
                other.HasOwnChannel = true;
            db.Tenants.Single(t => t.Id == pos).Product = TenantProduct.Pos;
            db.OwnChannelRequests.AddRange(OwnChannelTestKit.Request(inactive), OwnChannelTestKit.Request(pos));
            db.SaveChanges();
        }

        var id = Ask();
        var page = (await admin.GetAsync(List)).Body;
        Assert.Contains($"href=\"{List}/{id}\"", page, StringComparison.Ordinal);
        Assert.Contains("Bravo &amp; Pide", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Kapal", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Kasa", page, StringComparison.Ordinal);
        page = await DetailsAsync(admin);
        Assert.Contains($"href=\"{List}/{id}\"", page, StringComparison.Ordinal);
        Assert.Contains("The page is not published yet, so no charge has started.", page, StringComparison.Ordinal);

        page = (await admin.GetAsync($"{List}/{id}")).Body;
        Assert.Contains("data-own-channel-request=\"Open\"", page, StringComparison.Ordinal);
        // No payment is taken by Wasla yet, and nothing says one was.
        Assert.Contains("Not collected through Wasla yet", page, StringComparison.OrdinalIgnoreCase);
        var token = AdminBrowser.AntiforgeryTokenIn(page);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync($"{List}/{id}/approve", null)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync($"{List}/{Guid.NewGuid()}/approve", token)).Status);

        // The menu is still empty: the team reads what is missing, and nothing is published.
        _tenants.Seed(_tenant, db => db.OwnChannelSettings.Add(OwnChannelTestKit.Settings(published: false)));
        var refused = await admin.PostAsync($"{List}/{id}/approve", token);
        Assert.Equal(HttpStatusCode.OK, refused.Status);
        Assert.Contains("data-own-channel-missing", refused.Body, StringComparison.Ordinal);
        Assert.False(IsPublished());

        _tenants.Seed(_tenant, db => db.CatalogCategories.Add(OwnChannelTestKit.Menu()));
        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostAsync($"{List}/{id}/approve", token)).Status);
        Assert.True(IsPublished());
        page = (await admin.GetAsync($"{List}/{id}")).Body;
        Assert.Contains("data-own-channel-request=\"Approved\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain($"{List}/{id}/approve", page, StringComparison.Ordinal);
        Assert.Contains("data-own-channel-requests-empty", (await admin.GetAsync(List)).Body, StringComparison.Ordinal);
        page = await DetailsAsync(admin);
        Assert.DoesNotContain("data-own-channel-requested", page, StringComparison.Ordinal);
        Assert.Contains("data-own-channel-first-published", page, StringComparison.Ordinal);
    }

    /// <summary>A request is turned down with a reason only, which stays readable, and is answered once.</summary>
    [Fact]
    public async Task ADecline_NeedsAReason_AndIsAnsweredOnce()
    {
        SetProduct(TenantProduct.Orders, hasRight: true);
        var id = Ask();
        using var admin = await _host.SignedInAdminAsync("en-US");
        var token = AdminBrowser.AntiforgeryTokenIn((await admin.GetAsync($"{List}/{id}")).Body);

        foreach (var (note, kept) in new[] { ("  ", ""), (new string('a', OwnChannelRequest.DecisionNoteMaxLength + 1), "aaaa") })
        {
            var refused = await admin.PostFormAsync($"{List}/{id}/decline", new Dictionary<string, string> { ["note"] = note }, token);
            Assert.Equal(HttpStatusCode.OK, refused.Status);
            Assert.Contains("id=\"ownChannelNoteError\"", refused.Body, StringComparison.Ordinal);
            Assert.Contains(kept, refused.Body, StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostFormAsync($"{List}/{id}/decline", new Dictionary<string, string> { ["note"] = " Fotoğraf <eksik> " }, token)).Status);
        var page = (await admin.GetAsync($"{List}/{id}")).Body;
        Assert.Contains("data-own-channel-request=\"Declined\"", page, StringComparison.Ordinal);
        Assert.Contains("Fotoğraf <eksik></dd>", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
        Assert.DoesNotContain("<eksik>", page, StringComparison.Ordinal);

        await admin.PostAsync($"{List}/{id}/approve", token);
        Assert.Contains("data-own-channel-request=\"Declined\"", (await admin.GetAsync($"{List}/{id}")).Body, StringComparison.Ordinal);
    }

    /// <summary>WAS-424: a domain waits in the same list. Closing it says that the business was spoken with, and publishes nothing.</summary>
    [Fact]
    public async Task ADomainRequest_IsClosedAfterSpeakingWithTheBusiness()
    {
        SetProduct(TenantProduct.Orders, hasRight: true);
        _tenants.Seed(_tenant, db => db.OwnChannelSettings.Add(OwnChannelTestKit.Settings(published: false)));
        const string name = "kurgu-ocakbaşı.com";
        var request = OwnChannelTestKit.DomainRequest(_tenant, OwnDomainName.Read(name)!.Ascii, owns: true);
        using (var db = _central.CreateContext())
        {
            db.OwnChannelRequests.Add(request);
            db.SaveChanges();
        }

        using var admin = await _host.SignedInAdminAsync("en-US");
        var page = WebUtility.HtmlDecode((await admin.GetAsync(List)).Body);
        Assert.Contains("Own domain", page, StringComparison.Ordinal);
        Assert.Contains(name, page, StringComparison.Ordinal);

        page = (await admin.GetAsync($"{List}/{request.Id}")).Body;
        var token = AdminBrowser.AntiforgeryTokenIn(page);
        page = WebUtility.HtmlDecode(page);
        foreach (var text in new[] { name, $"As registered: {request.DomainName}", "The business says it has this domain already.", "399 TL a month on top of the price of web orders", "Close as spoken about" })
            Assert.Contains(text, page, StringComparison.Ordinal);
        Assert.DoesNotContain("Approve and publish", page, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostAsync($"{List}/{request.Id}/approve", token)).Status);
        page = (await admin.GetAsync($"{List}/{request.Id}")).Body;
        Assert.Contains("The request is closed.", page, StringComparison.Ordinal);
        Assert.Contains("The business was spoken with", page, StringComparison.Ordinal);
        Assert.Contains("data-own-channel-requests-empty", (await admin.GetAsync(List)).Body, StringComparison.Ordinal);
        Assert.False(IsPublished());
    }

    /// <summary>The charge starts after the first publishing, so the team sees that day and the first payment that holds the price.</summary>
    [Fact]
    public async Task TheBusinessPage_SaysFromWhenThePageIsCharged()
    {
        SetProduct(TenantProduct.Orders, hasRight: true);
        using (var db = _central.CreateContext())
        {
            db.OwnChannelRequests.Add(OwnChannelTestKit.Request(_tenant, OwnChannelRequestStatus.Approved, new DateTime(2027, 1, 20, 9, 0, 0, DateTimeKind.Utc)));
            db.SaveChanges();
        }

        using var admin = await _host.SignedInAdminAsync("en-US");
        var page = await DetailsAsync(admin);
        Assert.Matches("data-own-channel-first-published>[\\s\\S]{0,200}1/20/2027", page);
        Assert.Matches("data-own-channel-charged>[^<]+<", page);

        using (var db = _central.CreateContext())
        {
            db.TenantMemberships.Add(new TenantMembership { TenantId = _tenant, BillingPeriod = BillingSubscription.YearlyPeriod });
            db.SaveChanges();
        }

        Assert.Matches("data-own-channel-charged>[^<]*2/20/2027", await DetailsAsync(admin));
    }

    private const string List = "/admin/own-channel-requests";

    private Guid Ask()
    {
        using var db = _central.CreateContext();
        var request = OwnChannelTestKit.Request(_tenant);
        db.OwnChannelRequests.Add(request);
        db.SaveChanges();
        return request.Id;
    }

    private bool IsPublished()
    {
        var published = false;
        _tenants.Seed(_tenant, db => published = db.OwnChannelSettings.Single().IsPublished);
        return published;
    }

    private async Task<string> DetailsAsync(AdminBrowser admin) => (await admin.GetAsync($"/admin/restaurants/{_tenant}")).Body;

    private static string Address(Guid tenant) => $"/admin/restaurants/{tenant}/own-channel";

    private static Dictionary<string, string> Form(string granted) => new() { ["granted"] = granted };

    private void SetProduct(TenantProduct product, bool hasRight)
    {
        using var db = _central.CreateContext();
        var tenant = db.Tenants.Single(t => t.Id == _tenant);
        (tenant.Product, tenant.HasOwnChannel) = (product, hasRight);
        db.SaveChanges();
    }

    /// <summary>The recorded changes, oldest first. The last one is what the business has.</summary>
    private List<bool> Changes()
    {
        using var db = _central.CreateContext();
        var changes = db.OwnChannelRightChanges.AsEnumerable().OrderBy(c => c.ChangedAtUtc).Select(c => c.Granted).ToList();
        if (changes.Count > 0)
            Assert.Equal(changes[^1], db.Tenants.Single(t => t.Id == _tenant).HasOwnChannel);
        return changes;
    }
}
