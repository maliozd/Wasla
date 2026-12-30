using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Platform;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Infrastructure.Sync;
using Wasla.UnitTests.Platform;

namespace Wasla.UnitTests.Diagnostics;

public sealed class OrderSyncCancellationTests : IDisposable
{
    private readonly SqliteTenantFactory _db = new();
    private readonly Guid _tenantId = Guid.NewGuid();

    [Fact]
    public async Task HostCancellation_IsNotStoredAsSyncFailure()
    {
        await SeedAsync();
        using var cts = new CancellationTokenSource();
        var sync = CreateSync(new ThrowingClient(() =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sync.SyncTenantWithResultAsync(_tenantId, cts.Token));

        var ct = TestContext.Current.CancellationToken;
        await using var db = await _db.CreateAsync(_tenantId, ct);
        Assert.Empty(await db.SyncLogs.ToListAsync(ct));
        Assert.Empty(await db.IntegrationErrors.ToListAsync(ct));
    }

    [Fact]
    public async Task HttpTimeout_IsStillStoredAsSyncFailure()
    {
        await SeedAsync();
        var sync = CreateSync(new ThrowingClient(() =>
            throw new TaskCanceledException("HttpClient.Timeout elapsed.")));

        var result = await sync.SyncTenantWithResultAsync(_tenantId, CancellationToken.None);

        Assert.Equal(1, result.FailedConnections);
        var ct = TestContext.Current.CancellationToken;
        await using var db = await _db.CreateAsync(_tenantId, ct);
        var log = await db.SyncLogs.SingleAsync(ct);
        var error = await db.IntegrationErrors.SingleAsync(ct);
        Assert.Equal(SyncStatus.Failed, log.Status);
        Assert.Equal(log.ErrorMessage, error.ErrorMessage);
        Assert.Contains("Timeout", error.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose() => _db.Dispose();

    private OrderSyncService CreateSync(IFoodPlatformClient client) =>
        new(
            _db,
            [client],
            new PassthroughSecrets(),
            new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            new NoAutoApprove(),
            new NoReceipts(),
            NullTenantChangeNotifier.Instance,
            NullLogger<OrderSyncService>.Instance);

    private async Task SeedAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await _db.CreateAsync(_tenantId, ct);
        db.PlatformConnections.Add(new PlatformConnection
        {
            Platform = FoodPlatform.TrendyolYemek,
            StoreId = "store-1",
            EncryptedApiKey = "encrypted",
            EncryptedApiSecret = "encrypted",
            IsActive = true,
            SyncIntervalSeconds = 0
        });
        db.TenantOperationalSettings.Add(new TenantOperationalSettings
        {
            Id = Guid.Parse("00000000-0000-0000-0000-000000000001")
        });
        await db.SaveChangesAsync(ct);
    }

    private sealed class ThrowingClient(Action throwNow) : IFoodPlatformClient
    {
        public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;
        public TimeSpan? MaxFetchWindow => null;

        public Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(ProviderConnectionContext connection, OrderFetchWindow window, CancellationToken ct)
        {
            throwNow();
            return Task.FromResult<IReadOnlyCollection<ExternalOrderDto>>([]);
        }

        public Task AcceptOrderAsync(ProviderConnectionContext connection, string externalOrderId, int preparationMinutes, CancellationToken ct) =>
            Task.CompletedTask;

        public Task MarkInvoicedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) =>
            Task.CompletedTask;

        public Task MarkShippedAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) =>
            Task.CompletedTask;

        public Task MarkDeliveredAsync(ProviderConnectionContext connection, string externalOrderId, CancellationToken ct) =>
            Task.CompletedTask;

        public Task RejectOrderAsync(ProviderConnectionContext connection, ProviderOrderReference order, int? reasonId, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class NoAutoApprove : IOrderAutoApproveService
    {
        public Task ProcessNewlyInsertedOrderAsync(Guid tenantId, Guid orderId, OrderStatus insertedStatus, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class NoReceipts : IOrderReceiptCreationService
    {
        public Task TryCreateOnOrderAcceptedAsync(Guid tenantId, Guid orderId, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class SqliteTenantFactory : ITenantDbContextFactory, IDisposable
    {
        private readonly Dictionary<Guid, SqliteConnection> _connections = new();

        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct)
        {
            if (!_connections.TryGetValue(tenantId, out var connection))
            {
                connection = new SqliteConnection("DataSource=:memory:");
                connection.Open();
                _connections[tenantId] = connection;
                using var setup = new TestTenantDbContext(Options(connection));
                setup.Database.EnsureCreated();
            }

            return Task.FromResult<TenantDbContext>(new TestTenantDbContext(Options(connection)));
        }

        public void Dispose()
        {
            foreach (var connection in _connections.Values)
                connection.Dispose();
        }

        private static DbContextOptions<TenantDbContext> Options(SqliteConnection connection) =>
            new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(connection).Options;
    }

    private sealed class TestTenantDbContext : TenantDbContext
    {
        public TestTenantDbContext(DbContextOptions<TenantDbContext> options) : base(options)
        {
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            // Its key is no "Id" convention, and every new order takes a number from it (WAS-358).
            modelBuilder.ApplyConfiguration(new Wasla.Infrastructure.Persistence.Tenant.Configurations.OrderNumberCounterConfiguration());
            modelBuilder.ApplyConfiguration(new Wasla.Infrastructure.Persistence.Tenant.Configurations.OrderPreviousPackageConfiguration());
            modelBuilder.Entity<TenantOperationalSettings>(builder =>
            {
                builder.ToTable("TenantOperationalSettings");
                builder.HasKey(x => x.Id);
            });
            modelBuilder.Entity<PlatformConnection>(builder =>
            {
                builder.ToTable("PlatformConnections");
                builder.HasKey(x => x.Id);
            });
            modelBuilder.Entity<SyncLog>(builder =>
            {
                builder.ToTable("SyncLogs");
                builder.HasKey(x => x.Id);
            });
            modelBuilder.Entity<IntegrationError>(builder =>
            {
                builder.ToTable("IntegrationErrors");
                builder.HasKey(x => x.Id);
            });
        }
    }
}
