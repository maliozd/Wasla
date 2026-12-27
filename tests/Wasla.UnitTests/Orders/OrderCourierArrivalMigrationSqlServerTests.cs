using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Wasla.Domain.Enums;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// The courier's expected arrival (WAS-357) on a real SQL Server (a throwaway database, see <see cref="SqlServerTenantDatabase"/>):
/// the migration only adds three nullable columns, an order stored before it has none of them (its payload is not read), and
/// it can be reverted and applied again.
/// </summary>
public sealed class OrderCourierArrivalMigrationSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string PreviousMigration = "AddOrderMealCard";
    private const string Migration = "AddOrderCourierArrival";
    private static readonly string[] Columns = ["CourierArrivalEarliestAt datetime2 1", "CourierArrivalLatestAt datetime2 1", "CourierArrivalState int 1"];
    private static readonly DateTime Imported = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OrdersStoredBeforeTheMigration_HaveNoEstimate_AndItReverts()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Empty(await ColumnsAsync(db));
        var id = Guid.NewGuid();
        const string payload = """{"deliveryType":"GO","pickupEtaState":"SUCCESS","estimatedPickupTimeMin":1792142640000}""";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [Orders] ([Id], [Platform], [ExternalOrderId], [ExternalOrderCode], [IdempotencyKey], [InternalStatus],
                [PlatformStatus], [CustomerName], [CustomerPhone], [CustomerAddress], [TotalAmount], [DeliveryFee], [ServiceFee],
                [PaymentMethod], [PaymentStatus], [ReceivedAt], [RawPayloadJson], [CreatedAt], [UpdatedAt], [ChangeVersion], [IsPreOrder])
            VALUES ({id}, {(int)FoodPlatform.TrendyolYemek}, 'legacy-courier', '9876543210', 'legacy-courier', {(int)OrderStatus.Preparing},
                'Picking', 'Test', '', '', 110, 0, 0, 0, 0, {Imported}, {payload}, {Imported}, {Imported}, 1, 0);
            """, Ct);

        await migrator.MigrateAsync(Migration, Ct);
        Assert.Equal(Columns, await ColumnsAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        var stored = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct);
        Assert.Equal((null, null, null), (stored.CourierArrivalState, stored.CourierArrivalEarliestAt, stored.CourierArrivalLatestAt));

        // Milliseconds survive, so an unchanged estimate reads back as the same one.
        var at = Imported.AddMilliseconds(123);
        await db.Orders.Where(o => o.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.CourierArrivalState, OrderCourierArrivalState.Estimated)
            .SetProperty(o => o.CourierArrivalEarliestAt, at)
            .SetProperty(o => o.CourierArrivalLatestAt, at.AddMinutes(5)), Ct);
        Assert.Equal(at, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct)).CourierArrivalEarliestAt);

        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Empty(await ColumnsAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Equal(Columns, await ColumnsAsync(db));
        await db.Orders.Where(o => o.Id == id).ExecuteDeleteAsync(Ct);
    }

    /// <summary>WAS-376: the time of the newest waiting notice, one more nullable column.</summary>
    [Fact]
    public async Task TheWaitingNoticesTime_IsAddedAndReverts()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Migration, Ct);
        Assert.Empty(await WaitingColumnAsync(db));
        await migrator.MigrateAsync("AddOrderCourierWaitingNotice", Ct);
        Assert.Equal(["CourierWaitingNoticeAt datetime2 1"], await WaitingColumnAsync(db));
        await migrator.MigrateAsync(Migration, Ct);
        Assert.Empty(await WaitingColumnAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Equal(Columns, await ColumnsAsync(db));
    }

    private static async Task<List<string>> WaitingColumnAsync(DbContext db) => await db.Database
        .SqlQuery<string>($"""
            SELECT c.[name] + ' ' + t.[name] + ' ' + CAST(c.[is_nullable] AS varchar(1)) AS [Value]
            FROM sys.columns c JOIN sys.types t ON t.[user_type_id] = c.[user_type_id]
            WHERE c.[object_id] = OBJECT_ID(N'Orders') AND c.[name] = N'CourierWaitingNoticeAt'
            """)
        .ToListAsync(Ct);

    /// <summary>Name, type and nullability of the new columns that exist.</summary>
    private static async Task<List<string>> ColumnsAsync(DbContext db) => await db.Database
        .SqlQuery<string>($"""
            SELECT c.[name] + ' ' + t.[name] + ' ' + CAST(c.[is_nullable] AS varchar(1)) AS [Value]
            FROM sys.columns c JOIN sys.types t ON t.[user_type_id] = c.[user_type_id]
            WHERE c.[object_id] = OBJECT_ID(N'Orders') AND c.[name] LIKE N'CourierArrival%'
            """)
        .OrderBy(c => c)
        .ToListAsync(Ct);
}
