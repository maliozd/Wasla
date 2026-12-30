using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Security;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Refunds;
using Wasla.Infrastructure.Services;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Refunds;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Setup;
using CentralTenant = Wasla.Domain.Entities.Central.Tenant;

namespace Wasla.UnitTests.Refunds;

/// <summary>
/// Restaurants in SQLite files with the production model and a platform that answers what a test says (WAS-379). SQLite does
/// not show SQL Server's locks or collation. Every name, number and text is invented.
/// </summary>
internal sealed class OrderRefundTestKit : IDisposable
{
    public const string Store = "900002";

    private readonly SqliteConnection _central = new("Data Source=:memory:");

    public OrderRefundTestKit()
    {
        _central.Open();
        using var central = Central();
        central.Database.EnsureCreated();
    }

    public OperationalModeTestDatabases Databases { get; } = new();
    public OperationalModeTestClock Clock { get; } = new();
    public FakePlatform Platform { get; } = new();
    public DateTime Now => Clock.UtcNow;

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        Databases.Dispose();
        _central.Dispose();
    }

    public async Task<Guid> AddTenantAsync(
        string slug = "first",
        FoodPlatform platform = FoodPlatform.TrendyolYemek,
        bool isActive = true,
        TenantProduct product = TenantProduct.Orders,
        bool connectionIsActive = true)
    {
        var id = Guid.NewGuid();
        await using (var central = Central())
        {
            central.Tenants.Add(new CentralTenant
            {
                Id = id, Name = "Örnek " + slug, Slug = slug, PrimaryDomain = slug + ".app.wasla.local",
                DatabaseName = "Wasla_test_" + slug, EncryptedConnectionString = "unused", IsActive = isActive, Product = product
            });
            await central.SaveChangesAsync(Ct);
        }

        await using var db = await Databases.CreateAsync(id, Ct);
        db.PlatformConnections.Add(new PlatformConnection
        {
            Platform = platform, StoreId = Store, SupplierId = "900001", ExecutorEmail = "executor@example.invalid",
            EncryptedApiKey = "key", EncryptedApiSecret = "secret", IsActive = connectionIsActive
        });
        await db.SaveChangesAsync(Ct);
        return id;
    }

    public async Task<Guid> AddOrderAsync(
        Guid tenant,
        string package = "package-1",
        string number = "98765001",
        DateTime? customerDataRemovedAt = null,
        string payload = """{"lines":[{"name":"Künefe","items":[{"lineItemId":1}]},{"name":"Ayran","items":[{"lineItemId":2},{"lineItemId":3}]}]}""")
    {
        await using var db = await Databases.CreateAsync(tenant, Ct);
        var order = new Order
        {
            Platform = FoodPlatform.TrendyolYemek, ExternalOrderId = package, ExternalOrderCode = number, IdempotencyKey = "key-" + package, ShortOrderCode = "4D1",
            WaslaOrderNumber = 100 + await db.Orders.CountAsync(Ct), WaslaOrderNumberSequence = 0, InternalStatus = OrderStatus.Delivered, PlatformStatus = "Delivered",
            CustomerName = "Örnek Müşteri", TotalAmount = 190m, CreatedAtPlatform = Now.AddHours(-1), ReceivedAt = Now.AddHours(-1), DeliveredAt = Now.AddMinutes(-20),
            CustomerDataRemovedAt = customerDataRemovedAt, RawPayloadJson = payload,
            Items = [new OrderItem { ProductName = "Künefe", Quantity = 1, UnitPrice = 120m, TotalPrice = 120m }, new OrderItem { ProductName = "Ayran", Quantity = 2, UnitPrice = 35m, TotalPrice = 70m, Sequence = 1 }]
        };
        db.Orders.Add(order);
        await db.SaveChangesAsync(Ct);
        return order.Id;
    }

    public PlatformRefundRequest Request(string id = "request-1", string? package = "package-1", string? number = "98765001", string? store = Store, params PlatformRefundItem[] items) =>
        new(id, items.Length > 0 ? items : [Piece()])
        {
            ExternalOrderId = package, OrderNumber = number, StoreId = store, OpenedAtUtc = Now.AddMinutes(-10),
            TotalAmount = 120m, Settlement = PlatformRefundSettlement.Money
        };

    public static PlatformRefundItem Piece(string id = "piece-1", PlatformRefundItemState state = PlatformRefundItemState.WaitingForRestaurant, string line = "1") => new(id, state)
    {
        PlatformState = state.ToString(), LineItemId = line, Amount = 120m, ReasonCode = 4005, ReasonText = "Eksik ürün",
        CustomerNote = "Paketten çıkmadı.", PhotoUrls = ["https://photos.example.invalid/1.jpeg"]
    };

    public OrderRefundRound Round() =>
        new(Databases, [Platform], new OrderRefundRecorder(), new PlainSecrets(), Clock, NullLogger<OrderRefundRound>.Instance);

    public OrderRefundReader Reader() => new(Databases, Clock, NullLogger<OrderRefundReader>.Instance);

    public OrderRefundWorker Worker(bool enabled = true, ILogger<OrderRefundWorker>? log = null)
    {
        var services = new ServiceCollection()
            .AddScoped(_ => Central())
            .AddScoped(_ => Round())
            .BuildServiceProvider();
        return new OrderRefundWorker(services.GetRequiredService<IServiceScopeFactory>(), Options.Create(new OrderRefundOptions { Enabled = enabled }), Clock, log ?? NullLogger<OrderRefundWorker>.Instance);
    }

    public Task RunAsync(Guid tenant, OrderRefundSchedule? schedule = null) => Round().RunAsync(tenant, schedule ?? new OrderRefundSchedule(), Ct);

    public async Task<List<OrderRefundRequest>> StoredAsync(Guid tenant)
    {
        await using var db = await Databases.CreateAsync(tenant, Ct);
        return await db.OrderRefundRequests.AsNoTracking().Include(r => r.Items.OrderBy(i => i.ExternalItemId)).OrderBy(r => r.ExternalRequestId).ToListAsync(Ct);
    }

    public CentralDbContext Central() => new(new DbContextOptionsBuilder<CentralDbContext>().UseSqlite(_central).Options);

    /// <summary>The platform as the tests script it. Every read is written down.</summary>
    internal sealed class FakePlatform : IPlatformRefundClient
    {
        private readonly object _gate = new();
        private readonly List<string> _reads = [];

        public Func<ProviderConnectionContext, PlatformRefundQuery, PlatformCallResult<PlatformRefundRequests>> Answer { get; set; } = (_, _) => Of();

        public IReadOnlyList<string> Reads
        {
            get { lock (_gate) return [.. _reads]; }
        }

        ProviderPlatform IPlatformRefundClient.Platform => ProviderPlatform.TrendyolYemek;

        public static PlatformCallResult<PlatformRefundRequests> Of(params PlatformRefundRequest[] requests) =>
            PlatformCallResult<PlatformRefundRequests>.Success(new PlatformRefundRequests(requests));

        public Task<PlatformCallResult<PlatformRefundRequests>> ReadAsync(ProviderConnectionContext connection, PlatformRefundQuery query, CancellationToken ct)
        {
            lock (_gate)
                _reads.Add(query.OnlyWaiting ? "waiting" : query.OrderNumber is { } number ? "order " + number : "since " + query.SinceUtc!.Value.ToString("O"));
            return Task.FromResult(Answer(connection, query));
        }

        public IReadOnlyDictionary<string, string> ProductNames(string storedOrderJson) =>
            new Wasla.Integrations.Platform.TrendyolGo.TrendyolGoRefundClient(null!, NullLogger<Wasla.Integrations.Platform.TrendyolGo.TrendyolGoRefundClient>.Instance).ProductNames(storedOrderJson);
    }

    private sealed class PlainSecrets : ISecretManager
    {
        public Task<(string EncryptedBase64, int KeyVersion)> EncryptAsync(string plaintext, CancellationToken ct) => Task.FromResult((plaintext, 1));

        public Task<string> DecryptAsync(string encryptedBase64, int keyVersion, CancellationToken ct) => Task.FromResult(encryptedBase64);
    }
}
