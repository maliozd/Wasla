using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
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
/// statements of the Worker and the screens, and two Workers that read the same new request at once.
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

        var reader = new OrderRefundReader(database.Instance("Reader"), new Clock(Now), NullLogger<OrderRefundReader>.Instance);
        Assert.Equal(order, Assert.Single((await reader.GetWaitingAsync(Guid.Empty, Ct))!, n => n.OrderId == order).OrderId);
        Assert.Single((await reader.GetStatesAsync(Guid.Empty, [order], Ct))!);
        Assert.Equal(["Künefe"], Assert.Single((await reader.GetForOrderAsync(Guid.Empty, order, Ct))!).Items.Select(i => i.ProductName));

        await db.Orders.Where(o => o.Id == order).ExecuteUpdateAsync(s => s.SetProperty(o => o.DeliveredAt, Now.AddDays(-31)).SetProperty(o => o.CreatedAtPlatform, Now.AddDays(-31)), Ct);
        await Wasla.Infrastructure.CustomerData.OrderCustomerDataRemover.RemoveDueAsync(db, Now, () => true, TimeSpan.Zero, NullLogger.Instance, Ct);
        await RecordAsync(Request("whole"), Now.AddMinutes(10));

        var item = await db.OrderRefundItems.AsNoTracking().SingleAsync(i => i.ExternalItemId == "piece-whole", Ct);
        Assert.Equal((null, null, "Künefe"), (item.CustomerNote, item.CustomerPhotosJson, item.ProductName));
    }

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
