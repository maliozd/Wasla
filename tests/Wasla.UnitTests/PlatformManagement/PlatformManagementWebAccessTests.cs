using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>One Web entry point that the HTTP matrix (<see cref="PlatformManagementWebAccessTests"/>) runs.</summary>
/// <param name="Route">The endpoint as <c>PlatformManagementEndpointContractTests</c> names it: "METHOD route".</param>
/// <param name="Path">A request path that the test host answers for this endpoint.</param>
/// <param name="Admitted">The status an Owner or a Manager of a tenant inside the gate gets.</param>
/// <param name="Records">
/// What the entry probe records when its action runs. Null for a real entry point: the matrix shows that its refusals
/// are answered before the action, and its own tests show what its service and the provider receive.
/// </param>
/// <param name="Form">
/// The fields a write posts besides the antiforgery token, so an admitted request reaches its action with a valid form.
/// </param>
public sealed record PlatformManagementEntryPoint(
    string Route,
    string Path,
    HttpStatusCode Admitted,
    string? Records = null,
    IReadOnlyList<KeyValuePair<string, string>>? Form = null)
{
    public string Method => Route[..Route.IndexOf(' ', StringComparison.Ordinal)];

    public bool IsWrite => Method is not ("GET" or "HEAD");

    public override string ToString() => Route;
}

/// <summary>
/// WAS-268 over HTTP, through the real tenant pipeline (<see cref="TenantSessionWebHost"/>: tenant resolution, the tenant
/// cookie with its session check, the policies Web registers, antiforgery and the gate filter), with fake users and no
/// provider. Every case is a theory over the entry probe (<see cref="ProbeEntries"/>) and every real entry point in
/// <see cref="RealEntries"/>, so listing an entry point runs it through the whole matrix:
/// <list type="bullet">
/// <item>Owner and Manager are admitted; Kitchen, Cashier and Viewer are sent to the access-denied page; anonymous
/// requests and another tenant's session are sent to sign-in.</item>
/// <item>A write without a valid antiforgery token is refused.</item>
/// <item>With the gate off, or on for other tenants only, every role that the policy admits gets 404 and nothing runs.</item>
/// <item>A tenant that has left Orders or has been deactivated gets the same 404 within the tenant-resolution cache
/// window, before anything runs; after it, tenant resolution refuses it as it refuses an inactive tenant.</item>
/// </list>
/// The entry probe records where a screen would call its service and so the provider. The real entry points (the entry
/// page and the branch card, A2 WAS-273) run against one Trendyol GO connection, <see cref="ConnectionId"/>, seeded in
/// both tenants, with the Mock provider mode's clients.
/// </summary>
public sealed class PlatformManagementWebAccessTests
{
    /// <summary>The Trendyol GO connection seeded with this id in alpha and in beta, so a real entry point's path is fixed.</summary>
    public static readonly Guid ConnectionId = Guid.Parse("27300000-0000-4000-8000-000000000273");

