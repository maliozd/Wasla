using System.Net;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Plans;

/// <summary>WAS-430: a business's package on its Central Admin page, the question before Starter, and who may change it.</summary>
public sealed class TenantPackageAdminWebTests : IAsyncLifetime
{
    private const string Question = "id=\"starterPackageModal\"";

    private readonly CentralTestDatabase _central = new();
    private readonly RecordingTenantDbFactory _tenants = new();
    private AdminWebHost _host = null!;
    private Guid _tenant;

    public async ValueTask InitializeAsync()
    {
        _tenant = _central.AddTenant("bravo-pide", name: "Bravo & Pide").Id;
        _tenants.CreateTenantDatabase(_tenant);
        // Its settings have automatic approval on.
        _tenants.Seed(_tenant, db => TenantSeed.HealthyTenant(db, DateTime.UtcNow));
        _host = await AdminWebHost.StartAsync(_central, _tenants);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _tenants.Dispose();
        _central.Dispose();
    }

    [Fact]
    public async Task OnlyACentralAdmin_WithTheToken_ChangesThePackage_AndStarterAsksFirst()
    {
        using var anonymous = _host.NewBrowser();
        Assert.Equal(HttpStatusCode.Redirect, (await anonymous.PostFormAsync(Address(_tenant), Form("Starter"), null)).Status);

        using var admin = await _host.SignedInAdminAsync("en-US");
        var page = await PageAsync(admin);
        Assert.Contains("data-tenant-package=\"Pro\"", page, StringComparison.Ordinal);
        Assert.Contains(Question, page, StringComparison.Ordinal);
        Assert.Contains("Move Bravo & Pide to the Starter package?", page, StringComparison.Ordinal);
        Assert.Contains("Yemeksepeti cancels an order nobody approves", page, StringComparison.Ordinal);
        Assert.Contains("data-auto-approve-on", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-tenant-package-change", page, StringComparison.Ordinal);
        var token = AdminBrowser.AntiforgeryTokenIn(page);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostFormAsync(Address(_tenant), Form("Starter"), null)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostFormAsync(Address(_tenant), Form("9"), token)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync(Address(_tenant), token)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostFormAsync(Address(Guid.NewGuid()), Form("Starter"), token)).Status);
        Assert.Equal((TenantPackage.Pro, 0), Stored());

        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostFormAsync(Address(_tenant), Form("Starter"), token)).Status);

        Assert.Equal((TenantPackage.Starter, 1), Stored());
        var after = await PageAsync(admin);
        Assert.Contains("Package saved: Starter.", after, StringComparison.Ordinal);
        Assert.Contains("data-tenant-package=\"Starter\"", after, StringComparison.Ordinal);
        Assert.Contains("data-tenant-package-change", after, StringComparison.Ordinal);
        Assert.Contains("Saved as on, not in the package", after, StringComparison.Ordinal);
        // The way up asks nothing.
        Assert.DoesNotContain(Question, after, StringComparison.Ordinal);
        using var db = _central.CreateContext();
        Assert.Equal(db.CentralAdminUsers.Single(a => a.Email == AdminWebHost.AdminEmail).Id, db.TenantPackageChanges.Single().ActorId);
    }

    /// <summary>The packages are packages of Wasla Orders.</summary>
    [Fact]
    public async Task ABusinessThatIsNotOnOrders_IsOfferedNoChange_AndGetsNone()
    {
        using (var db = _central.CreateContext())
        {
            db.Tenants.Single(t => t.Id == _tenant).Product = TenantProduct.Pos;
            db.SaveChanges();
        }

        using var admin = await _host.SignedInAdminAsync("en-US");
        var page = await PageAsync(admin);

        Assert.DoesNotContain(Address(_tenant) + "\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain(Question, page, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostFormAsync(Address(_tenant), Form("Starter"), AdminBrowser.AntiforgeryTokenIn(page))).Status);
        Assert.Equal((TenantPackage.Pro, 0), Stored());
    }

    private async Task<string> PageAsync(AdminBrowser admin) => WebUtility.HtmlDecode((await admin.GetAsync($"/admin/restaurants/{_tenant}")).Body);

    private static string Address(Guid tenant) => $"/admin/restaurants/{tenant}/package";

    private static Dictionary<string, string> Form(string package) => new() { ["package"] = package };

    private (TenantPackage, int) Stored()
    {
        using var db = _central.CreateContext();
        return (db.Tenants.Single(t => t.Id == _tenant).Package, db.TenantPackageChanges.Count());
    }
}
