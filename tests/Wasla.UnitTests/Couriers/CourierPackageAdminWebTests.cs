using System.Net;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Couriers;

/// <summary>WAS-381: who may change a business's courier package over HTTP. The page with the choice comes with the new Central Admin look.</summary>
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
        var token = AdminBrowser.AntiforgeryTokenIn((await admin.GetAsync(details)).Body);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostFormAsync(Address(_tenant), Form("Basic"), null)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostFormAsync(Address(_tenant), Form("9"), token)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync(Address(_tenant), token)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostFormAsync(Address(Guid.NewGuid()), Form("Basic"), token)).Status);
        Assert.Equal((CourierPackage.Closed, 0), Stored());

        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostFormAsync(Address(_tenant), Form("WithLocation"), token)).Status);

        Assert.Equal((CourierPackage.WithLocation, 1), Stored());
        Assert.Contains("Courier package saved: Courier and location.", (await admin.GetAsync(details)).Body, StringComparison.Ordinal);
        using var db = _central.CreateContext();
        Assert.Equal(db.CentralAdminUsers.Single(a => a.Email == AdminWebHost.AdminEmail).Id, db.CourierPackageChanges.Single().ActorId);
    }

    private static string Address(Guid tenant) => $"/admin/restaurants/{tenant}/courier-package";

    private static Dictionary<string, string> Form(string package) => new() { ["package"] = package };

    private (CourierPackage, int) Stored()
    {
        using var db = _central.CreateContext();
        return (db.Tenants.Single(t => t.Id == _tenant).CourierPackage, db.CourierPackageChanges.Count());
    }
}
