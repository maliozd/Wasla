using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Orders.Services;
using Wasla.Application.Abstractions.Platform;
using Wasla.Integrations.Platform;
using Wasla.Application.Abstractions.Printing;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Infrastructure.Printing;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.UnitTests.Platform;
using Wasla.Infrastructure.Platform;

namespace Wasla.UnitTests.Orders;

public sealed class OrderSyncPrintJobCreationTests : IDisposable
{
    private readonly MultiTenantSqliteFactory _dbFactory = new();
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _otherTenantId = Guid.NewGuid();

    [Fact]
    public async Task ProviderAcceptedOrder_CreatesOnePendingPrintJob()
    {
        await SeedTenantAsync(_tenantId, autoPrintOnAccepted: true);
        var client = new FakeFoodPlatformClient(FoodPlatform.TrendyolYemek, AcceptedOrder("provider-accepted-1"));
        var sync = CreateSyncService(client);

        await sync.SyncTenantAsync(_tenantId, TestContext.Current.CancellationToken);

        await using var db = await _dbFactory.CreateAsync(_tenantId, TestContext.Current.CancellationToken);
        var job = await db.PrintJobs.Include(j => j.Order).SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(PrintJobStatus.Pending, job.Status);
        Assert.Equal(PrintJobType.Receipt, job.Type);
        Assert.Equal(OrderStatus.Preparing, job.Order!.InternalStatus);
    }

    [Fact]
    public async Task OrderNote_IsPersistedSeparatelyFromItemNotes()
    {
        await SeedTenantAsync(_tenantId, autoPrintOnAccepted: false);
        var noted = NotedOrder("note-order-1", "  Zili çalmayın, arayın.  ", "No onions");
        var blank = NotedOrder("note-order-2", "   ", "Extra sauce");
        var client = new FakeFoodPlatformClient(FoodPlatform.TrendyolYemek, noted, blank);
        var sync = CreateSyncService(client);

        await sync.SyncTenantAsync(_tenantId, TestContext.Current.CancellationToken);

        await using var db = await _dbFactory.CreateAsync(_tenantId, TestContext.Current.CancellationToken);
        var orders = await db.Orders.Include(o => o.Items).ToListAsync(TestContext.Current.CancellationToken);
        var withNote = Assert.Single(orders, o => o.ExternalOrderId == "note-order-1");
        Assert.Equal("Zili çalmayın, arayın.", withNote.CustomerNote);
        Assert.Equal("No onions", Assert.Single(withNote.Items).Notes);
        var withoutNote = Assert.Single(orders, o => o.ExternalOrderId == "note-order-2");
        Assert.Null(withoutNote.CustomerNote);
        Assert.Equal("Extra sauce", Assert.Single(withoutNote.Items).Notes);
    }