    /// <summary>
    /// Real Web entry points of platform branch and menu management. Every case of this matrix runs on each of them.
    /// <c>EveryRealEntryPoint_IsInTheHttpMatrix</c> fails while a mapped endpoint that carries the policy or the gate is
    /// missing. B2 (WAS-274) adds the menu screen's here.
    /// </summary>
    public static IReadOnlyList<PlatformManagementEntryPoint> RealEntries { get; } =
    [
        new("GET platform-management", "/platform-management", HttpStatusCode.OK),
        new("GET platform-management/connections/{connectionId:guid}/branch", $"/platform-management/connections/{ConnectionId}/branch", HttpStatusCode.OK),
        new(
            "POST platform-management/connections/{connectionId:guid}/branch/status",
            $"/platform-management/connections/{ConnectionId}/branch/status",
            HttpStatusCode.OK,
            Form: [new("targetStatus", "Closed"), new("idempotencyKey", "matrix-press")]),
        // B2 (WAS-274): the menu screen reads the mock menu of the seeded connection. An admitted press reaches the command
        // service and the mock provider, which rejects the unknown product: an answer (200), never a refusal.
        new("GET platform-management/connections/{connectionId:guid}/menu", $"/platform-management/connections/{ConnectionId}/menu", HttpStatusCode.OK),
        new(
            "POST platform-management/connections/{connectionId:guid}/menu/product-status",
            $"/platform-management/connections/{ConnectionId}/menu/product-status",
            HttpStatusCode.OK,
            Form: [new("productId", "matrix-product"), new("status", "passive"), new("idempotencyKey", "matrix-press")]),
        // WAS-280: the checks a screen makes while a command is under way. Both read Wasla's database only; with nothing
        // stored they answer the branch's stored status region and the product's empty state.
        new(
            "GET platform-management/connections/{connectionId:guid}/branch/status",
            $"/platform-management/connections/{ConnectionId}/branch/status?command={Guid.Empty}",
            HttpStatusCode.OK),
        new(
            "GET platform-management/connections/{connectionId:guid}/menu/product-status",
            $"/platform-management/connections/{ConnectionId}/menu/product-status?productId=matrix-product",
            HttpStatusCode.OK),
        // WAS-295: one product's price. An admitted press reaches the price command service, which reads the mock branch
        // and menu and refuses the unknown product before anything is sent: an answer (200), never a write. The check
        // reads Wasla's database only.
        new(
            "POST platform-management/connections/{connectionId:guid}/menu/product-price",
            $"/platform-management/connections/{ConnectionId}/menu/product-price",
            HttpStatusCode.OK,
            Form: [new("productId", "matrix-product"), new("price", "100"), new("idempotencyKey", "matrix-press")]),
        new(
            "GET platform-management/connections/{connectionId:guid}/menu/product-price",
            $"/platform-management/connections/{ConnectionId}/menu/product-price?productId=matrix-product",
            HttpStatusCode.OK),
        // The sidebar's "Menu and products": it takes no connection from the request and shows the seeded connection's
        // mock menu.
        new("GET platform-management/menu", "/platform-management/menu", HttpStatusCode.OK)
    ];

    /// <summary>The routes of <see cref="RealEntries"/>.</summary>
    public static IReadOnlySet<string> RealEntryPoints { get; } = RealEntries.Select(e => e.Route).ToHashSet(StringComparer.Ordinal);

    /// <summary>The entry probe's endpoints, which stand in for the screens and keep the matrix running while none exists.</summary>
    public static IReadOnlyList<PlatformManagementEntryPoint> ProbeEntries { get; } =
    [
        new("GET platform-management-probe", PlatformManagementProbes.EntryPath, HttpStatusCode.OK, "read"),
        new("POST platform-management-probe", PlatformManagementProbes.EntryPath, HttpStatusCode.OK, "write")
    ];

    private static readonly IReadOnlyDictionary<string, PlatformManagementEntryPoint> Entries =
        ProbeEntries.Concat(RealEntries).ToDictionary(e => e.Route, StringComparer.Ordinal);

    public static TheoryData<string> EntryPoints => Rows(Entries.Values);

    public static TheoryData<string> WriteEntryPoints => Rows(Entries.Values.Where(e => e.IsWrite));

    public static TheoryData<bool, string, string> GateCases
    {
        get
        {
            var data = new TheoryData<bool, string, string>();
            foreach (var route in Entries.Keys)
            {
                data.Add(false, "alpha", route);
                data.Add(true, "beta", route);
            }
            return data;
        }
    }

