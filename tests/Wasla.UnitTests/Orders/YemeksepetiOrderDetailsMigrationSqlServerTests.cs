using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// The Yemeksepeti order details on a real SQL Server (a throwaway database, see <see cref="SqlServerTenantDatabase"/>):
/// the migration only adds columns, an order stored before it is not a pre-order and has none of the values (its payload
/// is not read), the reads run, and it can be reverted and applied again. The same for the discount, added after it.
/// </summary>
public sealed class YemeksepetiOrderDetailsMigrationSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string PreviousMigration = "AddWaslaOrderNumber";
    private const string DetailsMigration = "20261226102845_AddYemeksepetiOrderDetails";
    private const string DiscountMigration = "20261226174139_AddOrderDiscountAmount";
    private static readonly DateTime Imported = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string[] Columns =
    [
        "OrderItems.UnavailabilityHandling int 4 1",
        "Orders.CourierPickupAt datetime2 8 1",
        "Orders.CustomerDoorCode nvarchar 510 1",
        "Orders.ExpectedDeliveryAt datetime2 8 1",
        "Orders.IsPreOrder bit 1 0",
        "Orders.VatAmount decimal 9 1"
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OrdersStoredBeforeTheMigration_HaveNoDetails_AndItReverts()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Empty(await ColumnsAsync(db));
        var id = await InsertAsync(db, "legacy-1", """{"preOrder":true,"shortCode":"417","price":{"vatTotal":"10.00"}}""");

        await migrator.MigrateAsync(DetailsMigration, Ct);
        Assert.Equal(Columns, await ColumnsAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        var stored = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct);
        Assert.False(stored.IsPreOrder);
        Assert.Null(stored.ExpectedDeliveryAt);
        Assert.Null(stored.CourierPickupAt);
        Assert.Null(stored.CustomerDoorCode);
        Assert.Null(stored.VatAmount);
        Assert.Null(stored.ShortOrderCode);

        var wanted = new DateTime(2026, 12, 27, 16, 30, 0, DateTimeKind.Utc);
        await db.Orders.Where(o => o.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.IsPreOrder, true)
            .SetProperty(o => o.ExpectedDeliveryAt, wanted)
            .SetProperty(o => o.CustomerDoorCode, new string('9', 255))
            .SetProperty(o => o.VatAmount, 10.005m), Ct);
        var reader = new OrderReadService(database.Instance("details"), TimeProvider.System, NullLogger<OrderReadService>.Instance);
        var row = Assert.Single((await reader.GetListAsync(Guid.NewGuid(), null, null, null, null, null, null, 1, 25, null, Ct)).Items);
        Assert.True(row.IsPreOrder);
        Assert.Equal(wanted, row.RequestedTime!.AtUtc);
        Assert.Equal(255, (await reader.GetByIdAsync(Guid.NewGuid(), id, Ct))!.CustomerDoorCode!.Length);
        Assert.True((await reader.GetLiveScreenSnapshotAsync(Guid.NewGuid(), Ct)).Orders.Single(o => o.Id == id).IsPreOrder);

        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Empty(await ColumnsAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Equal(Columns, await ColumnsAsync(db));
        Assert.False((await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct)).IsPreOrder);
        await db.Orders.Where(o => o.Id == id).ExecuteDeleteAsync(Ct);
    }

    [Fact]
    public async Task OrdersStoredBeforeTheDiscountMigration_HaveNoDiscount_AndItReverts()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(DetailsMigration, Ct);
        Assert.Empty(await DiscountColumnAsync(db));
        var id = await InsertAsync(db, "legacy-2", """{"discounts":[{"name":"Kampanya","amount":"10.00"}]}""");

        await migrator.MigrateAsync(DiscountMigration, Ct);
        Assert.Equal(["decimal 9 1"], await DiscountColumnAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Null((await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct)).DiscountAmount);

        await db.Orders.Where(o => o.Id == id).ExecuteUpdateAsync(s => s.SetProperty(o => o.DiscountAmount, 10.005m), Ct);
        Assert.Equal(10.01m, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct)).DiscountAmount);
        var reader = new OrderReadService(database.Instance("discount"), TimeProvider.System, NullLogger<OrderReadService>.Instance);
        Assert.Equal(110m, (await reader.GetByIdAsync(Guid.NewGuid(), id, Ct))!.TotalAmount);

        await migrator.MigrateAsync(DetailsMigration, Ct);
        Assert.Empty(await DiscountColumnAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Null((await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct)).DiscountAmount);
        await db.Orders.Where(o => o.Id == id).ExecuteDeleteAsync(Ct);
    }

    private static async Task<Guid> InsertAsync(DbContext db, string externalId, string payload)
    {
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [Orders] ([Id], [Platform], [ExternalOrderId], [ExternalOrderCode], [IdempotencyKey], [InternalStatus],
                [PlatformStatus], [CustomerName], [CustomerPhone], [CustomerAddress], [TotalAmount], [DeliveryFee], [ServiceFee],
                [PaymentMethod], [PaymentStatus], [ReceivedAt], [RawPayloadJson], [CreatedAt], [UpdatedAt], [ChangeVersion])
            VALUES ({id}, {(int)FoodPlatform.Yemeksepeti}, {externalId}, 'ys-1', {externalId}, {(int)OrderStatus.New},
                'RECEIVED', 'Test', '', 'Test', 110, 0, 0, 0, 0, {Imported}, {payload}, {Imported}, {Imported}, 1);
            """, Ct);
        return id;
    }

    /// <summary>Type, byte length and nullability of the discount column, when it exists.</summary>
    private static Task<List<string>> DiscountColumnAsync(DbContext db) => db.Database
        .SqlQuery<string>($"""
            SELECT t.[name] + ' ' + CAST(c.[max_length] AS varchar(10)) + ' ' + CAST(c.[is_nullable] AS varchar(1)) AS [Value]
            FROM sys.columns c JOIN sys.types t ON t.[user_type_id] = c.[user_type_id]
            WHERE c.[object_id] = OBJECT_ID(N'Orders') AND c.[name] = N'DiscountAmount'
            """)
        .ToListAsync(Ct);

    /// <summary>Table, name, type, byte length and nullability of the new columns that exist.</summary>
    private static async Task<List<string>> ColumnsAsync(DbContext db) => await db.Database
        .SqlQuery<string>($"""
            SELECT OBJECT_NAME(c.[object_id]) + '.' + c.[name] + ' ' + t.[name] + ' ' + CAST(c.[max_length] AS varchar(10)) + ' ' + CAST(c.[is_nullable] AS varchar(1)) AS [Value]
            FROM sys.columns c JOIN sys.types t ON t.[user_type_id] = c.[user_type_id]
            WHERE (c.[object_id] = OBJECT_ID(N'Orders') AND c.[name] IN (N'IsPreOrder', N'ExpectedDeliveryAt', N'CourierPickupAt', N'CustomerDoorCode', N'VatAmount'))
                OR (c.[object_id] = OBJECT_ID(N'OrderItems') AND c.[name] = N'UnavailabilityHandling')
            """)
        .OrderBy(c => c)
        .ToListAsync(Ct);
}
