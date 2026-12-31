using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Orders.Services;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Platform;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.UnitTests.Setup;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-358 on a real SQL Server (a throwaway database per test, see <see cref="SqlServerTenantDatabase"/>): orders stored
/// at the same moment by several application instances and platforms get different numbers without a gap, a refused
/// duplicate uses up none, a number clash is a failure and never "this order already exists", and the migration leaves
/// earlier orders without a number. Each instance has its own context and connection pool, as separate processes would.
/// </summary>
public sealed class OrderNumberingSqlServerTests : IAsyncLifetime
{
    private const string PreviousMigration = "20261225161623_AddOrderShortCode";
    private const string NumberMigration = "20261225220856_AddWaslaOrderNumber";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);
    private static readonly DateTime Now = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqlServerTenantDatabase _database = new();
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly OperationalModeTestClock _clock = new() { Now = Now };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => _database.InitializeAsync();

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    [Theory]
    [InlineData(OrderNumberingMode.KeepCounting, 0)]
    [InlineData(OrderNumberingMode.RestartDaily, 20261226)]
    public async Task OrdersStoredAtTheSameMoment_GetDifferentNumbers_WithoutAGap(OrderNumberingMode mode, int sequence)
    {
        const int instances = 8;
        const int perInstance = 5;
        await SeedSettingsAsync(mode);
        using var start = new Barrier(instances);

        // Half of the instances receive Trendyol Go orders, half Yemeksepeti orders, as the Worker and the webhooks would.
        // The first of a numbering day all find no row for that day yet.
        await Task.WhenAll(Enumerable.Range(0, instances).Select(i => Task.Run(async () =>
        {
            await using var db = _database.Open($"instance-{i}");
            await db.Orders.CountAsync(Ct);
            var platform = i % 2 == 0 ? ProviderPlatform.TrendyolYemek : ProviderPlatform.Yemeksepeti;
            Assert.True(start.SignalAndWait(Deadline, Ct));
            for (var n = 0; n < perInstance; n++)
                Assert.True((await IngestAsync(db, platform, $"order-{i}-{n}")).Inserted);
        }, Ct))).WaitAsync(Deadline, Ct);

        await using var check = _database.Open();
        var orders = await check.Orders.AsNoTracking().OrderBy(o => o.WaslaOrderNumber).ToListAsync(Ct);
        Assert.Equal(Enumerable.Range(1, instances * perInstance).Select(n => (int?)n), orders.Select(o => o.WaslaOrderNumber));
        Assert.All(orders, o => Assert.Equal(sequence, o.WaslaOrderNumberSequence));
        Assert.Equal(instances * perInstance, await LastNumberAsync(0));
    }

    [Fact]
    public async Task TheSameOrderFromSeveralSourcesAtOnce_IsOneOrder_AndUsesUpOneNumber()
    {
        const int instances = 6;
        await SeedSettingsAsync(OrderNumberingMode.KeepCounting);

        for (var round = 1; round <= 5; round++)
        {
            using var start = new Barrier(instances);
            var externalId = $"same-{round}";
            var results = await Task.WhenAll(Enumerable.Range(0, instances).Select(i => Task.Run(async () =>
            {
                await using var db = _database.Open($"instance-{i}");
                await db.Orders.CountAsync(Ct);
                Assert.True(start.SignalAndWait(Deadline, Ct));
                return await IngestAsync(db, ProviderPlatform.TrendyolYemek, externalId);
            }, Ct))).WaitAsync(Deadline, Ct);

            Assert.Equal(1, results.Count(r => r.Inserted));
            await using var check = _database.Open();
            Assert.Equal(round, (await check.Orders.AsNoTracking().SingleAsync(o => o.ExternalOrderId == externalId, Ct)).WaslaOrderNumber);
            Assert.Equal(round, await LastNumberAsync(0));
        }
    }

    [Fact]
    public async Task ANumberClash_IsAFailure_AndNeverReadAsThisOrderAlreadyExists()
    {
        await SeedSettingsAsync(OrderNumberingMode.KeepCounting);
        await using (var db = _database.Open())
        {
            await IngestAsync(db, ProviderPlatform.TrendyolYemek, "first");
            // A counter behind the orders cannot happen through Wasla; it stands for any clash of the number.
            await db.OrderNumberCounters.ExecuteUpdateAsync(s => s.SetProperty(c => c.LastNumber, 0), Ct);
        }

        await using (var db = _database.Open("clash"))
        {
            var clash = await Assert.ThrowsAsync<DbUpdateException>(() => IngestAsync(db, ProviderPlatform.TrendyolYemek, "second"));
            Assert.Contains("IX_Orders_WaslaOrderNumber", clash.InnerException!.Message, StringComparison.Ordinal);
            Assert.False(OrderIngestion.IsOrderIdentityConflict(clash));
        }

        await using var check = _database.Open();
        Assert.Equal(["first"], await check.Orders.Select(o => o.ExternalOrderId).ToListAsync(Ct));
        Assert.Equal(0, await LastNumberAsync(0));

        // The documented repair (docs/orders/lifecycle.md): the counter is raised to the highest stored number.
        await check.OrderNumberCounters.ExecuteUpdateAsync(s => s.SetProperty(c => c.LastNumber, 1), Ct);
        await IngestAsync(check, ProviderPlatform.TrendyolYemek, "second");
        Assert.Equal(2, (await check.Orders.AsNoTracking().SingleAsync(o => o.ExternalOrderId == "second", Ct)).WaslaOrderNumber);
    }

    [Fact]
    public async Task OrdersStoredBeforeTheMigration_KeepNoNumber_AndItReverts()
    {
        await using var db = _database.Open();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration, Ct);
        await InsertLegacyOrderAsync(db, "legacy-1", "10000030000");
        await InsertLegacyOrderAsync(db, "legacy-2", "90000000001");
        await InsertLegacySettingsAsync(db);

        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Contains(NumberMigration, await db.Database.GetAppliedMigrationsAsync(Ct));
        Assert.All(await db.Orders.AsNoTracking().ToListAsync(Ct), o =>
        {
            Assert.Null(o.WaslaOrderNumber);
            Assert.Null(o.WaslaOrderNumberSequence);
        });
        var settings = await db.TenantOperationalSettings.AsNoTracking().SingleAsync(Ct);
        Assert.Equal((OrderNumberingMode.KeepCounting, OrderNumberingMode.KeepCounting, (DateTime?)null),
            (settings.OrderNumbering, settings.OrderNumberingUntilChange, settings.OrderNumberingChangesAtUtc));

        await IngestAsync(db, ProviderPlatform.TrendyolYemek, "first-numbered");
        await IngestAsync(db, ProviderPlatform.Yemeksepeti, "second-numbered");
        db.ChangeTracker.Clear();
        var reader = new OrderReadService(_database.Instance("search"), _clock, NullLogger<OrderReadService>.Instance);
        foreach (var searchCustomerFields in new[] { true, false })
        {
            // The exact own number first; the older order whose platform number ends in 1 only partly matches.
            var found = await reader.GetListAsync(_tenantId, null, null, null, null, "totalAmount", "desc", 1, 25, "1", Ct,
                searchCustomerFields: searchCustomerFields);
            Assert.Equal(1, found.Items[0].WaslaOrderNumber);
        }

        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Equal(0, await db.Database.SqlQuery<int>(
            $"SELECT COUNT(*) AS [Value] FROM sys.columns WHERE [name] LIKE N'WaslaOrderNumber%' OR [name] LIKE N'OrderNumbering%'").SingleAsync(Ct));
        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Equal(4, await db.Orders.CountAsync(o => o.WaslaOrderNumber == null, Ct));
        Assert.Equal(0, await LastNumberAsync(0));
    }

    private async Task SeedSettingsAsync(OrderNumberingMode mode)
    {
        await using var db = _database.Open();
        db.TenantOperationalSettings.Add(new TenantOperationalSettings
        {
            Id = TenantOperationalModes.SettingsId,
            ReceiptPrintCopyCount = 1,
            OperationalMode = TenantOperationalMode.Live,
            OrderNumbering = mode,
            OrderNumberingUntilChange = mode,
            CreatedAt = Now,
            UpdatedAt = Now
        });
        await db.SaveChangesAsync(Ct);
    }

    private async Task<int> LastNumberAsync(int sequence)
    {
        await using var db = _database.Open();
        return (await db.OrderNumberCounters.AsNoTracking().SingleAsync(c => c.Sequence == sequence, Ct)).LastNumber;
    }

    private Task<OrderUpsertResult> IngestAsync(Wasla.Infrastructure.Persistence.Tenant.TenantDbContext db, ProviderPlatform platform, string externalId)
    {
        var connection = new PlatformConnection { Id = Guid.NewGuid(), Platform = platform.ToFoodPlatform(), StoreId = "store-1" };
        var package = new ExternalOrderDto(
            platform,
            externalId,
            externalId,
            Now.AddMinutes(-1),
            "Synthetic Customer",
            "5551110000",
            "Synthetic Street 1",
            100m,
            0m,
            0m,
            100m,
            ProviderPaymentMethod.CreditCard,
            ProviderPaymentStatus.Paid,
            "Created",
            "{}",
            [new ExternalOrderItemDto(externalId + "-line", "Synthetic Dish", 1, 100m, 100m, null, [])]);
        return new OrderIngestion(
            new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
            new NoAutoApprove(),
            new NoReceipts(),
            NullTenantChangeNotifier.Instance,
            NullLogger<OrderNumberingSqlServerTests>.Instance,
            _clock).IngestPackageAsync(_tenantId, db, connection, package, milestonesObservedLive: true, Ct);
    }

    private static Task InsertLegacyOrderAsync(DbContext db, string externalId, string number) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [Orders] ([Id], [Platform], [ExternalOrderId], [ExternalOrderCode], [IdempotencyKey], [InternalStatus],
                [PlatformStatus], [CustomerName], [CustomerPhone], [CustomerAddress], [TotalAmount], [DeliveryFee], [ServiceFee],
                [PaymentMethod], [PaymentStatus], [ReceivedAt], [RawPayloadJson], [CreatedAt], [UpdatedAt], [ChangeVersion])
            VALUES ({Guid.NewGuid()}, {(int)FoodPlatform.TrendyolYemek}, {externalId}, {number}, {externalId}, {(int)OrderStatus.Preparing},
                'Picking', 'Synthetic', '5551110000', 'Synthetic Street 1', 500, 0, 0, 0, 0, {Now}, '', {Now}, {Now}, 1);
            """, Ct);

    private static Task InsertLegacySettingsAsync(DbContext db) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [TenantOperationalSettings] ([Id], [AutoApproveNewOrders], [AutoPrintReceiptOnAutoApprove],
                [ReceiptPrintCopyCount], [OperationalMode], [CreatedAt], [UpdatedAt])
            VALUES ({TenantOperationalModes.SettingsId}, 0, 0, 1, {(int)TenantOperationalMode.Live}, {Now}, {Now});
            """, Ct);

    private sealed class NoAutoApprove : IOrderAutoApproveService
    {
        public Task ProcessNewlyInsertedOrderAsync(Guid tenantId, Guid orderId, OrderStatus insertedStatus, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NoReceipts : IOrderReceiptCreationService
    {
        public Task TryCreateOnOrderAcceptedAsync(Guid tenantId, Guid orderId, CancellationToken ct) => Task.CompletedTask;
    }
}
