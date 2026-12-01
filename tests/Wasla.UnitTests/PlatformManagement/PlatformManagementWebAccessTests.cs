using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-268 over HTTP, through the real tenant pipeline (<see cref="TenantSessionWebHost"/>: tenant resolution, the tenant
/// cookie with its session check, the policies Web registers, antiforgery and the gate filter), with fake users and no
/// provider. The branch and menu screens (A2 WAS-273, B2 WAS-274) do not exist yet, so the entry probe
/// (<see cref="PlatformManagementProbes.Entry"/>) stands in for them; it records where a screen would call its service and
/// so the provider. The matrix:
/// <list type="bullet">
/// <item>Owner and Manager reach it; Kitchen, Cashier and Viewer are sent to the access-denied page; anonymous requests
/// and another tenant's session go to sign-in.</item>
/// <item>A write without a valid antiforgery token is refused.</item>
/// <item>With the gate off, or on for other tenants only, every role that the policy admits gets 404 and nothing runs.</item>
/// <item>A tenant that has left Orders gets the same 404 within the tenant-resolution cache window, before anything runs;
/// after it, tenant resolution refuses it as it refuses an inactive tenant.</item>
/// </list>
/// </summary>
public sealed class PlatformManagementWebAccessTests
{
    /// <summary>
    /// Real Web entry points of platform branch and menu management that this matrix covers, as
    /// <c>PlatformManagementEndpointContractTests</c> names them ("METHOD route"). None exists yet: A2 and B2 add theirs
    /// here, and run them through the same cases as the entry probe below.
    /// </summary>
    public static IReadOnlySet<string> RealEntryPoints { get; } = new HashSet<string>(StringComparer.Ordinal);

    private const string Path = PlatformManagementProbes.EntryPath;
    private const string AccessDenied = "/auth/access-denied";
    private const string Login = "/auth/login";

    [Fact]
    public async Task OwnerAndManager_AreAdmitted_KitchenCashierAndViewer_AreRefused()
    {
        using var storage = new TenantSessionStorage();
        await using var web = await StartAsync(storage, enabled: true, storage.AlphaId, storage.BetaId);
        var calls = web.Services.GetRequiredService<ProviderCallRecorder>();

        foreach (var role in new[] { UserRole.Owner, UserRole.Manager })
        {
            using var client = await SignInAsync(web, storage.AlphaId, role);

            var read = await client.GetAsync(Path);
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            var token = await client.AntiforgeryTokenAsync(Path);
            Assert.Equal(HttpStatusCode.OK, (await client.PostFormAsync(Path, [new("__RequestVerificationToken", token)])).StatusCode);
            // A write without a valid antiforgery token is refused before the gate and the action.
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostFormAsync(Path, [])).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostFormAsync(Path, [new("__RequestVerificationToken", "forged")])).StatusCode);
        }

        Assert.Equal(["read", "read", "write", "read", "read", "write"], calls.Calls);

        foreach (var role in new[] { UserRole.Kitchen, UserRole.Cashier, UserRole.Viewer })
        {
            using var client = await SignInAsync(web, storage.AlphaId, role);
            var token = await client.AntiforgeryTokenAsync(AccessDenied);

            AssertRedirectTo(AccessDenied, await client.GetAsync(Path));
            AssertRedirectTo(AccessDenied, await client.PostFormAsync(Path, [new("__RequestVerificationToken", token)]));
        }

        using (var anonymous = web.Client(TenantSessionWebHost.AlphaHost))
        {
            AssertRedirectTo(Login, await anonymous.GetAsync(Path));
            AssertRedirectTo(Login, await anonymous.PostFormAsync(Path, []));
        }

        Assert.Equal(6, calls.Calls.Count);
    }

    /// <summary>Both tenants are inside the gate: an alpha Owner's session sent to beta's host is not a beta session.</summary>
    [Fact]
    public async Task AnotherTenantsSession_IsRefused()
    {
        using var storage = new TenantSessionStorage();
        await using var web = await StartAsync(storage, enabled: true, storage.AlphaId, storage.BetaId);
        var calls = web.Services.GetRequiredService<ProviderCallRecorder>();
        using var alpha = await SignInAsync(web, storage.AlphaId, UserRole.Owner);
        using var replay = alpha.ReplayTo(web.BaseAddress, TenantSessionWebHost.BetaHost);

        Assert.NotEqual(HttpStatusCode.OK, (await replay.GetAsync(Path)).StatusCode);
        Assert.Empty(calls.Calls);

        using var beta = await SignInAsync(web, storage.BetaId, UserRole.Manager);
        Assert.Equal(HttpStatusCode.OK, (await beta.GetAsync(Path)).StatusCode);
        Assert.Equal(["read"], calls.Calls);
    }

    [Theory]
    [InlineData(false, "alpha")]
    [InlineData(true, "beta")]
    public async Task OutsideTheGate_EveryAdmittedRole_GetsNotFound_AndNothingRuns(bool enabled, string listed)
    {
        using var storage = new TenantSessionStorage();
        await using var web = await StartAsync(storage, enabled, listed == "alpha" ? storage.AlphaId : storage.BetaId);
        var calls = web.Services.GetRequiredService<ProviderCallRecorder>();

        foreach (var role in new[] { UserRole.Owner, UserRole.Manager })
        {
            using var client = await SignInAsync(web, storage.AlphaId, role);
            // A valid token for this session, so the write reaches the gate.
            var token = await client.AntiforgeryTokenAsync(AccessDenied);

            await AssertNotFoundAsync(await client.GetAsync(Path));
            await AssertNotFoundAsync(await client.PostFormAsync(Path, [new("__RequestVerificationToken", token)]));
        }

        // The policy still answers first for a role outside it.
        using (var kitchen = await SignInAsync(web, storage.AlphaId, UserRole.Kitchen))
            AssertRedirectTo(AccessDenied, await kitchen.GetAsync(Path));

        Assert.Empty(calls.Calls);
    }

    [Fact]
    public async Task ATenantThatLeftOrders_IsRefusedLikeAnInactiveTenant_AndNothingRuns()
    {
        using var storage = new TenantSessionStorage();
        await using var web = await StartAsync(storage, enabled: true, storage.AlphaId);
        var calls = web.Services.GetRequiredService<ProviderCallRecorder>();
        using var owner = await SignInAsync(web, storage.AlphaId, UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(Path);
        Assert.Equal(["read"], calls.Calls);

        SetProduct(storage, storage.AlphaId, TenantProduct.MovingToPos);

        // Tenant resolution still holds alpha in its cache; the gate reads the assignment again.
        await AssertNotFoundAsync(await owner.GetAsync(Path));
        await AssertNotFoundAsync(await owner.PostFormAsync(Path, [new("__RequestVerificationToken", token)]));
        Assert.Equal(["read"], calls.Calls);

        // A Web instance that has not resolved alpha yet refuses it at resolution, as it does an inactive tenant.
        await using var fresh = await StartAsync(storage, enabled: true, storage.AlphaId);
        using var replay = owner.ReplayTo(fresh.BaseAddress, TenantSessionWebHost.AlphaHost);
        Assert.NotEqual(HttpStatusCode.OK, (await replay.GetAsync(Path)).StatusCode);
        Assert.Empty(fresh.Services.GetRequiredService<ProviderCallRecorder>().Calls);

        SetProduct(storage, storage.AlphaId, TenantProduct.Orders);
        SetActive(storage, storage.AlphaId, false);
        await using var inactive = await StartAsync(storage, enabled: true, storage.AlphaId);
        using var inactiveReplay = owner.ReplayTo(inactive.BaseAddress, TenantSessionWebHost.AlphaHost);
        Assert.Equal((await replay.GetAsync(Path)).StatusCode, (await inactiveReplay.GetAsync(Path)).StatusCode);
    }

    private static async Task<TenantSessionWebHost> StartAsync(TenantSessionStorage storage, bool enabled, params Guid[] tenantIds)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["Wasla:PlatformManagement:Enabled"] = enabled ? "true" : "false",
            // Several sign-ins from one client network in one test.
            ["AuthenticationRateLimiting:TenantLogin:PermitLimit"] = "10000"
        };
        for (var i = 0; i < tenantIds.Length; i++)
            configuration[$"Wasla:PlatformManagement:TenantIds:{i}"] = tenantIds[i].ToString();

        return await TenantSessionWebHost.StartAsync(
            sharedDataProtectionKeys: storage.Keys,
            configuration: configuration,
            configureServices: services => services.AddPlatformManagementProbes(),
            storage: storage);
    }

    private static async Task<TenantSessionClient> SignInAsync(TenantSessionWebHost web, Guid tenantId, UserRole role)
    {
        var host = tenantId == web.AlphaId ? TenantSessionWebHost.AlphaHost : TenantSessionWebHost.BetaHost;
        var email = $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@example.test";
        web.SeedUser(tenantId, email, role);
        var client = web.Client(host);
        await client.LoginAsync(email);
        return client;
    }

    private static void AssertRedirectTo(string path, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        // The cookie handler sends an absolute URL on the same tenant host.
        var location = response.Headers.Location;
        Assert.NotNull(location);
        Assert.StartsWith(path, location.IsAbsoluteUri ? location.PathAndQuery : location.OriginalString, StringComparison.Ordinal);
    }

    private static async Task AssertNotFoundAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static void SetProduct(TenantSessionStorage storage, Guid tenantId, TenantProduct product)
    {
        using var db = storage.Central.CreateContext();
        db.Tenants.Single(t => t.Id == tenantId).Product = product;
        db.SaveChanges();
    }

    private static void SetActive(TenantSessionStorage storage, Guid tenantId, bool isActive)
    {
        using var db = storage.Central.CreateContext();
        db.Tenants.Single(t => t.Id == tenantId).IsActive = isActive;
        db.SaveChanges();
    }
}
