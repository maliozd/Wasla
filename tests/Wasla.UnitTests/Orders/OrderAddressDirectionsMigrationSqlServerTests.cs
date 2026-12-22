using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Wasla.Domain.Enums;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-330 migration on a real SQL Server (a throwaway database, see <see cref="SqlServerTenantDatabase"/>): it only adds
/// two nullable columns with the model's lengths, leaves every order stored before it without directions or a call code
/// (nothing is read from the stored payload or backfilled), keeps those orders' address, and can be reverted and applied
/// again.
/// </summary>
public sealed class OrderAddressDirectionsMigrationSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string PreviousMigration = "20261222060824_AddOrderPickupAndProviderCall";
    private const string DirectionsMigration = "20261222093740_AddOrderAddressDirectionsAndCallCode";
    private static readonly DateTime Imported = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OrdersStoredBeforeTheMigration_HaveNoDirections_AndItReverts()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync(PreviousMigration, Ct);
        // A payload that carries directions and a pin code: the migration must not read it.
        var before = await InsertLegacyOrderAsync(db, "legacy-1");

        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Contains(DirectionsMigration, await db.Database.GetAppliedMigrationsAsync(Ct));
        Assert.Equal(["CustomerAddressDirections:nvarchar:1000:1", "CustomerCallCode:nvarchar:64:1"], await ColumnsAsync(db));

        db.ChangeTracker.Clear();
        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == before, Ct);
        Assert.Null(order.CustomerAddressDirections);
        Assert.Null(order.CustomerCallCode);
        Assert.Equal("Kontrat Sokak 1", order.CustomerAddress);

        // The longest values the model allows fit.
        Assert.Equal(1, await db.Orders.Where(o => o.Id == before).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.CustomerAddressDirections, new string('d', 500))
            .SetProperty(o => o.CustomerCallCode, new string('7', 32)), Ct));

        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Empty(await ColumnsAsync(db));
        Assert.Equal(1, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM [Orders]").SingleAsync(Ct));

        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Equal(["CustomerAddressDirections:nvarchar:1000:1", "CustomerCallCode:nvarchar:64:1"], await ColumnsAsync(db));
        db.ChangeTracker.Clear();
        Assert.Null((await db.Orders.AsNoTracking().SingleAsync(o => o.Id == before, Ct)).CustomerAddressDirections);
    }

    /// <summary>Name, type, byte length and nullability of the new columns on Orders.</summary>
    private static async Task<List<string>> ColumnsAsync(DbContext db)
    {
        var columns = await db.Database
            .SqlQuery<string>($"""
                SELECT c.[name] + ':' + t.[name] + ':' + CAST(c.[max_length] AS varchar(10)) + ':' + CAST(c.[is_nullable] AS varchar(1)) AS [Value]
                FROM sys.columns c JOIN sys.types t ON t.[user_type_id] = c.[user_type_id]
                WHERE c.[object_id] = OBJECT_ID(N'Orders') AND c.[name] IN (N'CustomerAddressDirections', N'CustomerCallCode')
                """)
            .ToListAsync(Ct);
        return columns.Order(StringComparer.Ordinal).ToList();
    }

    private static async Task<Guid> InsertLegacyOrderAsync(DbContext db, string externalId)
    {
        var id = Guid.NewGuid();
        const string payload = """{"address":{"address1":"Kontrat Sokak 1","addressDescription":"Arka kapı","pinCode":"673985557"}}""";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [Orders] ([Id], [Platform], [ExternalOrderId], [ExternalOrderCode], [IdempotencyKey], [InternalStatus],
                [PlatformStatus], [CustomerName], [CustomerPhone], [CustomerAddress], [TotalAmount], [DeliveryFee], [ServiceFee],
                [PaymentMethod], [PaymentStatus], [ReceivedAt], [RawPayloadJson], [CreatedAt], [UpdatedAt], [ChangeVersion])
            VALUES ({id}, {(int)FoodPlatform.TrendyolYemek}, {externalId}, {externalId}, {externalId}, {(int)OrderStatus.Preparing},
                'Picking', 'Test', '0212 365 34 03', 'Kontrat Sokak 1', 100, 0, 0, 0, 0, {Imported}, {payload}, {Imported}, {Imported}, 1);
            """, Ct);
        return id;
    }
}
