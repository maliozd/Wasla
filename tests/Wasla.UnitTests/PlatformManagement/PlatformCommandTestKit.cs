using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Plans;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.PlatformManagement;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Platform;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// Fakes for the platform command tests (WAS-269). The provider clients stand in for the C2 contracts
/// (<see cref="IPlatformStoreClient"/>, <see cref="IPlatformMenuClient"/>): they keep each store's branch and product
/// state, count every request that would reach the provider, and answer as a test scripts them. No real provider and
/// no Stage API is ever called.
/// </summary>
internal static class PlatformCommandTestKit
{
    public static readonly DateTime Start = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

    public static PlatformCallResult Ok => PlatformCallResult.Success(200);
    public static PlatformCallResult TimedOut => PlatformCallResult.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.Timeout);
    public static PlatformCallResult ServerError => PlatformCallResult.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.Status, 503);
    public static PlatformCallResult Dropped => PlatformCallResult.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.ConnectionFailed);
    public static PlatformCallResult Conflict => PlatformCallResult.Failed(PlatformCallOutcome.Conflict, PlatformCallFailure.Status, 409);
    public static PlatformCallResult Throttled => PlatformCallResult.Failed(PlatformCallOutcome.Throttled, PlatformCallFailure.Status, 429);
    public static PlatformCallResult Unauthorized => PlatformCallResult.Failed(PlatformCallOutcome.AuthFailed, PlatformCallFailure.Status, 401);
    public static PlatformCallResult Forbidden => PlatformCallResult.Failed(PlatformCallOutcome.AuthFailed, PlatformCallFailure.Status, 403);
    public static PlatformCallResult PlainTextNotFound => PlatformCallResult.Failed(PlatformCallOutcome.NotSupported, PlatformCallFailure.Status, 404);
    public static PlatformCallResult BadRequest => PlatformCallResult.Failed(PlatformCallOutcome.Rejected, PlatformCallFailure.Status, 400);
    public static PlatformCallResult StoreNotFound => PlatformCallResult.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.StoreNotFound);

    public static PlatformConnection Connection(
        FoodPlatform platform = FoodPlatform.TrendyolYemek,
        string storeId = "STORE-1",
        string? supplierId = "SUPPLIER-1",
        bool isActive = true) => new()
    {
        Platform = platform,
        StoreId = storeId,
        SupplierId = supplierId,
        ExecutorEmail = "executor@restaurant.test",
        EncryptedApiKey = "fake-api-key",
        EncryptedApiSecret = "fake-api-secret",
        IsActive = isActive,
        // Order sync state the commands must never touch.
        ConsecutiveFailures = 3,
        CircuitOpenUntil = Start.AddMinutes(-30),
        LastSyncAttempt = Start.AddMinutes(-1),
        LastSuccessfulSync = Start.AddMinutes(-2),
        SyncIntervalSeconds = 30,
        CreatedAt = Start.AddDays(-1),
        UpdatedAt = Start.AddDays(-1)
    };

    /// <summary>
    /// The real tenant check over a fake registry: <paramref name="ordersTenants"/> are the active Orders tenants. The
    /// Worker's tenant list is <paramref name="listed"/> when given, otherwise the same tenants, so a test can list a
    /// tenant that has left Orders by the time it is checked. Every tenant has Pro unless <paramref name="packages"/> says otherwise.
    /// </summary>
    public static IPlatformManagementGate Gate(IEnumerable<Guid> ordersTenants, IEnumerable<Guid>? listed = null, IPackageGate? packages = null)
    {
        var orders = ordersTenants.ToList();
        return new PlatformManagementGate(new FakeProducts(orders, listed?.ToList() ?? orders), packages ?? new Plans.FixedPackageGate());
    }

    public static PlatformCommandService NewService(
        ITenantDbContextFactory databases,
        IPlatformManagementGate gate,
        TimeProvider clock,
        IEnumerable<IPlatformStoreClient> stores,
        IEnumerable<IPlatformMenuClient> menus) =>
        new(gate, databases, stores, menus, new PassthroughSecrets(), clock, NullLogger<PlatformCommandService>.Instance);

    public static PlatformCommandTakeover NewTakeover(ITenantDbContextFactory databases, TimeProvider clock) =>
        new(databases, clock, NullLogger<PlatformCommandTakeover>.Instance);

    private sealed class FakeProducts(IReadOnlyList<Guid> ordersTenants, IReadOnlyList<Guid> listed) : ITenantProductReader
    {
        private readonly HashSet<Guid> _orders = [.. ordersTenants];

        public Task<bool> IsOrdersTenantAsync(Guid tenantId, CancellationToken ct) => Task.FromResult(_orders.Contains(tenantId));

        public Task<bool> IsActiveOrdersTenantAsync(Guid tenantId, CancellationToken ct) => Task.FromResult(_orders.Contains(tenantId));

        public Task<IReadOnlyList<Guid>> ListActiveOrdersTenantIdsAsync(CancellationToken ct) => Task.FromResult(listed);
    }
}

