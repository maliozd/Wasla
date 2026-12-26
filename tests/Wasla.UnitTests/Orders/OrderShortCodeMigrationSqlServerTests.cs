using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-353 on a real SQL Server (a throwaway database, see <see cref="SqlServerTenantDatabase"/>): the migration only adds
/// one nullable column, leaves the orders stored before it without a short code (their stored payload is not read), and
/// can be reverted and applied again. The Orders search by the code is run there too, for its SQL.
/// </summary>
public sealed class OrderShortCodeMigrationSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string PreviousMigration = "20261222231109_RemoveTenantOrderIntakeSetting";
    private const string ShortCodeMigration = "20261225161623_AddOrderShortCode";
    private static readonly DateTime Imported = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OrdersStoredBeforeTheMigration_HaveNoShortCode_AndItReverts()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync(PreviousMigration, Ct);
        var before = await InsertLegacyOrderAsync(db, "legacy-1", "1199521762");
        var partial = await InsertLegacyOrderAsync(db, "legacy-2", "90001E1777");

        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Contains(ShortCodeMigration, await db.Database.GetAppliedMigrationsAsync(Ct));
        Assert.Equal("nvarchar:64:1", await ColumnAsync(db));
        Assert.Null((await db.Orders.AsNoTracking().SingleAsync(o => o.Id == before, Ct)).ShortOrderCode);

        await db.Orders.Where(o => o.Id == before).ExecuteUpdateAsync(s => s.SetProperty(o => o.ShortOrderCode, "1E1"), Ct);
        var reader = new OrderReadService(database.Instance("search"), TimeProvider.System, NullLogger<OrderReadService>.Instance);
        foreach (var searchCustomerFields in new[] { true, false })
        {
            var found = await reader.GetListAsync(Guid.NewGuid(), null, null, null, null, "totalAmount", "desc", 1, 25, "1e1", Ct,
                searchCustomerFields: searchCustomerFields);
            // The partial match costs more, so the sort alone would list it first.
            Assert.Equal([before, partial], found.Items.Select(o => o.Id));
        }

        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Null(await ColumnAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Equal("nvarchar:64:1", await ColumnAsync(db));
        Assert.Equal(2, await db.Orders.CountAsync(o => o.ShortOrderCode == null, Ct));
    }

    /// <summary>Type, byte length and nullability of the new column; null while it does not exist.</summary>
    private static async Task<string?> ColumnAsync(DbContext db) => (await db.Database
        .SqlQuery<string>($"""
            SELECT t.[name] + ':' + CAST(c.[max_length] AS varchar(10)) + ':' + CAST(c.[is_nullable] AS varchar(1)) AS [Value]
            FROM sys.columns c JOIN sys.types t ON t.[user_type_id] = c.[user_type_id]
            WHERE c.[object_id] = OBJECT_ID(N'Orders') AND c.[name] = N'ShortOrderCode'
            """)
        .ToListAsync(Ct)).SingleOrDefault();

    private static async Task<Guid> InsertLegacyOrderAsync(DbContext db, string externalId, string number)
    {
        var id = Guid.NewGuid();
        var total = number.Contains("1E1", StringComparison.Ordinal) ? 200 : 100;
        const string payload = """{"orderCode":"047","orderNumber":"1199521762"}""";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [Orders] ([Id], [Platform], [ExternalOrderId], [ExternalOrderCode], [IdempotencyKey], [InternalStatus],
                [PlatformStatus], [CustomerName], [CustomerPhone], [CustomerAddress], [TotalAmount], [DeliveryFee], [ServiceFee],
                [PaymentMethod], [PaymentStatus], [ReceivedAt], [RawPayloadJson], [CreatedAt], [UpdatedAt], [ChangeVersion])
            VALUES ({id}, {(int)FoodPlatform.TrendyolYemek}, {externalId}, {number}, {externalId}, {(int)OrderStatus.Preparing},
                'Picking', 'Test', '0212 365 34 03', 'Kontrat Sokak 1', {total}, 0, 0, 0, 0, {Imported}, {payload}, {Imported}, {Imported}, 1);
            """, Ct);
        return id;
    }
}
