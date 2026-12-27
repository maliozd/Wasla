using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Wasla.Domain.Enums;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-365 migration on a real SQL Server (a throwaway database, see <see cref="SqlServerTenantDatabase"/>): it only adds
/// nullable columns, leaves every order stored before it without address parts (its payload is not read), and can be
/// reverted and applied again.
/// </summary>
public sealed class OrderAddressPartsMigrationSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string PreviousMigration = "20261226174139_AddOrderDiscountAmount";
    private const string PartsMigration = "20261227014925_AddOrderAddressParts";
    private static readonly DateTime Imported = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string[] Columns =
    [
        "CustomerAddressArea nvarchar 400 1",
        "CustomerAddressBuilding nvarchar 510 1",
        "CustomerAddressCity nvarchar 400 1",
        "CustomerAddressEntrance nvarchar 128 1",
        "CustomerAddressFlat nvarchar 128 1",
        "CustomerAddressFloor nvarchar 128 1",
        "CustomerAddressHouseNumber nvarchar 128 1",
        "CustomerAddressLatitude decimal 5 1",
        "CustomerAddressLongitude decimal 5 1",
        "CustomerAddressMainArea nvarchar 400 1",
        "CustomerAddressMapUrl nvarchar 2000 1",
        "CustomerAddressPostcode nvarchar 128 1",
        "CustomerAddressStreet nvarchar 600 1"
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OrdersStoredBeforeTheMigration_HaveNoAddressParts_AndItReverts()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Empty(await ColumnsAsync(db));
        var id = Guid.NewGuid();
        const string payload = """{"delivery":{"address":{"street":"Örnek Cd.","number":"5","latitude":40.1,"longitude":29.5}}}""";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [Orders] ([Id], [Platform], [ExternalOrderId], [ExternalOrderCode], [IdempotencyKey], [InternalStatus],
                [PlatformStatus], [CustomerName], [CustomerPhone], [CustomerAddress], [TotalAmount], [DeliveryFee], [ServiceFee],
                [PaymentMethod], [PaymentStatus], [ReceivedAt], [RawPayloadJson], [CreatedAt], [UpdatedAt], [ChangeVersion])
            VALUES ({id}, {(int)FoodPlatform.Yemeksepeti}, 'legacy-1', 'ys-1', 'legacy-1', {(int)OrderStatus.New},
                'RECEIVED', 'Test', '', N'Örnek Cd. 5', 110, 0, 0, 0, 0, {Imported}, {payload}, {Imported}, {Imported}, 1);
            """, Ct);

        await migrator.MigrateAsync(PartsMigration, Ct);
        Assert.Equal(Columns, await ColumnsAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        var stored = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct);
        Assert.Equal("Örnek Cd. 5", stored.CustomerAddress);
        Assert.Equal((null, null, null, null), (stored.CustomerAddressStreet, stored.CustomerAddressHouseNumber, stored.CustomerAddressLatitude, stored.CustomerAddressLongitude));

        // The longest text and the largest coordinates the model allows fit, with all six decimals.
        Assert.Equal(1, await db.Orders.Where(o => o.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.CustomerAddressStreet, new string('s', 300))
            .SetProperty(o => o.CustomerAddressLatitude, -90m)
            .SetProperty(o => o.CustomerAddressLongitude, 179.123456m), Ct));
        var filled = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct);
        Assert.Equal((-90m, 179.123456m), (filled.CustomerAddressLatitude, filled.CustomerAddressLongitude));

        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Empty(await ColumnsAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Equal(Columns, await ColumnsAsync(db));
        Assert.Null((await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct)).CustomerAddressStreet);
    }

    /// <summary>Name, type, byte length and nullability of the new columns on Orders.</summary>
    private static async Task<List<string>> ColumnsAsync(DbContext db)
    {
        var columns = await db.Database
            .SqlQuery<string>($"""
                SELECT c.[name] + ' ' + t.[name] + ' ' + CAST(c.[max_length] AS varchar(10)) + ' ' + CAST(c.[is_nullable] AS varchar(1)) AS [Value]
                FROM sys.columns c JOIN sys.types t ON t.[user_type_id] = c.[user_type_id]
                WHERE c.[object_id] = OBJECT_ID(N'Orders') AND c.[name] LIKE N'CustomerAddress_%' AND c.[name] <> N'CustomerAddressDirections'
                """)
            .ToListAsync(Ct);
        return columns.Order(StringComparer.Ordinal).ToList();
    }
}
