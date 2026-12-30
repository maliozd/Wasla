using System.Net;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Couriers;

/// <summary>WAS-381: a business's courier package on its Central Admin page, and who may change it.</summary>
public sealed class CourierPackageAdminWebTests : IAsyncLifetime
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
    public async Task OnlyACentralAdmin_WithTheToken_ChangesThePackage()
    {
        using var anonymous = _host.NewBrowser();
        Assert.Equal(HttpStatusCode.Redirect, (await anonymous.PostFormAsync(Address(_tenant), Form("Basic"), null)).Status);

        using var admin = await _host.SignedInAdminAsync("en-US");
        var details = $"/admin/restaurants/{_tenant}";
        var page = (await admin.GetAsync(details)).Body;
        Assert.Contains($"action=\"{Address(_tenant)}\"", page, StringComparison.Ordinal);
        Assert.Equal("Closed", Chosen(page));
        var token = AdminBrowser.AntiforgeryTokenIn(page);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostFormAsync(Address(_tenant), Form("Basic"), null)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostFormAsync(Address(_tenant), Form("9"), token)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync(Address(_tenant), token)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostFormAsync(Address(Guid.NewGuid()), Form("Basic"), token)).Status);
        Assert.Equal((CourierPackage.Closed, 0), Stored());

        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostFormAsync(Address(_tenant), Form("WithLocation"), token)).Status);

        Assert.Equal((CourierPackage.WithLocation, 1), Stored());
        var after = (await admin.GetAsync(details)).Body;
        Assert.Contains("Courier package saved: Courier and location.", after, StringComparison.Ordinal);
        Assert.Equal("WithLocation", Chosen(after));
        using var db = _central.CreateContext();
        Assert.Equal(db.CentralAdminUsers.Single(a => a.Email == AdminWebHost.AdminEmail).Id, db.CourierPackageChanges.Single().ActorId);
    }

    /// <summary>A business that Wasla Orders does not serve has no use for the package, so its page offers none.</summary>
    [Fact]
    public async Task ABusinessThatIsNotOnOrders_IsOfferedNoPackage_AndGetsNone()
    {
        using (var db = _central.CreateContext())
        {
            db.Tenants.Single(t => t.Id == _tenant).Product = TenantProduct.Pos;
            db.SaveChanges();
        }

        using var admin = await _host.SignedInAdminAsync("en-US");
        var page = (await admin.GetAsync($"/admin/restaurants/{_tenant}")).Body;

        Assert.DoesNotContain(Address(_tenant), page, StringComparison.Ordinal);
        Assert.Contains("The courier package can only be opened for a business that uses Wasla Orders.", page, StringComparison.Ordinal);

        // A request made without the page is refused too.
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostFormAsync(Address(_tenant), Form("Basic"), AdminBrowser.AntiforgeryTokenIn(page))).Status);
        Assert.Equal((CourierPackage.Closed, 0), Stored());
    }

    /// <summary>The one package the page shows as chosen.</summary>
    private static string Chosen(string page) =>
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, "<input[^>]*name=\"package\"[^>]*>").Select(m => m.Value), i => i.Contains("checked", StringComparison.Ordinal))
            .Split("value=\"")[1].Split('"')[0];

    private static string Address(Guid tenant) => $"/admin/restaurants/{tenant}/courier-package";

    private static Dictionary<string, string> Form(string package) => new() { ["package"] = package };

    private (CourierPackage, int) Stored()
    {
        using var db = _central.CreateContext();
        return (db.Tenants.Single(t => t.Id == _tenant).CourierPackage, db.CourierPackageChanges.Count());
    }
}