    public static TheoryData<string, string> TenantChanges
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var route in Entries.Keys)
            {
                data.Add(LeftOrders, route);
                data.Add(Deactivated, route);
            }
            return data;
        }
    }

    private const string AccessDenied = "/auth/access-denied";
    private const string Login = "/auth/login";
    private const string LeftOrders = "left Orders";
    private const string Deactivated = "deactivated";

    [Theory]
    [MemberData(nameof(EntryPoints))]
    public async Task OwnerAndManager_AreAdmitted(string route)
    {
        var entry = Entries[route];
        using var storage = new TenantSessionStorage();
        await using var web = await StartAsync(storage, enabled: true, storage.AlphaId, storage.BetaId);

        foreach (var role in new[] { UserRole.Owner, UserRole.Manager })
        {
            using var client = await SignInAsync(web, storage.AlphaId, role);
            Assert.Equal(entry.Admitted, (await SendAsync(client, entry, await client.AntiforgeryTokenAsync(AccessDenied))).StatusCode);
        }

        string[] expected = entry.Records is null ? [] : [entry.Records, entry.Records];
        Assert.Equal(expected, Calls(web));
    }

    [Theory]
    [MemberData(nameof(WriteEntryPoints))]
    public async Task AWrite_WithoutAValidAntiforgeryToken_IsRefused_AndNothingRuns(string route)
    {
        var entry = Entries[route];
        using var storage = new TenantSessionStorage();
        await using var web = await StartAsync(storage, enabled: true, storage.AlphaId);

        foreach (var role in new[] { UserRole.Owner, UserRole.Manager })
        {
            using var client = await SignInAsync(web, storage.AlphaId, role);
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(client, entry, token: null)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(client, entry, "forged")).StatusCode);
        }

        Assert.Empty(Calls(web));
    }

    [Theory]
    [MemberData(nameof(EntryPoints))]
    public async Task KitchenCashierAndViewer_AreSentToAccessDenied_AndAnonymousRequestsToSignIn(string route)
    {
        var entry = Entries[route];
        using var storage = new TenantSessionStorage();
        await using var web = await StartAsync(storage, enabled: true, storage.AlphaId);

        foreach (var role in new[] { UserRole.Kitchen, UserRole.Cashier, UserRole.Viewer })
        {
            using var client = await SignInAsync(web, storage.AlphaId, role);
            AssertRedirectTo(AccessDenied, await SendAsync(client, entry, await client.AntiforgeryTokenAsync(AccessDenied)));
        }

        using (var anonymous = web.Client(TenantSessionWebHost.AlphaHost))
            AssertRedirectTo(Login, await SendAsync(anonymous, entry, token: null));

        Assert.Empty(Calls(web));
    }

    /// <summary>
    /// Both tenants are inside the gate. An alpha Owner's session sent to beta's host is not a beta session: beta's session
    /// check rejects it, so the request is anonymous there and is sent to sign-in.
    /// </summary>
    [Theory]
    [MemberData(nameof(EntryPoints))]
    public async Task AnotherTenantsSession_IsSentToSignIn(string route)
    {
        var entry = Entries[route];
        using var storage = new TenantSessionStorage();
        await using var web = await StartAsync(storage, enabled: true, storage.AlphaId, storage.BetaId);
        using var alpha = await SignInAsync(web, storage.AlphaId, UserRole.Owner);
        var token = await alpha.AntiforgeryTokenAsync(AccessDenied);
        using var replay = alpha.ReplayTo(web.BaseAddress, TenantSessionWebHost.BetaHost);

        AssertRedirectTo(Login, await SendAsync(replay, entry, token));
        Assert.Empty(Calls(web));

        using var beta = await SignInAsync(web, storage.BetaId, UserRole.Manager);
        Assert.Equal(entry.Admitted, (await SendAsync(beta, entry, await beta.AntiforgeryTokenAsync(AccessDenied))).StatusCode);
    }

    [Theory]
    [MemberData(nameof(GateCases))]
    public async Task OutsideTheGate_EveryAdmittedRole_GetsNotFound_AndNothingRuns(bool enabled, string listed, string route)
    {
        var entry = Entries[route];
        using var storage = new TenantSessionStorage();
        await using var web = await StartAsync(storage, enabled, listed == "alpha" ? storage.AlphaId : storage.BetaId);

        foreach (var role in new[] { UserRole.Owner, UserRole.Manager })
        {
            using var client = await SignInAsync(web, storage.AlphaId, role);
            // A valid token for this session, so a write reaches the gate.
            await AssertNotFoundAsync(await SendAsync(client, entry, await client.AntiforgeryTokenAsync(AccessDenied)));
        }

        // The policy still answers first for a role outside it.
        using (var kitchen = await SignInAsync(web, storage.AlphaId, UserRole.Kitchen))
            AssertRedirectTo(AccessDenied, await SendAsync(kitchen, entry, await kitchen.AntiforgeryTokenAsync(AccessDenied)));

        Assert.Empty(Calls(web));
    }

    /// <summary>
    /// Tenant resolution keeps a resolved tenant in its cache for a few minutes and the session check reads only the user,
    /// so within that window a tenant that has left Orders or has been deactivated still reaches the gate. The gate reads
    /// the registry again and refuses it before anything runs.
    /// </summary>
    [Theory]
    [MemberData(nameof(TenantChanges))]
    public async Task ATenantThatLeftOrdersOrWasDeactivated_IsRefusedByTheGate_WithinTheResolutionCacheWindow(string change, string route)
    {
        var entry = Entries[route];
        using var storage = new TenantSessionStorage();
        await using var web = await StartAsync(storage, enabled: true, storage.AlphaId);
        using var owner = await SignInAsync(web, storage.AlphaId, UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(AccessDenied);
        Assert.Equal(entry.Admitted, (await SendAsync(owner, entry, token)).StatusCode);
        var before = Calls(web).Count;

        if (change == LeftOrders)
            SetProduct(storage, storage.AlphaId, TenantProduct.MovingToPos);
        else
            SetActive(storage, storage.AlphaId, false);

        // Tenant resolution still holds alpha: a page outside the gate answers as before.
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync(AccessDenied)).StatusCode);
        await AssertNotFoundAsync(await SendAsync(owner, entry, token));
        Assert.Equal(before, Calls(web).Count);
    }

    /// <summary>A Web instance that has not resolved the tenant yet refuses one that has left Orders at resolution, as it does an inactive tenant.</summary>
    [Theory]
    [MemberData(nameof(EntryPoints))]
    public async Task AfterTheCacheWindow_ResolutionRefusesATenantThatLeftOrders_LikeAnInactiveTenant(string route)
    {
        var entry = Entries[route];
        using var storage = new TenantSessionStorage();
        await using var web = await StartAsync(storage, enabled: true, storage.AlphaId);
        using var owner = await SignInAsync(web, storage.AlphaId, UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(AccessDenied);

        SetProduct(storage, storage.AlphaId, TenantProduct.MovingToPos);
        await using var moved = await StartAsync(storage, enabled: true, storage.AlphaId);
        using var movedReplay = owner.ReplayTo(moved.BaseAddress, TenantSessionWebHost.AlphaHost);
        var movedAnswer = (await SendAsync(movedReplay, entry, token)).StatusCode;

        SetProduct(storage, storage.AlphaId, TenantProduct.Orders);
        SetActive(storage, storage.AlphaId, false);
        await using var inactive = await StartAsync(storage, enabled: true, storage.AlphaId);
        using var inactiveReplay = owner.ReplayTo(inactive.BaseAddress, TenantSessionWebHost.AlphaHost);

        Assert.NotEqual(entry.Admitted, movedAnswer);
        Assert.Equal((await SendAsync(inactiveReplay, entry, token)).StatusCode, movedAnswer);
        Assert.Empty(Calls(web));
        Assert.Empty(Calls(moved));
        Assert.Empty(Calls(inactive));
    }

    private static TheoryData<string> Rows(IEnumerable<PlatformManagementEntryPoint> entries)
    {
        var data = new TheoryData<string>();
        foreach (var entry in entries)
            data.Add(entry.Route);
        return data;
    }

    private static IReadOnlyList<string> Calls(TenantSessionWebHost web) => web.Services.GetRequiredService<ProviderCallRecorder>().Calls;

    private static Task<HttpResponseMessage> SendAsync(TenantSessionClient client, PlatformManagementEntryPoint entry, string? token)
    {
        KeyValuePair<string, string>[] form = token is null ? [.. entry.Form ?? []] : [new("__RequestVerificationToken", token), .. entry.Form ?? []];
        return entry.Method switch
        {
            "GET" => client.GetAsync(entry.Path),
            "POST" => client.PostFormAsync(entry.Path, form),
            _ => throw new NotSupportedException($"The matrix sends GET and POST; add {entry.Method} before listing {entry.Route}.")
        };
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

        var web = await TenantSessionWebHost.StartAsync(
            sharedDataProtectionKeys: storage.Keys,
            configuration: configuration,
            configureServices: services => services.AddPlatformManagementProbes(),
            storage: storage);
        foreach (var tenantId in new[] { web.AlphaId, web.BetaId })
            SeedConnection(web, tenantId);
        return web;
    }

    /// <summary>One active Trendyol GO connection with <see cref="ConnectionId"/>, once per tenant database (hosts share storage).</summary>
    private static void SeedConnection(TenantSessionWebHost web, Guid tenantId) =>
        web.Tenants.Seed(tenantId, db =>
        {
            if (db.PlatformConnections.Any(c => c.Id == ConnectionId))
                return;
            db.PlatformConnections.Add(new PlatformConnection
            {
                Id = ConnectionId,
                Platform = FoodPlatform.TrendyolYemek,
                StoreId = "MATRIX-STORE",
                SupplierId = "MATRIX-SUPPLIER",
                ExecutorEmail = "executor@matrix.test",
                // Fake markers: the Mock clients read no credential.
                EncryptedApiKey = "fake-api-key",
                EncryptedApiSecret = "fake-api-secret",
                IsActive = true
            });
        });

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
