using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.CustomerData;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Realtime;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-369 on a real SQL Server (throwaway databases, see <see cref="SqlServerTenantDatabase"/>): the removal of customer
/// data on a large Orders table never makes an incoming order wait, finds its orders through its own index, and leaves no
/// customer in a receipt that is queued at the same moment.
/// </summary>
public sealed class OrderCustomerDataRemovalSqlServerTests(OrderCustomerDataRemovalSqlServerTests.LargeDatabase large)
    : IClassFixture<OrderCustomerDataRemovalSqlServerTests.LargeDatabase>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private static readonly Guid Tenant = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The removal of one order is held after its last statement, with every lock it takes still in place. Orders arrive,
    /// change status and are read meanwhile, on their own connection with a lock timeout of two seconds: a wait would be
    /// an error. The held transaction locks no whole table.
    /// </summary>
    [Fact]
    public async Task WhileOneOrderIsBeingCleaned_IncomingOrdersAreStoredChangedAndRead_WithoutWaiting()
    {
        var held = new HoldBeforeCommit();
        await using var removing = large.Open("Removal", held);
        var removal = OrderCustomerDataRemover.RemoveDueAsync(removing, LargeDatabase.Now, OneOrder(), TimeSpan.Zero, NullLogger.Instance, Ct);
        await held.Reached.WaitAsync(Deadline, Ct);

        await using (var inspector = large.Database.Open("Inspector"))
        {
            var tableLocks = await inspector.Database.SqlQuery<string>($"""
                SELECT l.request_mode AS [Value] FROM sys.dm_tran_locks l
                JOIN sys.dm_exec_sessions s ON s.session_id = l.request_session_id
                WHERE s.program_name = 'Wasla.ConcurrencyTests.Removal' AND l.resource_type = 'OBJECT' AND l.resource_database_id = DB_ID()
                """).ToListAsync(Ct);
            Assert.NotEmpty(tableLocks);
            Assert.All(tableLocks, mode => Assert.True(mode.StartsWith('I') || mode.StartsWith("Sch", StringComparison.Ordinal), $"The removal holds a {mode} lock on a whole table."));
        }

        await using var restaurant = large.Database.Open("Restaurant");
        await restaurant.Database.OpenConnectionAsync(Ct);
        await restaurant.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 2000;", Ct);
        var incoming = LargeDatabase.IncomingOrder();
        restaurant.Orders.Add(incoming);
        await restaurant.SaveChangesAsync(Ct);
        restaurant.PrintJobs.Add(new PrintJob { OrderId = incoming.Id, Type = PrintJobType.Receipt, Status = PrintJobStatus.Pending, PayloadJson = "{}" });
        await restaurant.SaveChangesAsync(Ct);
        Assert.Equal(1, await restaurant.Orders.Where(o => o.Id == incoming.Id).ExecuteUpdateAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.Preparing), Ct));
        Assert.Equal(1, await restaurant.OrderItems.Where(i => i.OrderId == incoming.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.Quantity, 2), Ct));
        Assert.Contains(incoming.Id, await restaurant.Orders.AsNoTracking().Where(o => o.InternalStatus == OrderStatus.Preparing).Select(o => o.Id).ToListAsync(Ct));

        held.Resume();
        Assert.Equal(1, (await removal.WaitAsync(Deadline, Ct)).Orders);
    }

    /// <summary>
    /// The search for due orders seeks the index of the orders that still have customer data. It does not read the table,
    /// and once the backlog is done it reads next to nothing, however long the history is.
    /// </summary>
    [Fact]
    public async Task DueOrders_AreFoundThroughTheirOwnIndex_AndCostNothingOnceTheyAreDone()
    {
        await using (var db = large.Open("Plan", new ShowPlan()))
        {
            var plan = await Assert.ThrowsAsync<PlanShown>(() => OrderCustomerDataRemover.RemoveDueAsync(
                db, LargeDatabase.Now, () => true, TimeSpan.Zero, NullLogger.Instance, Ct));
            Assert.Contains("IX_Orders_OrderedAt_CustomerDataKept", plan.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("PhysicalOp=\"Clustered Index Scan\"", plan.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("PhysicalOp=\"Table Scan\"", plan.Message, StringComparison.Ordinal);
        }

        await using var check = large.Database.Open("Inspector");
        await check.Orders.Where(o => o.ExternalOrderCode.StartsWith("DONE")).Take(1).ToListAsync(Ct);
        Assert.Equal(LargeDatabase.DoneOrders, await check.Orders.CountAsync(o => o.CustomerDataRemovedAt == LargeDatabase.DoneAt, Ct));
        var kept = await check.Database.SqlQuery<long>($"""
            SELECT SUM(p.rows) AS [Value] FROM sys.partitions p JOIN sys.indexes i ON i.object_id = p.object_id AND i.index_id = p.index_id
            WHERE i.name = 'IX_Orders_OrderedAt_CustomerDataKept'
            """).SingleAsync(Ct);
        Assert.InRange(kept, 1, LargeDatabase.DueOrders + LargeDatabase.RecentOrders + 50);
    }

    /// <summary>
    /// A receipt is being created from the order when the removal comes: the creation is held right before its INSERT, with
    /// the order already read. The removal waits for it and cleans the new receipt too.
    /// </summary>
    [Fact]
    public async Task AReceiptCreatedJustBeforeTheRemoval_IsCleanedToo()
    {
        var orderId = await SeedDueOrderAsync();
        var held = new HoldBeforeReceiptInsert();
        var print = Receipts(large.Factory("Print", held)).TryCreateReceiptJobAsync(Tenant, orderId, 1, "Örnek Restoran", Ct);
        await held.Reached.WaitAsync(Deadline, Ct);

        await using var removing = large.Database.Open("Removal");
        var removal = OrderCustomerDataRemover.RemoveDueAsync(removing, DueNow, () => true, TimeSpan.Zero, NullLogger.Instance, Ct);
        await WaitUntilBlockedAsync(removal, "Removal", "Print");
        held.Resume();

        Assert.True(await print.WaitAsync(Deadline, Ct));
        Assert.Equal((1, 1, 0), (await removal.WaitAsync(Deadline, Ct)) is var r ? (r.Orders, r.Receipts, r.Failed) : default);
        await AssertNoCustomerAsync(orderId, receipts: 1);
    }

    /// <summary>
    /// The other way round: the removal is held before its commit and an operator prints the order. The print waits, then
    /// finds no customer to copy.
    /// </summary>
    [Fact]
    public async Task AReceiptCreatedDuringTheRemoval_HasNoCustomer()
    {
        var orderId = await SeedDueOrderAsync();
        var held = new HoldBeforeCommit();
        await using var removing = large.Open("Removal", held);
        var removal = OrderCustomerDataRemover.RemoveDueAsync(removing, DueNow, () => true, TimeSpan.Zero, NullLogger.Instance, Ct);
        await held.Reached.WaitAsync(Deadline, Ct);

        var print = Receipts(large.Database.Instance("Print")).TryCreateReceiptJobAsync(Tenant, orderId, 1, "Örnek Restoran", Ct);
        await WaitUntilBlockedAsync(print, "Print", "Removal");
        held.Resume();

        Assert.Equal((1, 0), (await removal.WaitAsync(Deadline, Ct)) is var r ? (r.Orders, r.Failed) : default);
        Assert.True(await print.WaitAsync(Deadline, Ct));
        await AssertNoCustomerAsync(orderId, receipts: 1);
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------

    /// <summary>Earlier than every other order of the shared database, so a race test's own order is the only due one.</summary>
    private static readonly DateTime DueNow = LargeDatabase.Now.AddYears(-2);

    private static ReceiptPrintJobService Receipts(ITenantDbContextFactory databases) =>
        new(databases, new DefaultReceiptTemplates(), NullTenantChangeNotifier.Instance, NullLogger<ReceiptPrintJobService>.Instance);

    private static Func<bool> OneOrder()
    {
        var asked = 0;
        return () => asked++ == 0;
    }

    private async Task<Guid> SeedDueOrderAsync()
    {
        await using var db = large.Database.Open();
        var order = LargeDatabase.IncomingOrder();
        order.InternalStatus = OrderStatus.Delivered;
        order.CreatedAtPlatform = order.ReceivedAt = DueNow.AddDays(-32);
        order.DeliveredAt = DueNow.AddDays(-31);
        db.Orders.Add(order);
        await db.SaveChangesAsync(Ct);
        return order.Id;
    }

    private async Task AssertNoCustomerAsync(Guid orderId, int receipts)
    {
        await using var db = large.Database.Open();
        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Ct);
        Assert.Equal((DueNow, "", ""), (order.CustomerDataRemovedAt, order.CustomerName, order.RawPayloadJson));
        var payloads = await db.PrintJobs.AsNoTracking().Where(j => j.OrderId == orderId).Select(j => j.PayloadJson).ToListAsync(Ct);
        Assert.Equal(receipts, payloads.Count);
        Assert.All(payloads, p =>
        {
            Assert.Contains("Lahmacun", p, StringComparison.Ordinal);
            Assert.DoesNotContain("personal", p, StringComparison.Ordinal);
        });
    }

    private async Task WaitUntilBlockedAsync(Task waiting, string waiter, string holder)
    {
        await using var inspector = large.Database.Open("Inspector");
        var until = DateTime.UtcNow + Deadline;
        while (DateTime.UtcNow < until)
        {
            Assert.False(waiting.IsCompleted, $"{waiter} did not wait for {holder}.");
            var blocked = await inspector.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS [Value] FROM sys.dm_exec_requests r
                JOIN sys.dm_exec_sessions w ON w.session_id = r.session_id
                JOIN sys.dm_exec_sessions h ON h.session_id = r.blocking_session_id
                WHERE w.program_name = {"Wasla.ConcurrencyTests." + waiter} AND h.program_name = {"Wasla.ConcurrencyTests." + holder}
                """).SingleAsync(Ct);
            if (blocked > 0)
                return;
            await Task.Delay(25, Ct);
        }

        Assert.Fail($"{waiter} was never blocked by {holder}.");
    }

    /// <summary>
    /// A restaurant with a long history: orders cleaned long ago, a backlog that is due and the last weeks, each with an
    /// item, a receipt and a raw message of about two kilobytes. Written set-based, so it takes seconds.
    /// </summary>
    public sealed class LargeDatabase : IAsyncLifetime
    {
        internal const int DoneOrders = 40_000;
        internal const int DueOrders = 15_000;
        internal const int RecentOrders = 5_000;

        internal static readonly DateTime Now = new(2026, 12, 27, 2, 0, 0, DateTimeKind.Utc);
        internal static readonly DateTime DoneAt = new(2026, 9, 1, 2, 0, 0, DateTimeKind.Utc);

        private const string OldReceipt = """{"customerName":"personal","totalAmount":100}""";

        public SqlServerTenantDatabase Database { get; } = new();

        public async ValueTask InitializeAsync()
        {
            await Database.InitializeAsync();
            await using var db = Database.Open("Setup");
            db.Database.SetCommandTimeout(SqlServerTenantDatabase.SetupCommandTimeout);
            await FillAsync(db, "DONE", DoneOrders, Now.AddDays(-400), DoneAt);
            await FillAsync(db, "DUE", DueOrders, Now.AddDays(-90), null);
            await FillAsync(db, "RECENT", RecentOrders, Now.AddDays(-20), null);
            await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS [Orders]; UPDATE STATISTICS [PrintJobs]; UPDATE STATISTICS [OrderItems];");
        }

        public ValueTask DisposeAsync() => Database.DisposeAsync();

        internal TenantDbContext Open(string instance, IInterceptor interceptor) =>
            new(new DbContextOptionsBuilder<TenantDbContext>().UseSqlServer(Database.ConnectionString(instance)).AddInterceptors(interceptor).Options);

        internal ITenantDbContextFactory Factory(string instance, IInterceptor interceptor) => new InterceptedFactory(this, instance, interceptor);

        internal static Order IncomingOrder()
        {
            var id = Guid.NewGuid();
            return new Order
            {
                Id = id,
                Platform = FoodPlatform.TrendyolYemek,
                ExternalOrderId = id.ToString("N"),
                ExternalOrderCode = "NEW",
                IdempotencyKey = id.ToString("N"),
                InternalStatus = OrderStatus.New,
                PlatformStatus = "Created",
                CustomerName = "personal name",
                CustomerPhone = "personal phone",
                CustomerAddress = "personal address",
                TotalAmount = 100m,
                ReceivedAt = Now,
                RawPayloadJson = """{"customer":"personal"}""",
                ChangeVersion = 1,
                CreatedAt = Now,
                UpdatedAt = Now,
                Items = [new OrderItem { ProductName = "Lahmacun", Quantity = 1, UnitPrice = 100m, TotalPrice = 100m, Notes = "personal note" }]
            };
        }

        /// <summary>Delivered orders, two minutes apart from <paramref name="from"/> on.</summary>
        private static Task FillAsync(TenantDbContext db, string code, int count, DateTime from, DateTime? removedAt) =>
            db.Database.ExecuteSqlInterpolatedAsync($"""
                DECLARE @new TABLE ([Id] uniqueidentifier PRIMARY KEY);
                WITH n AS (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b)
                INSERT INTO [Orders] ([Id], [Platform], [ExternalOrderId], [ExternalOrderCode], [IdempotencyKey], [InternalStatus], [PlatformStatus],
                    [CustomerName], [CustomerPhone], [CustomerAddress], [TotalAmount], [DeliveryFee], [ServiceFee], [PaymentMethod], [PaymentStatus],
                    [CreatedAtPlatform], [ReceivedAt], [DeliveredAt], [CustomerDataRemovedAt], [RawPayloadJson], [CreatedAt], [UpdatedAt], [ChangeVersion])
                OUTPUT inserted.[Id] INTO @new
                SELECT NEWID(), {(int)FoodPlatform.TrendyolYemek}, CONCAT({code}, '-', i), {code}, CONCAT({code}, '-', i), {(int)OrderStatus.Delivered}, 'Delivered',
                    'personal name', 'personal phone', 'personal address', 100, 0, 0, 0, 0,
                    DATEADD(MINUTE, 2 * i, {from}), DATEADD(MINUTE, 2 * i, {from}), DATEADD(MINUTE, 2 * i + 30, {from}), {removedAt}, REPLICATE('x', 2000),
                    {from}, DATEADD(MINUTE, 2 * i + 30, {from}), 1
                FROM n;
                INSERT INTO [OrderItems] ([Id], [OrderId], [ProductName], [Quantity], [UnitPrice], [TotalPrice], [Notes], [Sequence], [CreatedAt], [UpdatedAt])
                SELECT NEWID(), [Id], N'Lahmacun', 1, 100, 100, 'personal note', 0, {from}, {from} FROM @new;
                INSERT INTO [PrintJobs] ([Id], [OrderId], [Type], [Status], [CopyCount], [PayloadJson], [AttemptCount], [StatusVersion], [CreatedAt], [UpdatedAt])
                SELECT NEWID(), [Id], {(int)PrintJobType.Receipt}, {(int)PrintJobStatus.Printed}, 1, {OldReceipt}, 1, 1, {from}, {from} FROM @new;
                """);
    }

    private sealed class InterceptedFactory(LargeDatabase database, string instance, IInterceptor interceptor) : ITenantDbContextFactory
    {
        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct) => Task.FromResult(database.Open(instance, interceptor));
    }

    /// <summary>Holds a transaction after its last statement, with all its locks.</summary>
    private sealed class HoldBeforeCommit : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;

        public void Resume() => _resume.TrySetResult();

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            _reached.TrySetResult();
            await _resume.Task.WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
            return result;
        }
    }

    /// <summary>Holds a receipt creation right before its INSERT, inside its transaction, with the order already read.</summary>
    private sealed class HoldBeforeReceiptInsert : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;

        public void Resume() => _resume.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO [PrintJobs]", StringComparison.Ordinal))
            {
                _reached.TrySetResult();
                await _resume.Task.WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
    }

    private sealed class PlanShown(string plan) : Exception(plan);

    /// <summary>Asks SQL Server for the plan of the first query, with its own parameters, instead of running it.</summary>
    private sealed class ShowPlan : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await using (var on = command.Connection!.CreateCommand())
            {
                on.CommandText = "SET STATISTICS XML ON;";
                await on.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var measured = ((SqlCommand)command).Clone();
            await using var reader = await measured.ExecuteReaderAsync(cancellationToken);
            await reader.NextResultAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            throw new PlanShown(reader.GetString(0));
        }
    }
}

/// <summary>
/// The tenant migration of WAS-369 on a real SQL Server: it adds one nullable column and one filtered index, marks and
/// changes no stored order, and can be reverted and applied again.
/// </summary>
public sealed class OrderCustomerDataRemovedAtMigrationSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string Migration = "AddOrderCustomerDataRemovedAt";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheMigration_AddsTheMarkAndItsIndex_ChangesNoOrder_AndReverts()
    {
        await using var db = database.Open();
        var all = db.Database.GetMigrations().ToList();
        var own = all.FindIndex(m => m.EndsWith(Migration, StringComparison.Ordinal));
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(all[own - 1], Ct);
        Assert.Empty(await SchemaAsync(db));
        var (id, placed) = (Guid.NewGuid(), new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [Orders] ([Id], [Platform], [ExternalOrderId], [ExternalOrderCode], [IdempotencyKey], [InternalStatus],
                [PlatformStatus], [CustomerName], [CustomerPhone], [CustomerAddress], [TotalAmount], [DeliveryFee], [ServiceFee],
                [PaymentMethod], [PaymentStatus], [ReceivedAt], [DeliveredAt], [RawPayloadJson], [CreatedAt], [UpdatedAt], [ChangeVersion])
            VALUES ({id}, {(int)FoodPlatform.TrendyolYemek}, 'legacy-1', 'ty-1', 'legacy-1', {(int)OrderStatus.Delivered},
                'Delivered', N'Örnek Kişi', '', '', 110, 0, 0, 0, 0, {placed}, {placed}, N'raw', {placed}, {placed}, 3);
            """, Ct);

        for (var round = 0; round < 2; round++)
        {
            await migrator.MigrateAsync(all[own], Ct);
            Assert.Equal(["CustomerDataRemovedAt datetime2 1", "IX_Orders_OrderedAt_CustomerDataKept ([CustomerDataRemovedAt] IS NULL)"], await SchemaAsync(db));
            await migrator.MigrateAsync(all[own - 1], Ct);
            Assert.Empty(await SchemaAsync(db));
        }

        await migrator.MigrateAsync(cancellationToken: Ct);
        var stored = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct);
        Assert.Equal((null, "Örnek Kişi", "raw", placed, 3L), (stored.CustomerDataRemovedAt, stored.CustomerName, stored.RawPayloadJson, stored.UpdatedAt, stored.ChangeVersion));
    }

    private static Task<List<string>> SchemaAsync(TenantDbContext db) =>
        db.Database.SqlQuery<string>($"""
            SELECT c.[name] + ' ' + t.[name] + ' ' + CAST(c.[is_nullable] AS varchar(1)) AS [Value]
            FROM sys.columns c JOIN sys.types t ON t.[user_type_id] = c.[user_type_id]
            WHERE c.[object_id] = OBJECT_ID(N'Orders') AND c.[name] = N'CustomerDataRemovedAt'
            UNION ALL
            SELECT i.[name] + ' ' + i.[filter_definition] FROM sys.indexes i
            WHERE i.[object_id] = OBJECT_ID(N'Orders') AND i.[name] = N'IX_Orders_OrderedAt_CustomerDataKept'
            """).ToListAsync(Ct);
}
