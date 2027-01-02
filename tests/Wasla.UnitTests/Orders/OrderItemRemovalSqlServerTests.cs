using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.UnitTests.Platform;
using Wasla.UnitTests.Realtime;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-375 on a real SQL Server (a throwaway database, see <see cref="SqlServerTenantDatabase"/>): several people taking
/// products out of one order at once, or cancelling it (WAS-302), ask the platform once, several readers move an order to its new package once and tell the
/// platform once, the new receipt of a changed order is created once, and the
/// migration leaves stored orders alone and reverts. Every caller has its own connection pool, as separate processes would.
/// </summary>
public sealed class OrderItemRemovalSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string PreviousMigration = "AddCourierDeliveries";
    private const string Migration = "AddOrderItemRemoval";
    private const string Store = "store-1";
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly string[] Columns =
    [
        "ChangedReceiptDue bit 0", "ItemRemovalRequestedAt datetime2 1", "ItemRemovalRequestJson nvarchar 1", "ItemRemovalSentAt datetime2 1",
        "ItemRemovalState int 1", "ItemsChangedAt datetime2 1", "PackageClosedAt datetime2 1", "PackageReplacedAt datetime2 1",
        "PackageStepDue int 1", "PackageStepTriedAt datetime2 1", "PackageStepTries int 0", "RemovedItemsJson nvarchar 1",
        "TotalBeforeItemsChanged decimal 1"
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SeveralPeopleAtOnce_AskThePlatformOnce()
    {
        var store = new FakeTrendyolGoStore();
        await ConnectAsync();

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
                var actions = Actions(store, $"removal-{i}");
                await start.Task;
                return await actions.RemoveItemsAsync(
                    Tenant, orderId, [new OrderItemRemovalChoice(i % 2, 1)], token, read: null, wait: _ => Task.CompletedTask, Ct);
            }).ToList();
            start.SetResult();
            var results = await Task.WhenAll(people);

            Assert.Equal(OrderItemRemovals.AcceptedKey, Assert.Single(results, r => r.Succeeded).MessageKey);
            Assert.All(results.Where(r => !r.Succeeded), r => Assert.Contains(r.MessageKey, new[] { OrderActionResult.AnotherStepRunningKey, OrderItemRemovals.UnconfirmedKey }));
            Assert.Single(store.CancelRequests, body => body.Contains(package, StringComparison.Ordinal));
            await using var after = database.Open();
            Assert.Equal(OrderItemRemovalState.Accepted, await after.Orders.Where(o => o.Id == orderId).Select(o => o.ItemRemovalState).SingleAsync(Ct));
        }
    }

    /// <summary>
    /// WAS-302: several people cancel one accepted order while others take a product out of it. One request reaches the
    /// platform, whoever is first, and the order keeps what that one asked for.
    /// </summary>
    [Fact]
    public async Task CancellingBesideARemoval_AsksThePlatformOnce()
    {
        var store = new FakeTrendyolGoStore();
        await ConnectAsync();

        for (var round = 0; round < 3; round++)
        {
            var package = $"pkg-cancel-race-{round}";
            var orderId = await ImportAsync(store, package);
            store.DuringCancel = () => Task.Delay(150, Ct);
            var token = OrderItemRemovals.TokenFor([("Lahmacun", 3, []), ("Künefe", 1, [])]);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var people = Enumerable.Range(0, 6).Select(async i =>
            {
                var actions = Actions(store, $"cancel-{i}");
                await start.Task;
                return i % 3 == 0
                    ? await actions.RemoveItemsAsync(Tenant, orderId, [new OrderItemRemovalChoice(1, 1)], token, read: null, wait: _ => Task.CompletedTask, Ct)
                    : await actions.CancelAcceptedAsync(Tenant, orderId, 621, read: null, wait: _ => Task.CompletedTask, Ct);
            }).ToList();
            start.SetResult();
            var results = await Task.WhenAll(people);

            var first = Assert.Single(results, r => r.Succeeded).MessageKey;
            Assert.Single(store.CancelRequests, body => body.Contains($"\"{package}\"", StringComparison.Ordinal));
            await using var after = database.Open();
            var order = await after.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Ct);
            Assert.Equal(
                first == OrderCancellations.SuccessKey
                    ? (OrderStatus.Cancelled, OrderCancellationOrigin.OperatorCancelled, null)
                    : (OrderStatus.Preparing, (OrderCancellationOrigin?)null, (OrderItemRemovalState?)OrderItemRemovalState.Accepted),
                (order.InternalStatus, order.CancellationOrigin, order.ItemRemovalState));
        }
    }

    /// <summary>
    /// A whole press under the real order claim, with the Worker polling all the time: the first answer is lost, the order is
    /// read and moved while the press holds the claim, and the accept follows once it is free.
    /// </summary>
    [Fact]
    public async Task APressBesideTheWorker_EndsWithOneRequestAndOneAccept()
    {
        await ConnectAsync();
        var connectionId = await ConnectionIdAsync();
        var store = new FakeTrendyolGoStore();
        var package = $"pkg-press-{Guid.NewGuid():N}";
        store.Add(package, "Picking", ("Lahmacun", 3, 90m), ("Künefe", 1, 120m));
        store.Change(package, p => p["orderNumber"] = package);
        await Reader(store, "first").ReconcileConnectionAsync(Tenant, connectionId, DateTime.UtcNow, Ct);
        Guid orderId;
        await using (var db = database.Open())
            orderId = await db.Orders.Where(o => o.ExternalOrderId == package).Select(o => o.Id).SingleAsync(Ct);
        store.Answer = CancelAnswer.AcceptButLoseTheAnswer;

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var worker = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await Reader(store, "worker").ReconcileConnectionAsync(Tenant, connectionId, DateTime.UtcNow, Ct);
                await Actions(store, "worker").SendOwedStepAsync(Tenant, orderId, askedByAPerson: false, Ct);
            }
        }, Ct);
        var removals = new OrderItemRemovalService(
            database.Instance("web"), Actions(store, "web"), Reader(store, "web"), [store.Client()], NullLogger<OrderItemRemovalService>.Instance, store.Pauses);
        var result = await removals.TryRemoveItemsAsync(
            Tenant, orderId, [new OrderItemRemovalChoice(1, 1)], OrderItemRemovals.TokenFor([("Lahmacun", 3, []), ("Künefe", 1, [])]), Ct);
        await stop.CancelAsync();
        await worker;

        Assert.Equal((true, OrderItemRemovals.AcceptedKey), (result.Succeeded, result.MessageKey));
        Assert.Single(store.CancelRequests);
        Assert.Equal([$"picked {package}--2 20"], store.Steps);
        await using var after = database.Open();
        var order = await after.Orders.AsNoTracking().SingleAsync(o => o.ExternalOrderCode == package, Ct);
        Assert.Equal((orderId, package + "--2", OrderStatus.Preparing), (order.Id, order.ExternalOrderId, order.InternalStatus));
        Assert.Null(order.ItemRemovalState);
        Assert.Null(order.PackageStepDue);
    }

    /// <summary>
    /// SQL Server ignores case when it compares keys, C# does not. An order stored with its id in another case is still found,
    /// and the lookup ends.
    /// </summary>
    [Fact]
    public async Task AnIdStoredInAnotherCase_StillFindsItsOrder()
    {
        await ConnectAsync();
        var store = new FakeTrendyolGoStore();
        var package = $"pkg-case-{Guid.NewGuid():N}";
        var orderId = await ImportAsync(store, package);
        await using (var db = database.Open())
        {
            await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(
                s => s.SetProperty(o => o.ExternalOrderId, o => o.ExternalOrderId.ToUpper()).SetProperty(o => o.IdempotencyKey, o => o.IdempotencyKey.ToUpper()), Ct);
        }

        store.Change(package, p => p["packageStatus"] = "Invoiced");
        // A lookup that never ends fails here instead of hanging.
        var read = await Reader(store, "case").ReconcileConnectionAsync(Tenant, await ConnectionIdAsync(), DateTime.UtcNow, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal((0, 1), (read.InsertedCount, read.UpdatedCount));
        await using var after = database.Open();
        Assert.Equal(OrderStatus.ReadyForPickup, (await after.Orders.AsNoTracking().SingleAsync(o => o.ExternalOrderCode == package, Ct)).InternalStatus);
    }

    /// <summary>
    /// A reader fetched the old package, and the order moves to the new one just before that reader gets the row: the products
    /// that are gone do not come back, and the platform is still owed the accept. A late cancellation of the old package does
    /// not cancel the order either.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatTheOldPackageSays_IsNeverWrittenOverTheNewOne(bool wholePackage)
    {
        await ConnectAsync();
        var connectionId = await ConnectionIdAsync();
        var store = new FakeTrendyolGoStore();
        var package = $"pkg-late-{Guid.NewGuid():N}";
        var orderId = await ImportAsync(store, package);
        store.Change(package, p => p["packageStatus"] = "Invoiced");
        var moved = 0;
        var late = Reader(store, "late", new BeforeTheRowLock(async () =>
        {
            store.CancelOnThePanel(package, $"{package}-u4");
            await Reader(store, "mover").ReconcileConnectionAsync(Tenant, connectionId, DateTime.UtcNow, Ct);
            moved++;
        }));

        if (wholePackage)
            await late.ReconcileConnectionAsync(Tenant, connectionId, DateTime.UtcNow, Ct);
        else
            await late.ApplyStatusObservationAsync(Tenant, connectionId, new OrderStatusObservation(FoodPlatform.TrendyolYemek, package, OrderStatus.Cancelled, "Cancelled"), milestonesObservedLive: true, Ct);

        Assert.Equal(1, moved);
        await using var after = database.Open();
        var order = await after.Orders.AsNoTracking().Include(o => o.Items).SingleAsync(o => o.ExternalOrderCode == package, Ct);
        Assert.Equal((orderId, package + "--2", OrderStatus.Preparing, 270m), (order.Id, order.ExternalOrderId, order.InternalStatus, order.TotalAmount));
        Assert.Equal("Lahmacun", Assert.Single(order.Items).ProductName);
        Assert.Equal(OrderStatus.Preparing, order.PackageStepDue);
    }

    /// <summary>
    /// The follow-up takes the order's claim only when a step is owed: otherwise a restaurant's press that meets it is refused
    /// for nothing.
    /// </summary>
    [Fact]
    public async Task WithNothingOwed_TheFollowUpNeverAsksForTheClaim()
    {
        await ConnectAsync();
        var store = new FakeTrendyolGoStore();
        var orderId = await SeedAsync($"claim-{Guid.NewGuid():N}", "{}");
        await using (var db = database.Open())
            await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.Preparing), Ct);

        await using var holder = database.Open("holder");
        await using var claim = await OrderActionLock.TryAcquireAsync(holder, orderId, Ct);
        Assert.NotNull(claim);

        // Somebody else holds the claim, so an answer other than "nothing is owed" would mean that it was asked for.
        Assert.Equal(new OrderActionResult(true, OrderItemRemovals.ToldKey), await Actions(store, "worker").SendOwedStepAsync(Tenant, orderId, askedByAPerson: false, Ct));

        await holder.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.PackageStepDue, (OrderStatus?)OrderStatus.Preparing), Ct);
        Assert.False((await Actions(store, "worker").SendOwedStepAsync(Tenant, orderId, askedByAPerson: false, Ct)).Succeeded);
        Assert.Empty(store.Steps);
    }

    /// <summary>
    /// WAS-383: while another step holds the order, taking products out, "Yeniden dene" and "Şimdi bildir" say that, and
    /// never that the order cannot be worked on or that the platform was not reached. Nothing is sent.
    /// </summary>
    [Fact]
    public async Task WhileAnotherStepRuns_TheRemovalAndTheRepeats_SaySo()
    {
        await ConnectAsync();
        var store = new FakeTrendyolGoStore();
        var orderId = await SeedAsync($"busy-{Guid.NewGuid():N}", "{}");
        await using (var db = database.Open())
            await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s
                .SetProperty(o => o.InternalStatus, OrderStatus.Preparing)
                .SetProperty(o => o.PackageStepDue, (OrderStatus?)OrderStatus.Preparing), Ct);
        var removals = new OrderItemRemovalService(
            database.Instance("web"), Actions(store, "web"), Reader(store, "web"), [store.Client()], NullLogger<OrderItemRemovalService>.Instance, store.Pauses);
        await using var holder = database.Open("holder");
        await using var claim = await OrderActionLock.TryAcquireAsync(holder, orderId, Ct);
        Assert.NotNull(claim);

        var busy = new OrderActionResult(false, OrderActionResult.AnotherStepRunningKey);
        Assert.Equal(busy, await removals.TryRemoveItemsAsync(Tenant, orderId, [new OrderItemRemovalChoice(0, 1)], "token", Ct));
        Assert.Equal(busy, await removals.TryRemoveItemsAgainAsync(Tenant, orderId, Ct));
        Assert.Equal(busy, await removals.TellPlatformAgainAsync(Tenant, orderId, Ct));
        Assert.Empty(store.CancelRequests);
        Assert.Empty(store.Steps);
    }

    /// <summary>
    /// The Worker's poll, a webhook and a press can read the closed package and its successor at the same moment: the order
    /// moves once, no second order appears, and the accept of the new package is sent once.
    /// </summary>
    [Fact]
    public async Task SeveralReadersAtOnce_MoveTheOrderOnce_AndTellThePlatformOnce()
    {
        await ConnectAsync();
        for (var round = 0; round < 3; round++)
        {
            // Each round has a store of its own, so the rounds do not read each other's packages.
            var store = new FakeTrendyolGoStore();
            var package = $"pkg-move-{round}-{Guid.NewGuid():N}";
            store.Add(package, "Picking", ("Lahmacun", 3, 90m), ("Künefe", 1, 120m));
            store.Change(package, p => p["orderNumber"] = $"move-{round}");
            Assert.Equal(1, (await Reader(store, "first").ReconcileConnectionAsync(Tenant, await ConnectionIdAsync(), DateTime.UtcNow, Ct)).InsertedCount);
            store.CancelOnThePanel(package, $"{package}-u4");

            var connectionId = await ConnectionIdAsync();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readers = Enumerable.Range(0, 5).Select(async i =>
            {
                var reader = Reader(store, $"reader-{i}");
                await start.Task;
                await reader.ReconcileConnectionAsync(Tenant, connectionId, DateTime.UtcNow, Ct);
                await using var db = database.Open($"reader-{i}");
                var id = await db.Orders.Where(o => o.ExternalOrderCode == $"move-{round}").Select(o => o.Id).SingleAsync(Ct);
                return await Actions(store, $"reader-{i}").SendOwedStepAsync(Tenant, id, askedByAPerson: false, Ct);
            }).ToList();
            start.SetResult();
            await Task.WhenAll(readers);

            await using var after = database.Open();
            var order = await after.Orders.AsNoTracking().Include(o => o.Items).SingleAsync(o => o.ExternalOrderCode == $"move-{round}", Ct);
            Assert.Equal((package + "--2", OrderStatus.Preparing, 270m), (order.ExternalOrderId, order.InternalStatus, order.TotalAmount));
            Assert.Equal("Lahmacun", Assert.Single(order.Items).ProductName);
            Assert.Equal(package, (await after.OrderPreviousPackages.SingleAsync(p => p.OrderId == order.Id, Ct)).ExternalOrderId);
            Assert.Equal([$"picked {package}--2 20"], store.Steps);
            Assert.Null(order.PackageStepDue);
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

        // A deadlock victim is tried again (WAS-401) and then finds the order's new receipt.
        var created = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => Task.Run(() => new ReceiptPrintJobService(
                database.Instance($"receipt-{i}"), new DefaultReceiptTemplates(), new RecordingTenantChangeNotifier(), NullLogger<ReceiptPrintJobService>.Instance)
            .TryCreateChangedReceiptJobAsync(Tenant, orderId, 1, "Test", Ct), Ct)));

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
        Assert.False(await HasPreviousPackagesAsync(db));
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
        Assert.Null(stored.PackageStepDue);
        db.OrderPreviousPackages.Add(new OrderPreviousPackage { Platform = FoodPlatform.TrendyolYemek, ExternalOrderId = "legacy-old", OrderId = id, ReplacedAt = imported });
        await db.SaveChangesAsync(Ct);

        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Empty(await ColumnsAsync(db));
        Assert.False(await HasPreviousPackagesAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Equal(Columns, await ColumnsAsync(db));
        await db.Orders.Where(o => o.Id == id).ExecuteDeleteAsync(Ct);
    }

    private async Task ConnectAsync()
    {
        await using var db = database.Open();
        await db.PlatformConnections.ExecuteDeleteAsync(Ct);
        db.PlatformConnections.Add(new PlatformConnection
        {
            Platform = FoodPlatform.TrendyolYemek, StoreId = Store, EncryptedApiKey = "fake", EncryptedApiSecret = "fake",
            ExecutorEmail = "executor@example.invalid", IsActive = true
        });
        await db.SaveChangesAsync(Ct);
    }

    private async Task<Guid> ConnectionIdAsync()
    {
        await using var db = database.Open();
        return await db.PlatformConnections.Select(c => c.Id).SingleAsync(Ct);
    }

    private OrderActionService Actions(FakeTrendyolGoStore store, string instance) =>
        new(database.Instance(instance), [store.Client()], new PassthroughSecrets(), new RecordingTenantChangeNotifier(), NullLogger<OrderActionService>.Instance);

    /// <summary>One order of three Lahmacun and one Künefe, accepted, whose order number is its package's id.</summary>
    private async Task<Guid> ImportAsync(FakeTrendyolGoStore store, string package)
    {
        store.Add(package, "Picking", ("Lahmacun", 3, 90m), ("Künefe", 1, 120m));
        store.Change(package, p => p["orderNumber"] = package);
        await Reader(store, "first").ReconcileConnectionAsync(Tenant, await ConnectionIdAsync(), DateTime.UtcNow, Ct);
        await using var db = database.Open();
        return await db.Orders.Where(o => o.ExternalOrderId == package).Select(o => o.Id).SingleAsync(Ct);
    }

    /// <summary>Runs once, right before the ingestion takes the order's row.</summary>
    private sealed class BeforeTheRowLock(Func<Task> meanwhile) : DbCommandInterceptor
    {
        private bool _ran;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_ran && command.CommandText.Contains("SET [o].[UpdatedAt] = CASE", StringComparison.Ordinal))
            {
                _ran = true;
                await meanwhile();
            }

            return result;
        }
    }

    private sealed class InterceptedFactory(string connectionString, IInterceptor interceptor) : ITenantDbContextFactory
    {
        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantDbContext(
                new DbContextOptionsBuilder<TenantDbContext>().UseSqlServer(connectionString).AddInterceptors(interceptor).Options));
    }

    private OrderSyncService Reader(FakeTrendyolGoStore store, string instance, IInterceptor? interceptor = null) => new(
        interceptor is null ? database.Instance(instance) : new InterceptedFactory(database.ConnectionString(instance), interceptor),
        [store.Client()],
        new PassthroughSecrets(),
        new DefaultOrderStatusMapper(NullLogger<DefaultOrderStatusMapper>.Instance),
        new NoAutoApprove(),
        new NoReceipts(),
        new RecordingTenantChangeNotifier(),
        NullLogger<OrderSyncService>.Instance,
        packages: Actions(store, instance));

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

    private static async Task<bool> HasPreviousPackagesAsync(DbContext db) =>
        await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM sys.tables WHERE [name] = N'OrderPreviousPackages'").SingleAsync(Ct) == 1;

    /// <summary>Name, type and nullability of the new columns that exist.</summary>
    private static async Task<List<string>> ColumnsAsync(DbContext db) => await db.Database
        .SqlQuery<string>($"""
            SELECT c.[name] + ' ' + t.[name] + ' ' + CAST(c.[is_nullable] AS varchar(1)) AS [Value]
            FROM sys.columns c JOIN sys.types t ON t.[user_type_id] = c.[user_type_id]
            WHERE c.[object_id] = OBJECT_ID(N'Orders')
              AND c.[name] IN (N'ChangedReceiptDue', N'ItemRemovalRequestedAt', N'ItemRemovalRequestJson', N'ItemRemovalSentAt', N'ItemRemovalState', N'ItemsChangedAt',
                N'PackageClosedAt', N'PackageReplacedAt', N'PackageStepDue', N'PackageStepTriedAt', N'PackageStepTries', N'RemovedItemsJson', N'TotalBeforeItemsChanged')
            """)
        .OrderBy(c => c)
        .ToListAsync(Ct);

    private sealed class NoReceipts : IOrderReceiptCreationService
    {
        public Task TryCreateOnOrderAcceptedAsync(Guid tenantId, Guid orderId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NoAutoApprove : IOrderAutoApproveService
    {
        public Task ProcessNewlyInsertedOrderAsync(Guid tenantId, Guid orderId, OrderStatus insertedStatus, CancellationToken ct) => Task.CompletedTask;
    }
}
