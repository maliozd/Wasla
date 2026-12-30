using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Deliveries;

/// <summary>
/// WAS-373 migration on a real SQL Server (a throwaway database, see <see cref="SqlServerTenantDatabase"/>): it adds four
/// empty tables, changes no stored order, and can be reverted and applied again.
/// </summary>
public sealed class CourierDeliveriesMigrationSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string Migration = "AddCourierDeliveries";
    private static readonly DateTime Received = new(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string[] Tables = ["Couriers", "Deliveries", "DeliveryEvents", "DeliveryTrips"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheMigration_AddsFourEmptyTables_AndReverts_WithoutTouchingAnOrder()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();
        var all = db.Database.GetMigrations().ToList();
        var previous = all[all.FindIndex(m => m.EndsWith(Migration, StringComparison.Ordinal)) - 1];
        var columns = await OrderColumnsAsync(db);

        await migrator.MigrateAsync(previous, Ct);
        Assert.Empty(await TablesAsync(db));
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [Orders] ([Id], [Platform], [ExternalOrderId], [ExternalOrderCode], [IdempotencyKey], [InternalStatus],
                [PlatformStatus], [CustomerName], [CustomerPhone], [CustomerAddress], [TotalAmount], [DeliveryFee], [ServiceFee],
                [PaymentMethod], [PaymentStatus], [ReceivedAt], [RawPayloadJson], [CreatedAt], [UpdatedAt], [ChangeVersion])
            VALUES ({id}, {(int)FoodPlatform.Yemeksepeti}, 'before-1', 'ys-1', 'before-1', {(int)OrderStatus.OnTheWay},
                'DISPATCHED', 'Test', '', '', 110, 0, 0, 0, 0, {Received}, '', {Received}, {Received}, 3);
            """, Ct);

        for (var time = 0; time < 2; time++)
        {
            await migrator.MigrateAsync(cancellationToken: Ct);
            Assert.Equal(Tables, await TablesAsync(db));
            Assert.Equal(columns, await OrderColumnsAsync(db));
            Assert.Equal((0, 0), (await db.Couriers.CountAsync(Ct), await db.Deliveries.CountAsync(Ct)));
            var order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct);
            Assert.Equal((OrderStatus.OnTheWay, 3L, Received), (order.InternalStatus, order.ChangeVersion, order.UpdatedAt));

            await migrator.MigrateAsync(previous, Ct);
            Assert.Empty(await TablesAsync(db));
        }

        await migrator.MigrateAsync(cancellationToken: Ct);
    }

    private static async Task<List<string>> TablesAsync(TenantDbContext db) =>
        await db.Database
            .SqlQuery<string>($"SELECT [name] AS [Value] FROM sys.tables WHERE [name] LIKE N'Deliver%' OR [name] = N'Couriers'")
            .OrderBy(name => name)
            .ToListAsync(Ct);

    private static async Task<List<string>> OrderColumnsAsync(TenantDbContext db) =>
        await db.Database
            .SqlQuery<string>($"SELECT [name] AS [Value] FROM sys.columns WHERE [object_id] = OBJECT_ID(N'Orders')")
            .OrderBy(name => name)
            .ToListAsync(Ct);
}
