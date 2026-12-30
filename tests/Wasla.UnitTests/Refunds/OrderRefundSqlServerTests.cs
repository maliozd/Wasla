using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Refunds;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Orders;
using static Wasla.UnitTests.Refunds.OrderRefundTestKit.FakePlatform;

namespace Wasla.UnitTests.Refunds;

/// <summary>
/// WAS-379 on a real SQL Server (a throwaway database, see <see cref="SqlServerTenantDatabase"/>): the migration, the
/// statements of the Worker and the screens, two Workers that read the same new request at once, and several people who answer
/// one request at once.
/// </summary>
public sealed class OrderRefundSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string Migration = "AddOrderRefundRequests";
    private static readonly DateTime Now = new(2026, 12, 28, 11, 0, 0, DateTimeKind.Utc);
    private static readonly string[] Tables = ["OrderRefundItems", "OrderRefundRequests"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheMigration_ComesLast_AddsTwoEmptyTables_AndReverts_WithoutTouchingAnOrder()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();
        var all = db.Database.GetMigrations().ToList();
        var at = all.FindIndex(m => m.EndsWith(Migration, StringComparison.Ordinal));
        Assert.EndsWith("AddOrderItemRemoval", all[at - 1], StringComparison.Ordinal);
        var order = await AddOrderAsync(db, "migration");
        var version = await VersionAsync(db, order);

        for (var time = 0; time < 2; time++)
        {
            await migrator.MigrateAsync(all[at - 1], Ct);
            Assert.Empty(await TablesAsync(db));
            await migrator.MigrateAsync(cancellationToken: Ct);
            Assert.Equal(Tables, await TablesAsync(db));
            Assert.Equal(version, await VersionAsync(db, order));
        }

        Assert.Equal(0, await db.OrderRefundRequests.CountAsync(Ct));
    }

    [Fact]
    public async Task ARead_IsKeptAndShown_AndRemovedWithTheCustomersData()
    {
        await using var db = database.Open();
        var order = await AddOrderAsync(db, "whole");
        await RecordAsync(Request("whole"), Now);
        await RecordAsync(Request("whole"), Now.AddMinutes(5));

        var reader = new OrderRefundReader(database.Instance("Reader"), Microsoft.Extensions.Options.Options.Create(new OrderRefundOptions()), new Clock(Now), NullLogger<OrderRefundReader>.Instance);
        Assert.Equal(order, Assert.Single((await reader.GetWaitingAsync(Guid.Empty, Ct))!, n => n.OrderId == order).OrderId);
        Assert.Single((await reader.GetStatesAsync(Guid.Empty, [order], Ct))!);
        Assert.Equal(["Künefe"], Assert.Single((await reader.GetForOrderAsync(Guid.Empty, order, Ct))!).Items.Select(i => i.ProductName));

        await db.Orders.Where(o => o.Id == order).ExecuteUpdateAsync(s => s.SetProperty(o => o.DeliveredAt, Now.AddDays(-31)).SetProperty(o => o.CreatedAtPlatform, Now.AddDays(-31)), Ct);
        await Wasla.Infrastructure.CustomerData.OrderCustomerDataRemover.RemoveDueAsync(db, Now, () => true, TimeSpan.Zero, NullLogger.Instance, Ct);
        await RecordAsync(Request("whole"), Now.AddMinutes(10));

        var item = await db.OrderRefundItems.AsNoTracking().SingleAsync(i => i.ExternalItemId == "piece-whole", Ct);
        Assert.Equal((null, null, "Künefe"), (item.CustomerNote, item.CustomerPhotosJson, item.ProductName));
    }

    [Fact]
    public async Task TheAnswerMigration_KeepsAStoredRequest_AndReverts()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();
        var all = db.Database.GetMigrations().ToList();
        var at = all.FindIndex(m => m.EndsWith("AddOrderRefundAnswers", StringComparison.Ordinal));
        await AddOrderAsync(db, "answer-migration");
        await RecordAsync(Request("answer-migration"), Now);

        for (var time = 0; time < 2; time++)
        {
            await migrator.MigrateAsync(all[at - 1], Ct);
            Assert.Empty(await AnswerColumnsAsync());
            await migrator.MigrateAsync(cancellationToken: Ct);
            Assert.Equal(["Answer", "AnsweredByUserId", "AnswerReasonCode", "AnswerSentAt", "AnswerState"], await AnswerColumnsAsync());
            var item = await db.OrderRefundItems.AsNoTracking().SingleAsync(i => i.ExternalItemId == "piece-answer-migration", Ct);
            Assert.Equal((OrderRefundItemState.WaitingForRestaurant, null, null, null), (item.State, item.Answer, item.AnswerState, item.AnswerSentAt));
        }

        Task<List<string>> AnswerColumnsAsync() =>
            db.Database.SqlQuery<string>($"SELECT [name] AS [Value] FROM sys.columns WHERE [object_id] = OBJECT_ID(N'OrderRefundItems') AND [name] LIKE N'Answer%'").OrderBy(name => name).ToListAsync(Ct);
    }

    /// <summary>
    /// Eight people press at one moment, half to accept and half to reject. Exactly one answer reaches the platform; the others
    /// are told that someone is answering, or that it has been answered.
    /// </summary>
    [Fact]
    public async Task ManyPeopleAtOnce_GiveOneAnswer()
    {
        using var kit = new OrderRefundTestKit();
        for (var round = 0; round < 5; round++)
        {
            var (order, request) = await WaitingAsync(kit, $"crowd-{round}");
            using var barrier = new Barrier(8);
            var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(person => Task.Factory.StartNew(
                () =>
                {
                    var command = Command(order, request, person % 2 == 0);
                    barrier.SignalAndWait(TimeSpan.FromSeconds(30), Ct);
                    return kit.Answers(databases: database.Instance("Web" + person), clock: new Clock(Now)).AnswerAsync(Guid.Empty, command, Ct);
                },
                Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()));

            Assert.Single(outcomes, OrderRefundAnswerOutcome.Done);
            Assert.All(outcomes, outcome => Assert.Contains(outcome, new[] { OrderRefundAnswerOutcome.Done, OrderRefundAnswerOutcome.Busy, OrderRefundAnswerOutcome.AlreadyAnswered }));
            Assert.Single(kit.Platform.Log, line => line != "read");
            kit.Platform.Forget();
        }
    }

    /// <summary>
    /// While one answer waits for the platform, a second press of the same person and another person are refused at once, and
    /// the Worker can still read and store the request.
    /// </summary>
    [Fact]
    public async Task WhileAnAnswerIsOnItsWay_NobodyElseCanAnswer()
    {
        using var kit = new OrderRefundTestKit();
        var (order, request) = await WaitingAsync(kit, "held");
        using var sent = new SemaphoreSlim(0);
        using var release = new SemaphoreSlim(0);
        kit.Platform.OnAnswer = call =>
        {
            sent.Release();
            Assert.True(release.Wait(TimeSpan.FromSeconds(30)));
            kit.Platform.Apply(call);
            return Wasla.Integrations.Platform.StoreMenu.PlatformCallResult.Success(200);
        };
        var first = Task.Run(() => kit.Answers(databases: database.Instance("First"), clock: new Clock(Now)).AnswerAsync(Guid.Empty, Command(order, request, accept: true), Ct), Ct);
        Assert.True(await sent.WaitAsync(TimeSpan.FromSeconds(30), Ct));

        Assert.Equal(OrderRefundAnswerOutcome.Busy, await kit.Answers(databases: database.Instance("First"), clock: new Clock(Now)).AnswerAsync(Guid.Empty, Command(order, request, accept: true), Ct));
        Assert.Equal(OrderRefundAnswerOutcome.Busy, await kit.Answers(databases: database.Instance("Second"), clock: new Clock(Now)).AnswerAsync(Guid.Empty, Command(order, request, accept: false), Ct));
        await RecordAsync(Request("held"), Now);
        release.Release();

        Assert.Equal(OrderRefundAnswerOutcome.Done, await first);
        Assert.Single(kit.Platform.Log, line => line != "read");
        Assert.Equal(OrderRefundAnswerState.Given, Assert.Single((await StoredAsync(request.Id)).Items).AnswerState);
    }

    /// <summary>
    /// The Worker is about to give an old answer up while someone sends a new one: its write is about an answer that is no longer
    /// there, so it fails, and the new one stays unclear until it is read.
    /// </summary>
    [Fact]
    public async Task TheWorker_NeverGivesUpAnAnswerItHasNotSeen()
    {
        using var kit = new OrderRefundTestKit();
        var (_, request) = await WaitingAsync(kit, "token");
        var item = Assert.Single(request.Items).Id;
        await SendAsync(Now);
        await using var worker = database.Open("Worker");
        var seen = await worker.OrderRefundItems.SingleAsync(i => i.Id == item, Ct);
        await SendAsync(Now.AddMinutes(5));

        seen.AnswerState = OrderRefundAnswerState.NotGiven;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => worker.SaveChangesAsync(Ct));

        Assert.Equal((OrderRefundAnswerState.Unclear, Now.AddMinutes(5)), Assert.Single((await StoredAsync(request.Id)).Items) is var stored ? (stored.AnswerState, stored.AnswerSentAt) : default);

        async Task SendAsync(DateTime at)
        {
            await using var db = database.Open("Web");
            var sending = await db.OrderRefundItems.SingleAsync(i => i.Id == item, Ct);
            (sending.Answer, sending.AnswerState, sending.AnswerSentAt) = (OrderRefundAnswer.Accept, OrderRefundAnswerState.Unclear, at);
            await db.SaveChangesAsync(Ct);
        }
    }

    private async Task<(Guid Order, OrderRefundRequest Request)> WaitingAsync(OrderRefundTestKit kit, string name)
    {
        Guid order;
        await using (var db = database.Open())
        {
            order = await AddOrderAsync(db, name);
            if (!await db.PlatformConnections.AnyAsync(Ct))
            {
                db.PlatformConnections.Add(new PlatformConnection
                {
                    Platform = FoodPlatform.TrendyolYemek, StoreId = OrderRefundTestKit.Store, SupplierId = "900001", ExecutorEmail = "executor@example.invalid",
                    EncryptedApiKey = "key", EncryptedApiSecret = "secret", IsActive = true
                });
                await db.SaveChangesAsync(Ct);
            }
        }
        var request = Request(name);
        kit.Platform.Hold(request, () => Now);
        await RecordAsync(request, Now);
        await using var read = database.Open();
        return (order, await read.OrderRefundRequests.AsNoTracking().Include(r => r.Items).SingleAsync(r => r.OrderId == order, Ct));
    }

    private async Task<OrderRefundRequest> StoredAsync(Guid id)
    {
        await using var db = database.Open();
        return await db.OrderRefundRequests.AsNoTracking().Include(r => r.Items).SingleAsync(r => r.Id == id, Ct);
    }

    private static OrderRefundAnswerCommand Command(Guid order, OrderRefundRequest request, bool accept) =>
        new(order, request.Id, [new(Assert.Single(request.Items).Id, accept ? OrderRefundAnswer.Accept : OrderRefundAnswer.Reject, accept ? null : 5003)], null, accept ? 120m : null, OrderRefundTestKit.Cashier);

    /// <summary>The unique index keeps one row; the Worker that lost fails that connection's round and reads it next time.</summary>
    [Fact]
    public async Task TwoWorkersAtOnce_KeepOneRow()
    {
        await using (var db = database.Open())
            await AddOrderAsync(db, "race");
        for (var round = 0; round < 10; round++)
        {
            var id = $"race-{round}";
            var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
            {
                try
                {
                    await RecordAsync(Request("race", id), Now);
                    return true;
                }
                catch (DbUpdateException)
                {
                    return false;
                }
            }, Ct)));

            Assert.Contains(true, results);
            await using var read = database.Open();
            Assert.Equal(1, await read.OrderRefundRequests.CountAsync(r => r.ExternalRequestId == id, Ct));
        }
    }

    private async Task RecordAsync(Wasla.Integrations.Platform.Refunds.PlatformRefundRequest request, DateTime nowUtc)
    {
        await using var db = database.Open();
        await new OrderRefundRecorder().RecordAsync(
            db,
            new PlatformConnection { Platform = FoodPlatform.TrendyolYemek, StoreId = OrderRefundTestKit.Store },
            new OrderRefundTestKit.FakePlatform(),
            Assert.IsType<Wasla.Integrations.Platform.Refunds.PlatformRefundRequests>(Of(request).Value).Requests,
            nowUtc,
            nowUtc,
            Ct);
    }

    private static Wasla.Integrations.Platform.Refunds.PlatformRefundRequest Request(string order, string? id = null) =>
        new(id ?? "request-" + order, [OrderRefundTestKit.Piece("piece-" + (id ?? order))])
        {
            ExternalOrderId = "package-" + order, OrderNumber = "number-" + order, StoreId = OrderRefundTestKit.Store, OpenedAtUtc = Now.AddMinutes(-10), TotalAmount = 120m
        };

    private static async Task<Guid> AddOrderAsync(TenantDbContext db, string name)
    {
        var order = new Order
        {
            Platform = FoodPlatform.TrendyolYemek, ExternalOrderId = "package-" + name, ExternalOrderCode = "number-" + name, IdempotencyKey = "key-" + name,
            InternalStatus = OrderStatus.Delivered, PlatformStatus = "Delivered", CustomerName = "Örnek Müşteri", TotalAmount = 120m, CreatedAtPlatform = Now.AddHours(-1), ReceivedAt = Now.AddHours(-1), DeliveredAt = Now,
            RawPayloadJson = """{"lines":[{"name":"Künefe","items":[{"lineItemId":1}]}]}""",
            Items = [new OrderItem { ProductName = "Künefe", Quantity = 1, UnitPrice = 120m, TotalPrice = 120m }]
        };
        db.Orders.Add(order);
        await db.SaveChangesAsync(Ct);
        return order.Id;
    }

    private static async Task<(long, DateTime)> VersionAsync(TenantDbContext db, Guid order)
    {
        var row = await db.Orders.AsNoTracking().Where(o => o.Id == order).Select(o => new { o.ChangeVersion, o.UpdatedAt }).SingleAsync(Ct);
        return (row.ChangeVersion, row.UpdatedAt);
    }

    private static async Task<List<string>> TablesAsync(TenantDbContext db) =>
        await db.Database.SqlQuery<string>($"SELECT [name] AS [Value] FROM sys.tables WHERE [name] LIKE N'OrderRefund%'").OrderBy(name => name).ToListAsync(Ct);

    private sealed class Clock(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }
}