    [Fact]
    public async Task ProviderNewOrder_DoesNotCreatePrintJob()
    {
        await SeedTenantAsync(_tenantId, autoPrintOnAccepted: true);
        var client = new FakeFoodPlatformClient(FoodPlatform.TrendyolYemek, NewOrder("provider-new-1"));
        var sync = CreateSyncService(client);

        await sync.SyncTenantAsync(_tenantId, TestContext.Current.CancellationToken);

        await using var db = await _dbFactory.CreateAsync(_tenantId, TestContext.Current.CancellationToken);
        Assert.Empty(await db.PrintJobs.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RepeatedAcceptedProviderEvent_CreatesOnlyOnePrintJob()
    {
        await SeedTenantAsync(_tenantId, autoPrintOnAccepted: true);
        var client = new FakeFoodPlatformClient(FoodPlatform.TrendyolYemek, AcceptedOrder("provider-repeat-1"));
        var sync = CreateSyncService(client);

        await sync.SyncTenantAsync(_tenantId, TestContext.Current.CancellationToken);
        await sync.SyncTenantAsync(_tenantId, TestContext.Current.CancellationToken);

        await using var db = await _dbFactory.CreateAsync(_tenantId, TestContext.Current.CancellationToken);
        Assert.Equal(1, await db.PrintJobs.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReceiptTimingManual_DoesNotCreatePrintJob()
    {
        await SeedTenantAsync(_tenantId, autoPrintOnAccepted: false);
        var client = new FakeFoodPlatformClient(FoodPlatform.TrendyolYemek, AcceptedOrder("provider-manual-1"));
        var sync = CreateSyncService(client);

        await sync.SyncTenantAsync(_tenantId, TestContext.Current.CancellationToken);

        await using var db = await _dbFactory.CreateAsync(_tenantId, TestContext.Current.CancellationToken);
        Assert.Empty(await db.PrintJobs.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PrintJobIsStoredOnlyInCorrectTenantDatabase()
    {
        await SeedTenantAsync(_tenantId, autoPrintOnAccepted: true);
        await SeedTenantAsync(_otherTenantId, autoPrintOnAccepted: true);
        var client = new FakeFoodPlatformClient(FoodPlatform.TrendyolYemek, AcceptedOrder("provider-tenant-1"));
        var sync = CreateSyncService(client);

        await sync.SyncTenantAsync(_tenantId, TestContext.Current.CancellationToken);

        await using var tenantDb = await _dbFactory.CreateAsync(_tenantId, TestContext.Current.CancellationToken);
        await using var otherDb = await _dbFactory.CreateAsync(_otherTenantId, TestContext.Current.CancellationToken);
        Assert.Equal(1, await tenantDb.PrintJobs.CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await otherDb.PrintJobs.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExistingOrderUpdatedToAccepted_CreatesPendingPrintJob()
    {
        await SeedTenantAsync(_tenantId, autoPrintOnAccepted: true);
        var client = new FakeFoodPlatformClient(FoodPlatform.TrendyolYemek, NewOrder("provider-update-1"));
        var sync = CreateSyncService(client);
        await sync.SyncTenantAsync(_tenantId, TestContext.Current.CancellationToken);

        client.ReplaceOrders(AcceptedOrder("provider-update-1"));
        await sync.SyncTenantAsync(_tenantId, TestContext.Current.CancellationToken);

        await using var db = await _dbFactory.CreateAsync(_tenantId, TestContext.Current.CancellationToken);
        var job = await db.PrintJobs.Include(j => j.Order).SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(PrintJobStatus.Pending, job.Status);
        Assert.Equal(OrderStatus.Preparing, job.Order!.InternalStatus);
    }

    [Fact]
    public async Task PollingQueryCanSeeCreatedPendingPrintJob()
    {
        await SeedTenantAsync(_tenantId, autoPrintOnAccepted: true);
        var client = new FakeFoodPlatformClient(FoodPlatform.TrendyolYemek, AcceptedOrder("provider-poll-1"));
        var sync = CreateSyncService(client);
        await sync.SyncTenantAsync(_tenantId, TestContext.Current.CancellationToken);
        var polling = new PrintBridgeJobService(_dbFactory, NullTenantChangeNotifier.Instance, NullLogger<PrintBridgeJobService>.Instance);

        var jobs = await polling.GetPendingJobsAsync(_tenantId, max: 10, TestContext.Current.CancellationToken);

        var job = Assert.Single(jobs);
        Assert.Equal("Receipt", job.Type);
        Assert.Contains("provider-poll-1", job.PayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MarkPrintingStoresReadableNameAndStableInstallationOwner()
    {
        await SeedTenantAsync(_tenantId, autoPrintOnAccepted: true);
        var client = new FakeFoodPlatformClient(FoodPlatform.TrendyolYemek, AcceptedOrder("provider-claim-1"));
        var sync = CreateSyncService(client);
        await sync.SyncTenantAsync(_tenantId, TestContext.Current.CancellationToken);
        await using var beforeDb = await _dbFactory.CreateAsync(_tenantId, TestContext.Current.CancellationToken);
        var pendingJobId = await beforeDb.PrintJobs
            .Select(j => j.Id)
            .SingleAsync(TestContext.Current.CancellationToken);
        var installationId = Guid.NewGuid();
        var polling = new PrintBridgeJobService(_dbFactory, NullTenantChangeNotifier.Instance, NullLogger<PrintBridgeJobService>.Instance);

        var result = await polling.TryMarkPrintingAsync(
            _tenantId,
            pendingJobId,
            "Kitchen POS",
            installationId,
            TestContext.Current.CancellationToken);

        await using var afterDb = await _dbFactory.CreateAsync(_tenantId, TestContext.Current.CancellationToken);
        var job = await afterDb.PrintJobs.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(PrintJobClaimResult.Claimed, result.Result);
        Assert.Equal(PrintJobStatus.Printing, job.Status);
        Assert.Equal("Kitchen POS", job.LockedBy);
        Assert.Equal(installationId, job.LockedByInstallationId);
    }

    /// <summary>
    /// WAS-341, through the real sync: the receipt waits (no Print Bridge running) while the provider cancels the order or
    /// reports it delivered. When Print Bridge comes back and asks for it, the claim is skipped and the receipt is
    /// cancelled, not printed.
    /// </summary>
    [Theory]
    [InlineData("Cancelled", OrderStatus.Cancelled)]
    [InlineData("Delivered", OrderStatus.Delivered)]
    public async Task AProviderEndWhileTheReceiptWaits_StopsTheReceipt(string providerStatus, OrderStatus expected)
    {
        await SeedTenantAsync(_tenantId, autoPrintOnAccepted: true);
        var client = new FakeFoodPlatformClient(FoodPlatform.TrendyolYemek, AcceptedOrder("provider-cancel-1"));
        var sync = CreateSyncService(client);
        await sync.SyncTenantAsync(_tenantId, TestContext.Current.CancellationToken);

        client.ReplaceOrders(Order("provider-cancel-1", providerStatus));
        await sync.SyncTenantAsync(_tenantId, TestContext.Current.CancellationToken);

        Guid jobId;
        await using (var beforeDb = await _dbFactory.CreateAsync(_tenantId, TestContext.Current.CancellationToken))
        {
            var waiting = await beforeDb.PrintJobs.Include(j => j.Order).SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal(expected, waiting.Order!.InternalStatus);
            Assert.Equal(PrintJobStatus.Pending, waiting.Status);
            jobId = waiting.Id;
        }

        var polling = new PrintBridgeJobService(_dbFactory, NullTenantChangeNotifier.Instance, NullLogger<PrintBridgeJobService>.Instance);
        var result = await polling.TryMarkPrintingAsync(_tenantId, jobId, "Kitchen POS", Guid.NewGuid(), TestContext.Current.CancellationToken);

        Assert.Equal(new PrintJobClaimResponse(PrintJobClaimResult.Skipped, "PrintBridge.JobOrderEnded"), result);
        await using var afterDb = await _dbFactory.CreateAsync(_tenantId, TestContext.Current.CancellationToken);
        var job = await afterDb.PrintJobs.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(PrintJobStatus.Cancelled, job.Status);
        Assert.Null(job.LockedBy);
    }

    private OrderSyncService CreateSyncService(FakeFoodPlatformClient client)
    {
        var receiptJobs = new ReceiptPrintJobService(
            _dbFactory,
            DefaultReceiptTemplateSettingsService.Instance,
            NullTenantChangeNotifier.Instance,
            NullLogger<ReceiptPrintJobService>.Instance);

        var receiptCreation = new TestOrderReceiptCreationService(_dbFactory, receiptJobs);

        return new OrderSyncService(
            _dbFactory,
            new IFoodPlatformClient[] { client },
            new PassthroughSecrets(),
            new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            NoAutoApproveService.Instance,
            receiptCreation,
            NullTenantChangeNotifier.Instance,
            NullLogger<OrderSyncService>.Instance);
    }

    private async Task SeedTenantAsync(Guid tenantId, bool autoPrintOnAccepted)
    {
        await using var db = await _dbFactory.CreateAsync(tenantId, TestContext.Current.CancellationToken);
        db.PlatformConnections.Add(new PlatformConnection
        {
            Id = Guid.NewGuid(),
            Platform = FoodPlatform.TrendyolYemek,
            StoreId = $"store-{tenantId:N}",
            EncryptedApiKey = "encrypted",
            EncryptedApiSecret = "encrypted",
            IsActive = true,
            SyncIntervalSeconds = 0,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        db.TenantOperationalSettings.Add(new TenantOperationalSettings
        {
            Id = Guid.Parse("00000000-0000-0000-0000-000000000001"),
            AutoApproveNewOrders = false,
            AutoPrintReceiptOnAutoApprove = autoPrintOnAccepted,
            ReceiptPrintCopyCount = 1,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static ExternalOrderDto AcceptedOrder(string externalOrderId) =>
        Order(externalOrderId, "Picking");

    private static ExternalOrderDto NewOrder(string externalOrderId) =>
        Order(externalOrderId, "Created");

    private static ExternalOrderDto NotedOrder(string externalOrderId, string? customerNote, string? itemNote)
    {
        var order = Order(externalOrderId, "Created");
        var item = Assert.Single(order.Items) with { Notes = itemNote };
        return order with
        {
            CustomerNote = customerNote,
            Items = new[] { item }
        };
    }

    private static ExternalOrderDto Order(string externalOrderId, string externalStatus)
    {
        var item = new ExternalOrderItemDto(
            ExternalItemId: $"{externalOrderId}-item-1",
            ProductName: "Lahmacun",
            Quantity: 1,
            UnitPrice: 100m,
            TotalPrice: 100m,
            Notes: null,
            Options: Array.Empty<ExternalOrderItemOptionDto>());

        return new ExternalOrderDto(
            Platform: ProviderPlatform.TrendyolYemek,
            ExternalOrderId: externalOrderId,
            ExternalOrderCode: $"TY-{externalOrderId}",
            OrderedAtUtc: DateTime.UtcNow.AddMinutes(-2),
            CustomerName: "Test Customer",
            CustomerPhone: "+905555555555",
            CustomerAddress: "Test Address",
            Subtotal: 100m,
            DeliveryFee: 0m,
            ServiceFee: 0m,
            Total: 100m,
            PaymentMethod: ProviderPaymentMethod.CreditCard,
            PaymentStatus: ProviderPaymentStatus.Paid,
            ExternalStatus: externalStatus,
            RawPayloadJson: $"{{\"externalOrderId\":\"{externalOrderId}\",\"externalStatus\":\"{externalStatus}\"}}",
            Items: new[] { item });
    }

    public void Dispose() => _dbFactory.Dispose();

    private sealed class FakeFoodPlatformClient : IFoodPlatformClient
    {
        private IReadOnlyCollection<ExternalOrderDto> _orders;

        public FakeFoodPlatformClient(FoodPlatform platform, params ExternalOrderDto[] orders)
        {
            Platform = platform.ToProviderPlatform();
            _orders = orders;
        }

        public ProviderPlatform Platform { get; }
        public TimeSpan? MaxFetchWindow => null;

        public Task<IReadOnlyCollection<ExternalOrderDto>> FetchOrdersAsync(
            ProviderConnectionContext connection,
            OrderFetchWindow window,
            CancellationToken ct) =>
            Task.FromResult(_orders);

        public void ReplaceOrders(params ExternalOrderDto[] orders) => _orders = orders;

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

    private sealed class NoAutoApproveService : IOrderAutoApproveService
    {
        public static readonly NoAutoApproveService Instance = new();

        public Task ProcessNewlyInsertedOrderAsync(Guid tenantId, Guid orderId, OrderStatus insertedStatus, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class TestOrderReceiptCreationService : IOrderReceiptCreationService
    {
        private static readonly Guid SettingsId = Guid.Parse("00000000-0000-0000-0000-000000000001");

        private readonly ITenantDbContextFactory _dbFactory;
        private readonly IReceiptPrintJobService _receiptJobs;

        public TestOrderReceiptCreationService(
            ITenantDbContextFactory dbFactory,
            IReceiptPrintJobService receiptJobs)
        {
            _dbFactory = dbFactory;
            _receiptJobs = receiptJobs;
        }

        public async Task TryCreateOnOrderAcceptedAsync(Guid tenantId, Guid orderId, CancellationToken ct)
        {
            await using var db = await _dbFactory.CreateAsync(tenantId, ct);
            var settings = await db.TenantOperationalSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == SettingsId, ct);

            if (!(settings?.AutoPrintReceiptOnAutoApprove ?? false))
                return;

            await _receiptJobs.TryCreateReceiptJobAsync(
                tenantId,
                orderId,
                settings.ReceiptPrintCopyCount,
                tenantDisplayName: "Test Tenant",
                ct);
        }
    }

    private sealed class DefaultReceiptTemplateSettingsService : IReceiptTemplateSettingsService
    {
        public static readonly DefaultReceiptTemplateSettingsService Instance = new();

        public Task<ReceiptTemplateSettings> GetAsync(
            Guid tenantId,
            string? tenantDisplayName,
            string? defaultReceiptLanguage,
            CancellationToken ct) =>
            Task.FromResult(ReceiptTemplateSettings.CreateDefaults(tenantDisplayName, defaultReceiptLanguage));

        public Task<ReceiptTemplateSettings> UpdateAsync(
            Guid tenantId,
            string? tenantDisplayName,
            UpdateReceiptTemplateSettingsCommand command,
            CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class MultiTenantSqliteFactory : ITenantDbContextFactory, IDisposable
    {
        private readonly Dictionary<Guid, SqliteConnection> _connections = new();

        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct)
        {
            if (!_connections.TryGetValue(tenantId, out var connection))
            {
                connection = new SqliteConnection("DataSource=:memory:");
                connection.Open();
                _connections[tenantId] = connection;
                using var setup = new TestTenantDbContext(CreateOptions(connection));
                setup.Database.EnsureCreated();
            }

            return Task.FromResult<TenantDbContext>(new TestTenantDbContext(CreateOptions(connection)));
        }

        public void Dispose()
        {
            foreach (var connection in _connections.Values)
                connection.Dispose();
        }

        private static DbContextOptions<TenantDbContext> CreateOptions(SqliteConnection connection) =>
            new DbContextOptionsBuilder<TenantDbContext>()
                .UseSqlite(connection)
                .Options;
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
                builder.HasIndex(x => x.Platform).IsUnique();
            });

            modelBuilder.Entity<Order>(builder =>
            {
                builder.ToTable("Orders");
                builder.HasKey(x => x.Id);
                builder.HasIndex(x => x.IdempotencyKey).IsUnique();
                builder.Property(x => x.OrderedAt).HasComputedColumnSql(Wasla.Infrastructure.Persistence.Tenant.Configurations.OrderConfiguration.OrderedAtSql, stored: true);
                builder.HasMany(x => x.Items).WithOne(x => x.Order).HasForeignKey(x => x.OrderId);
            });

            modelBuilder.Entity<OrderItem>(builder =>
            {
                builder.ToTable("OrderItems");
                builder.HasKey(x => x.Id);
                builder.HasMany(x => x.Options).WithOne(x => x.OrderItem).HasForeignKey(x => x.OrderItemId);
            });

            modelBuilder.Entity<OrderItemOption>(builder =>
            {
                builder.ToTable("OrderItemOptions");
                builder.HasKey(x => x.Id);
            });

            modelBuilder.Entity<PrintJob>(builder =>
            {
                builder.ToTable("PrintJobs");
                builder.HasKey(x => x.Id);
                builder.HasOne(x => x.Order).WithMany().HasForeignKey(x => x.OrderId);
                builder.HasIndex(x => new { x.OrderId, x.Type });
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