/// <summary>
/// One in-memory SQLite tenant database per tenant (shared cache, kept alive by one open connection), opened through the
/// same <see cref="ITenantDbContextFactory"/> seam the application uses. Every <see cref="CreateAsync"/> opens its own
/// connection, as separate requests would. It records which tenants were opened, so a test can prove nothing was.
/// </summary>
internal sealed class InMemoryTenantDatabases : ITenantDbContextFactory, IDisposable
{
    private readonly string _name = Guid.NewGuid().ToString("N");
    private readonly ConcurrentDictionary<Guid, SqliteConnection> _keepAlive = new();
    private readonly ConcurrentDictionary<Guid, IInterceptor> _interceptors = new();
    private readonly ConcurrentQueue<Guid> _opened = new();

    public IReadOnlyList<Guid> Opened => [.. _opened];

    public string ConnectionStringFor(Guid tenantId) => $"Data Source=wasla-platform-{_name}-{tenantId:N};Mode=Memory;Cache=Shared";

    public void CreateTenantDatabase(Guid tenantId)
    {
        var keepAlive = new SqliteConnection(ConnectionStringFor(tenantId));
        keepAlive.Open();
        _keepAlive[tenantId] = keepAlive;
        using var schema = new SqliteSchemaTenantDbContext(Options(tenantId, interceptor: null));
        schema.Database.EnsureCreated();
    }

    public void Seed(Guid tenantId, Action<TenantDbContext> seed)
    {
        using var db = new TenantDbContext(Options(tenantId, interceptor: null));
        seed(db);
        db.SaveChanges();
    }

    /// <summary>Every later <see cref="CreateAsync"/> context of the tenant gets <paramref name="interceptor"/>.</summary>
    public void Intercept(Guid tenantId, IInterceptor interceptor) => _interceptors[tenantId] = interceptor;

    public TenantDbContext Open(Guid tenantId) => new(Options(tenantId, interceptor: null));

    public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct)
    {
        _opened.Enqueue(tenantId);
        return Task.FromResult(new TenantDbContext(Options(tenantId, _interceptors.GetValueOrDefault(tenantId))));
    }

    public void Dispose()
    {
        foreach (var connection in _keepAlive.Values)
            connection.Dispose();
    }

    private DbContextOptions<TenantDbContext> Options(Guid tenantId, IInterceptor? interceptor)
    {
        var builder = new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(ConnectionStringFor(tenantId));
        if (interceptor is not null)
            builder.AddInterceptors(interceptor);
        return builder.Options;
    }
}

/// <summary>A clock the test moves by hand.</summary>
internal sealed class ManualClock : TimeProvider
{
    private readonly object _gate = new();
    private DateTimeOffset _now = new(PlatformCommandTestKit.Start);

    public DateTime UtcNow
    {
        get { lock (_gate) return _now.UtcDateTime; }
        set { lock (_gate) _now = new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)); }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
            return _now;
    }

    public void Advance(TimeSpan by)
    {
        lock (_gate)
            _now += by;
    }
}

/// <summary>One request that would reach the provider.</summary>
internal sealed record ProviderCall(string Kind, Guid ConnectionId, string StoreId, string? Target, string? Status, bool TokenCanBeCancelled);

/// <summary>
/// Scripted branch calls. Without a script a write applies the status and answers 2xx, and a read shows the store's
/// current status (open until written).
/// </summary>
internal sealed class ScriptedStoreClient(ProviderPlatform platform = ProviderPlatform.TrendyolYemek) : IPlatformStoreClient
{
    private readonly ConcurrentQueue<ProviderCall> _calls = new();

    public ProviderPlatform Platform { get; } = platform;

    public ConcurrentDictionary<string, PlatformBranchStatus> Branches { get; } = new(StringComparer.Ordinal);

    /// <summary>Answers a write; it decides itself whether to apply it (<see cref="Apply"/>).</summary>
    public Func<ProviderConnectionContext, PlatformBranchStatus, Task<PlatformCallResult>>? OnWrite { get; set; }

