using System.Net;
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
        Assert.Contains("An add-on of 500 TL a month, VAT included.", page, StringComparison.Ordinal);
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
        Assert.Contains("data-own-channel=\"none\"", await DetailsAsync(admin), StringComparison.Ordinal);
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

    /// <summary>WAS-410: an open request waits in the menu and on its own list, the business's page shows it, and the right answers it.</summary>
    [Fact]
    public async Task ARequest_WaitsInTheMenuAndTheList_UntilTheRightIsGiven()
    {
        const string list = "/admin/own-channel-requests";
        using var anonymous = _host.NewBrowser();
        Assert.Equal(HttpStatusCode.Redirect, (await anonymous.GetAsync(list)).Status);
        using var admin = await _host.SignedInAdminAsync("en-US");
        Assert.Contains("data-own-channel-requests-empty", (await admin.GetAsync(list)).Body, StringComparison.Ordinal);

        var inactive = _central.AddTenant("kapali", name: "Kapalı", isActive: false).Id;
        var pos = _central.AddTenant("kasa", name: "Kasa").Id;
        using (var db = _central.CreateContext())
        {
            db.Tenants.Single(t => t.Id == pos).Product = TenantProduct.Pos;
            foreach (var (tenant, user) in new[] { (_tenant, (Guid?)Guid.NewGuid()), (inactive, null), (pos, null) })
                db.OwnChannelRequests.Add(new() { Id = Guid.NewGuid(), TenantId = tenant, RequestedByUserId = user, RequestedAtUtc = DateTime.UtcNow.AddDays(-1) });
            db.SaveChanges();
        }

        var page = (await admin.GetAsync(list)).Body;
        Assert.Contains($"href=\"/admin/restaurants/{_tenant}\"", page, StringComparison.Ordinal);
        Assert.Contains("Bravo &amp; Pide", page, StringComparison.Ordinal);
        Assert.DoesNotContain(inactive.ToString(), page, StringComparison.Ordinal);
        Assert.DoesNotContain(pos.ToString(), page, StringComparison.Ordinal);

        page = await DetailsAsync(admin);
        Assert.Contains("data-own-channel-requested", page, StringComparison.Ordinal);
        await admin.PostFormAsync(Address(_tenant), Form("true"), AdminBrowser.AntiforgeryTokenIn(page));
        Assert.Contains("data-own-channel-requests-empty", (await admin.GetAsync(list)).Body, StringComparison.Ordinal);
        Assert.DoesNotContain("data-own-channel-requested", await DetailsAsync(admin), StringComparison.Ordinal);
    }

    /// <summary>The charge starts when the page is published, so the team sees that day; stopping the page does not hide it.</summary>
    [Fact]
    public async Task TheBusinessPage_SaysWhenTheOrderPageWasFirstPublished()
    {
        SetProduct(TenantProduct.Orders, hasRight: true);
        using var admin = await _host.SignedInAdminAsync("en-US");
        Assert.Contains("The page is not published yet, so no charge has started.", await DetailsAsync(admin), StringComparison.Ordinal);

        _tenants.Seed(_tenant, db =>
        {
            var settings = OwnChannelTestKit.Settings(published: false);
            settings.FirstPublishedAtUtc = new DateTime(2027, 1, 20, 9, 0, 0, DateTimeKind.Utc);
            db.OwnChannelSettings.Add(settings);
        });
        Assert.Matches("data-own-channel-first-published>[\\s\\S]{0,200}2027", await DetailsAsync(admin));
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
