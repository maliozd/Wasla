using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Wasla.Domain.Enums;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-201 migration on a real SQL Server (a throwaway database, see <see cref="SqlServerTenantDatabase"/>): it only adds
/// nullable columns, leaves the times of every order stored before it as they are with an unknown source, and can be
/// reverted and applied again without touching the older times.
/// </summary>
public sealed class OrderMilestoneSourcesMigrationSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string PreviousMigration = "20261227014925_AddOrderAddressParts";
    private const string SourcesMigration = "20261227115657_AddOrderMilestoneSources";
    private static readonly DateTime Accepted = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Delivered = new(2026, 12, 20, 12, 40, 0, DateTimeKind.Utc);
    private static readonly string[] Columns =
    [
        "AcceptedAtSource int 1",
        "CancelledAtSource int 1",
        "DeliveredAtSource int 1",
        "OnTheWayAt datetime2 1",
        "OnTheWayAtSource int 1",
        "ReadyAt datetime2 1",
        "ReadyAtSource int 1"
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OrdersStoredBeforeTheMigration_KeepTheirTimes_WithUnknownSources_AndItReverts()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Empty(await ColumnsAsync(db));
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [Orders] ([Id], [Platform], [ExternalOrderId], [ExternalOrderCode], [IdempotencyKey], [InternalStatus],
                [PlatformStatus], [CustomerName], [CustomerPhone], [CustomerAddress], [TotalAmount], [DeliveryFee], [ServiceFee],
                [PaymentMethod], [PaymentStatus], [ReceivedAt], [AcceptedAt], [DeliveredAt], [RawPayloadJson], [CreatedAt], [UpdatedAt], [ChangeVersion])
            VALUES ({id}, {(int)FoodPlatform.TrendyolYemek}, 'legacy-1', 'ty-1', 'legacy-1', {(int)OrderStatus.Delivered},
                'Delivered', 'Test', '', '', 110, 0, 0, 0, 0, {Accepted}, {Accepted}, {Delivered}, '', {Accepted}, {Delivered}, 3);
            """, Ct);

        await migrator.MigrateAsync(SourcesMigration, Ct);
        Assert.Equal(Columns, await ColumnsAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        await AssertLegacyOrderAsync(db, id);

        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Empty(await ColumnsAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Equal(Columns, await ColumnsAsync(db));
        await AssertLegacyOrderAsync(db, id);
    }

    private static async Task AssertLegacyOrderAsync(Wasla.Infrastructure.Persistence.Tenant.TenantDbContext db, Guid id)
    {
        var stored = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct);
        Assert.Equal((Accepted, Delivered, 3L), (stored.AcceptedAt, stored.DeliveredAt, stored.ChangeVersion));
        Assert.Equal((null, null, null), (stored.ReadyAt, stored.OnTheWayAt, stored.CancelledAt));
        Assert.All(
            new[] { stored.AcceptedAtSource, stored.ReadyAtSource, stored.OnTheWayAtSource, stored.DeliveredAtSource, stored.CancelledAtSource },
            source => Assert.Null(source));
    }

    /// <summary>Name, type and nullability of the new columns on Orders.</summary>
    private static async Task<List<string>> ColumnsAsync(DbContext db)
    {
        var columns = await db.Database
            .SqlQuery<string>($"""
                SELECT c.[name] + ' ' + t.[name] + ' ' + CAST(c.[is_nullable] AS varchar(1)) AS [Value]
                FROM sys.columns c JOIN sys.types t ON t.[user_type_id] = c.[user_type_id]
                WHERE c.[object_id] = OBJECT_ID(N'Orders')
                  AND (c.[name] LIKE N'%AtSource' OR c.[name] IN (N'ReadyAt', N'OnTheWayAt'))
                """)
            .ToListAsync(Ct);
        return columns.Order(StringComparer.Ordinal).ToList();
    }
}
