using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Platform;
using Wasla.UnitTests.Realtime;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-375 on a real SQL Server (a throwaway database, see <see cref="SqlServerTenantDatabase"/>): several people taking
/// products out of one order at once ask the platform once, the new receipt of a changed order is created once, and the
/// migration leaves stored orders alone and reverts. Every caller has its own connection pool, as separate processes would.
/// </summary>
public sealed class OrderItemRemovalSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string PreviousMigration = "AddOrderCourierWaitingNotice";
    private const string Migration = "AddOrderItemRemoval";
    private const string Store = "store-1";
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly string[] Columns =
    [
        "ChangedReceiptDue bit 0", "ItemRemovalRequestedAt datetime2 1", "ItemRemovalRequestJson nvarchar 1", "ItemRemovalState int 1",
        "ItemsChangedAt datetime2 1", "RemovedItemsJson nvarchar 1", "TotalBeforeItemsChanged decimal 1"
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SeveralPeopleAtOnce_AskThePlatformOnce()
    {
        var store = new FakeTrendyolGoStore();
        await using (var db = database.Open())
        {
            await db.PlatformConnections.ExecuteDeleteAsync(Ct);
            db.PlatformConnections.Add(new PlatformConnection
            {
                Platform = FoodPlatform.TrendyolYemek, StoreId = Store, EncryptedApiKey = "fake", EncryptedApiSecret = "fake",
                ExecutorEmail = "executor@example.invalid", IsActive = true
            });
            await db.SaveChangesAsync(Ct);
        }

        for (var round = 0; round < 3; round++)
        {
            var package = $"pkg-race-{round}";
            store.Add(package, "Picking", ("Lahmacun", 3, 90m), ("Künefe", 1, 120m));
            var orderId = await SeedAsync(package, $$"""
                {"id":"{{package}}","lines":[
                  {"name":"Lahmacun","items":[{"packageItemId":"{{package}}-u1"},{"packageItemId":"{{package}}-u2"},{"packageItemId":"{{package}}-u3"}]},
                  {"name":"Künefe","items":[{"packageItemId":"{{package}}-u4"}]}]}
                """);
            store.DuringCancel = () => Task.Delay(150, Ct);
            var token = OrderItemRemovals.TokenFor([("Lahmacun", 3, []), ("Künefe", 1, [])]);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // Half of them the same product, half another one.
            var people = Enumerable.Range(0, 6).Select(async i =>
            {
                var actions = new OrderActionService(
                    database.Instance($"removal-{i}"), [store.Client()], new PassthroughSecrets(), new RecordingTenantChangeNotifier(), NullLogger<OrderActionService>.Instance);
                await start.Task;
                return await actions.TryRemoveItemsAsync(Tenant, orderId, [new OrderItemRemovalChoice(i % 2, 1)], token, Ct);
            }).ToList();
            start.SetResult();
            var results = await Task.WhenAll(people);

            Assert.Equal(OrderItemRemovals.AcceptedKey, Assert.Single(results, r => r.Succeeded).MessageKey);
            Assert.All(results.Where(r => !r.Succeeded), r => Assert.Contains(r.MessageKey, new[] { "Orders.InvalidStatusForAction", OrderItemRemovals.UnconfirmedKey }));
            Assert.Single(store.CancelRequests, body => body.Contains(package, StringComparison.Ordinal));
            await using var after = database.Open();
            Assert.Equal(OrderItemRemovalState.Accepted, await after.Orders.Where(o => o.Id == orderId).Select(o => o.ItemRemovalState).SingleAsync(Ct));
        }
    }

    [Fact]
    public async Task TheNewReceiptOfAChangedOrder_IsCreatedOnce_HoweverManyTry()
    {
        var orderId = await SeedAsync($"receipt-{Guid.NewGuid():N}", "{}");
        await using (var db = database.Open())
        {
            db.PrintJobs.Add(new PrintJob
            {
                OrderId = orderId, Type = PrintJobType.Receipt, Status = PrintJobStatus.Pending, PayloadJson = "{}", StatusVersion = 1,
                CreatedAt = DateTime.UtcNow.AddMinutes(-3), UpdatedAt = DateTime.UtcNow.AddMinutes(-3)
            });
            await db.SaveChangesAsync(Ct);
            await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(
                s => s.SetProperty(o => o.ItemsChangedAt, DateTime.UtcNow.AddMinutes(-1)).SetProperty(o => o.ChangedReceiptDue, true), Ct);
        }

        var created = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => Task.Run(async () =>
        {
            var receipts = new ReceiptPrintJobService(
                database.Instance($"receipt-{i}"), new DefaultReceiptTemplates(), new RecordingTenantChangeNotifier(), NullLogger<ReceiptPrintJobService>.Instance);
            // A deadlock victim is left for the Worker's next pass, like every failed creation.
            try { return await receipts.TryCreateChangedReceiptJobAsync(Tenant, orderId, 1, "Test", Ct); }
            catch (Exception ex) when (ex is Microsoft.Data.SqlClient.SqlException or DbUpdateException or InvalidOperationException) { return false; }
        }, Ct)));

        Assert.Single(created, c => c);
        await using var after = database.Open();
        Assert.Equal(
            [PrintJobStatus.Cancelled, PrintJobStatus.Pending],
            await after.PrintJobs.Where(j => j.OrderId == orderId).OrderBy(j => j.CreatedAt).Select(j => j.Status).ToListAsync(Ct));
        Assert.False(await after.Orders.Where(o => o.Id == orderId).Select(o => o.ChangedReceiptDue).SingleAsync(Ct));
    }

    [Fact]
    public async Task OrdersStoredBeforeTheMigration_HaveNotChanged_AndItReverts()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Empty(await ColumnsAsync(db));
        var id = Guid.NewGuid();
        var imported = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [Orders] ([Id], [Platform], [ExternalOrderId], [ExternalOrderCode], [IdempotencyKey], [InternalStatus],
                [PlatformStatus], [CustomerName], [CustomerPhone], [CustomerAddress], [TotalAmount], [DeliveryFee], [ServiceFee],
                [PaymentMethod], [PaymentStatus], [ReceivedAt], [RawPayloadJson], [CreatedAt], [UpdatedAt], [ChangeVersion], [IsPreOrder])
            VALUES ({id}, {(int)FoodPlatform.TrendyolYemek}, 'legacy-removal', '9876543210', 'legacy-removal', {(int)OrderStatus.Preparing},
                'Picking', 'Test', '', '', 110, 0, 0, 0, 0, {imported}, '', {imported}, {imported}, 1, 0);
            """, Ct);

        await migrator.MigrateAsync(Migration, Ct);
        Assert.Equal(Columns, await ColumnsAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        var stored = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct);
        Assert.False(stored.ChangedReceiptDue);
        Assert.Null(stored.ItemRemovalState);
        Assert.Null(stored.RemovedItemsJson);
        Assert.Null(stored.ItemsChangedAt);
        Assert.Null(stored.TotalBeforeItemsChanged);

        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Empty(await ColumnsAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Equal(Columns, await ColumnsAsync(db));
        await db.Orders.Where(o => o.Id == id).ExecuteDeleteAsync(Ct);
    }

    private async Task<Guid> SeedAsync(string externalId, string payload)
    {
        var order = PrintServices.Order(Guid.NewGuid(), Tenant, externalId);
        order.StoreId = Store;
        order.RawPayloadJson = payload;
        order.Items =
        [
            new OrderItem { ProductName = "Lahmacun", Quantity = 3, UnitPrice = 90m, TotalPrice = 270m, Sequence = 0 },
            new OrderItem { ProductName = "Künefe", Quantity = 1, UnitPrice = 120m, TotalPrice = 120m, Sequence = 1 }
        ];
        await using var db = database.Open();
        db.Orders.Add(order);
        await db.SaveChangesAsync(Ct);
        return order.Id;
    }

    /// <summary>Name, type and nullability of the new columns that exist.</summary>
    private static async Task<List<string>> ColumnsAsync(DbContext db) => await db.Database
        .SqlQuery<string>($"""
            SELECT c.[name] + ' ' + t.[name] + ' ' + CAST(c.[is_nullable] AS varchar(1)) AS [Value]
            FROM sys.columns c JOIN sys.types t ON t.[user_type_id] = c.[user_type_id]
            WHERE c.[object_id] = OBJECT_ID(N'Orders')
              AND c.[name] IN (N'ChangedReceiptDue', N'ItemRemovalRequestedAt', N'ItemRemovalRequestJson', N'ItemRemovalState', N'ItemsChangedAt', N'RemovedItemsJson', N'TotalBeforeItemsChanged')
            """)
        .OrderBy(c => c)
        .ToListAsync(Ct);
}