    /// <summary>Answers a read; null shows the store's current status.</summary>
    public Func<ProviderConnectionContext, Task<PlatformCallResult<PlatformBranch>>>? OnRead { get; set; }

    public IReadOnlyList<ProviderCall> Calls => [.. _calls];

    public int Writes => Calls.Count(c => c.Kind == "branch-write");

    public int Reads => Calls.Count(c => c.Kind == "branch-read");

    public void Apply(ProviderConnectionContext connection, PlatformBranchStatus status) => Branches[connection.StoreId] = status;

    public PlatformBranch Current(ProviderConnectionContext connection) =>
        new(connection.StoreId, "Branch", Branches.GetValueOrDefault(connection.StoreId, PlatformBranchStatus.Open), null);

    public Task<PlatformCallResult<PlatformBranch>> ReadBranchAsync(ProviderConnectionContext connection, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _calls.Enqueue(new ProviderCall("branch-read", connection.ConnectionId, connection.StoreId, null, null, ct.CanBeCanceled));
        return OnRead is null
            ? Task.FromResult(PlatformCallResult<PlatformBranch>.Success(Current(connection)))
            : OnRead(connection);
    }

    public Task<PlatformCallResult> SetBranchStatusAsync(ProviderConnectionContext connection, PlatformBranchStatus status, CancellationToken ct)
    {
        _calls.Enqueue(new ProviderCall("branch-write", connection.ConnectionId, connection.StoreId, null, status.ToString(), ct.CanBeCanceled));
        if (OnWrite is not null)
            return OnWrite(connection, status);

        Apply(connection, status);
        return Task.FromResult(PlatformCommandTestKit.Ok);
    }
}

/// <summary>
/// Scripted menu calls. Each store has its own products (<see cref="AddProduct"/>). Without a script a write applies
/// the status to a known product and answers 2xx, an unknown product id is rejected (400), and a read shows the store's
/// products.
/// </summary>
internal sealed class ScriptedMenuClient(ProviderPlatform platform = ProviderPlatform.TrendyolYemek) : IPlatformMenuClient
{
    private readonly ConcurrentQueue<ProviderCall> _calls = new();
    private readonly ConcurrentDictionary<(string Store, string Product), PlatformSaleStatus> _products = new();

    public ProviderPlatform Platform { get; } = platform;

    public Func<ProviderConnectionContext, string, PlatformSaleStatus, Task<PlatformCallResult>>? OnWrite { get; set; }

    public Func<ProviderConnectionContext, Task<PlatformCallResult<PlatformMenu>>>? OnRead { get; set; }

    public IReadOnlyList<ProviderCall> Calls => [.. _calls];

    public int Writes => Calls.Count(c => c.Kind == "product-write");

    public int Reads => Calls.Count(c => c.Kind == "menu-read");

    public void AddProduct(string storeId, string productId, PlatformSaleStatus status) => _products[(storeId, productId)] = status;

    public bool Apply(ProviderConnectionContext connection, string productId, PlatformSaleStatus status)
    {
        if (!_products.ContainsKey((connection.StoreId, productId)))
            return false;
        _products[(connection.StoreId, productId)] = status;
        return true;
    }

    public PlatformMenu Current(ProviderConnectionContext connection) => new(
        [],
        _products
            .Where(p => p.Key.Store == connection.StoreId)
            .OrderBy(p => p.Key.Product, StringComparer.Ordinal)
            .Select(p => new PlatformMenuProduct(p.Key.Product, p.Key.Product, p.Value, [], []))
            .ToList(),
        [],
        []);

    public Task<PlatformCallResult<PlatformMenu>> ReadMenuAsync(ProviderConnectionContext connection, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _calls.Enqueue(new ProviderCall("menu-read", connection.ConnectionId, connection.StoreId, null, null, ct.CanBeCanceled));
        return OnRead is null
            ? Task.FromResult(PlatformCallResult<PlatformMenu>.Success(Current(connection)))
            : OnRead(connection);
    }

    public Task<PlatformCallResult> SetProductSaleStatusAsync(
        ProviderConnectionContext connection,
        string productId,
        PlatformSaleStatus status,
        CancellationToken ct)
    {
        _calls.Enqueue(new ProviderCall("product-write", connection.ConnectionId, connection.StoreId, productId, status.ToString(), ct.CanBeCanceled));
        if (OnWrite is not null)
            return OnWrite(connection, productId, status);

        return Task.FromResult(Apply(connection, productId, status) ? PlatformCommandTestKit.Ok : PlatformCommandTestKit.BadRequest);
    }
}
