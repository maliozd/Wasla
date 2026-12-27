using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// The meal card columns (WAS-354) on a real SQL Server (a throwaway database, see <see cref="SqlServerTenantDatabase"/>):
/// the migration only adds two nullable columns, an order stored before it has neither value (its payload is not read), and
/// it can be reverted and applied again.
/// </summary>
public sealed class OrderMealCardMigrationSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string PreviousMigration = "AddOrderMilestoneSources";
    private const string Migration = "20261227141211_AddOrderMealCard";
    private static readonly string[] Columns = ["MealCardBrand int 1", "MealCardForm int 1"];
    private static readonly DateTime Imported = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OrdersStoredBeforeTheMigration_NameNoCard_AndItReverts()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Empty(await ColumnsAsync(db));
        var id = Guid.NewGuid();
        const string payload = """{"payment":{"paymentType":"PAY_WITH_ON_DELIVERY","onDelivery":{"paymentType":"MULTINET_CARD"}}}""";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [Orders] ([Id], [Platform], [ExternalOrderId], [ExternalOrderCode], [IdempotencyKey], [InternalStatus],
                [PlatformStatus], [CustomerName], [CustomerPhone], [CustomerAddress], [TotalAmount], [DeliveryFee], [ServiceFee],
                [PaymentMethod], [PaymentStatus], [ReceivedAt], [RawPayloadJson], [CreatedAt], [UpdatedAt], [ChangeVersion], [IsPreOrder])
            VALUES ({id}, {(int)FoodPlatform.TrendyolYemek}, 'legacy-card', '9876543210', 'legacy-card', {(int)OrderStatus.New},
                'Created', 'Test', '', 'Test', 110, 0, 0, {(int)PaymentMethod.Unknown}, {(int)PaymentStatus.Pending}, {Imported}, {payload}, {Imported}, {Imported}, 1, 0);
            """, Ct);

        await migrator.MigrateAsync(Migration, Ct);
        Assert.Equal(Columns, await ColumnsAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        var stored = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct);
        Assert.Equal((PaymentMethod.Unknown, null, null), (stored.PaymentMethod, stored.MealCardBrand, stored.MealCardForm));

        await db.Orders.Where(o => o.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.PaymentMethod, PaymentMethod.MealCard)
            .SetProperty(o => o.MealCardBrand, MealCardBrand.Multinet)
            .SetProperty(o => o.MealCardForm, MealCardForm.Card), Ct);
        var reader = new OrderReadService(database.Instance("mealcard"), TimeProvider.System, NullLogger<OrderReadService>.Instance);
        var read = (await reader.GetByIdAsync(Guid.NewGuid(), id, Ct))!;
        Assert.Equal((PaymentMethod.MealCard, MealCardBrand.Multinet, MealCardForm.Card), (read.PaymentMethod, read.MealCardBrand, read.MealCardForm));

        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Empty(await ColumnsAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Equal(Columns, await ColumnsAsync(db));
        Assert.Null((await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct)).MealCardBrand);
        await db.Orders.Where(o => o.Id == id).ExecuteDeleteAsync(Ct);
    }

    /// <summary>Name, type and nullability of the new columns that exist.</summary>
    private static async Task<List<string>> ColumnsAsync(DbContext db) => await db.Database
        .SqlQuery<string>($"""
            SELECT c.[name] + ' ' + t.[name] + ' ' + CAST(c.[is_nullable] AS varchar(1)) AS [Value]
            FROM sys.columns c JOIN sys.types t ON t.[user_type_id] = c.[user_type_id]
            WHERE c.[object_id] = OBJECT_ID(N'Orders') AND c.[name] IN (N'MealCardBrand', N'MealCardForm')
            """)
        .OrderBy(c => c)
        .ToListAsync(Ct);
}
