using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Wasla.Infrastructure.Services;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// The preparation time column (WAS-356) on a real SQL Server (a throwaway database, see <see cref="SqlServerTenantDatabase"/>):
/// one nullable column, so a stored settings row has none chosen and keeps its other settings, and it can be reverted and
/// applied again.
/// </summary>
public sealed class TrendyolGoPreparationMinutesMigrationSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string PreviousMigration = "AddCatalogProductPhotos";
    private const string Migration = "AddTrendyolGoPreparationMinutes";
    private static readonly string[] Column = ["int 1"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AStoredSettingsRow_HasNoneChosen_AndKeepsTheRest_AndItReverts()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Empty(await ColumnAsync(db));
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM [TenantOperationalSettings];
            INSERT INTO [TenantOperationalSettings] ([Id], [AutoApproveNewOrders], [AutoPrintReceiptOnAutoApprove], [ReceiptPrintCopyCount],
                [OperationalMode], [OrderNumbering], [OrderNumberingUntilChange], [CreatedAt], [UpdatedAt])
            VALUES ({TenantOperationalModes.SettingsId}, 1, 1, 2, 0, 1, 1, SYSUTCDATETIME(), SYSUTCDATETIME());
            """, Ct);

        await migrator.MigrateAsync(Migration, Ct);
        Assert.Equal(Column, await ColumnAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        var stored = await db.TenantOperationalSettings.AsNoTracking().SingleAsync(Ct);
        Assert.Equal((true, true, 2, null), (stored.AutoApproveNewOrders, stored.AutoPrintReceiptOnAutoApprove, stored.ReceiptPrintCopyCount, stored.TrendyolGoPreparationMinutes));

        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Empty(await ColumnAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Equal(Column, await ColumnAsync(db));
    }

    /// <summary>Type and nullability of the column, when it exists.</summary>
    private static async Task<List<string>> ColumnAsync(DbContext db) => await db.Database
        .SqlQuery<string>($"""
            SELECT t.[name] + ' ' + CAST(c.[is_nullable] AS varchar(1)) AS [Value]
            FROM sys.columns c JOIN sys.types t ON t.[user_type_id] = c.[user_type_id]
            WHERE c.[object_id] = OBJECT_ID(N'TenantOperationalSettings') AND c.[name] = N'TrendyolGoPreparationMinutes'
            """)
        .ToListAsync(Ct);
}
