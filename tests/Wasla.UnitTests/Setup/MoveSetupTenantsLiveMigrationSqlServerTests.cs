using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Setup;

/// <summary>
/// The one-time move of tenants out of Setup (WAS-47) on a real SQL Server (a throwaway database, see
/// <see cref="SqlServerTenantDatabase"/>). Each case is one tenant database just before the migration.
/// </summary>
public sealed class MoveSetupTenantsLiveMigrationSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string PreviousMigration = "AddCourierPhoneNumber";
    private const string Migration = "MoveSetupTenantsLive";
    private const string Template = """{"showCustomerPhone":false}""";
    private static readonly DateTime Saved = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(TenantOperationalMode.Setup, true, true, false, false)]
    [InlineData(TenantOperationalMode.Setup, true, false, false, false)]
    [InlineData(TenantOperationalMode.Setup, false, false, false, false)]
    [InlineData(TenantOperationalMode.Live, true, true, true, true)]
    [InlineData(TenantOperationalMode.Live, false, false, false, false)]
    public async Task ATenantInSetup_GoesLiveWithItsAutomationsOff_AndALiveOneKeepsItsOwn(
        TenantOperationalMode mode, bool autoApprove, bool autoReceipt, bool approveAfter, bool receiptAfter)
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration, Ct);
        await db.TenantOperationalSettings.ExecuteDeleteAsync(Ct);
        // Not through the model: it also has the columns later migrations add, which this schema does not.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [TenantOperationalSettings] ([Id], [OperationalMode], [AutoApproveNewOrders], [AutoPrintReceiptOnAutoApprove],
                [ReceiptPrintCopyCount], [ReceiptTemplateSettingsJson], [SetupGuidanceCompletedAtUtc], [OrderNumbering],
                [OrderNumberingUntilChange], [CreatedAt], [UpdatedAt])
            VALUES ({TenantOperationalModes.SettingsId}, {(int)mode}, {autoApprove}, {autoReceipt}, 2, {Template}, {Saved},
                {(int)OrderNumberingMode.RestartDaily}, {(int)OrderNumberingMode.KeepCounting}, {Saved}, {Saved});
            """, Ct);

        await migrator.MigrateAsync(Migration, Ct);

        var moved = await StoredAsync(db);
        Assert.Equal((TenantOperationalMode.Live, approveAfter, receiptAfter),
            (moved.OperationalMode, moved.AutoApproveNewOrders, moved.AutoPrintReceiptOnAutoApprove));
        Assert.Equal((2, Template, Saved, OrderNumberingMode.RestartDaily, Saved),
            (moved.ReceiptPrintCopyCount, moved.ReceiptTemplateSettingsJson, moved.SetupGuidanceCompletedAtUtc, moved.OrderNumbering, moved.CreatedAt));
        Assert.Equal(mode == TenantOperationalMode.Setup, moved.UpdatedAt > Saved);

        // Reverting leaves the restaurant working, and a second run finds nothing to move.
        await migrator.MigrateAsync(PreviousMigration, Ct);
        await migrator.MigrateAsync(Migration, Ct);
        var again = await StoredAsync(db);
        Assert.Equal((moved.OperationalMode, moved.AutoApproveNewOrders, moved.AutoPrintReceiptOnAutoApprove, moved.UpdatedAt),
            (again.OperationalMode, again.AutoApproveNewOrders, again.AutoPrintReceiptOnAutoApprove, again.UpdatedAt));
    }

    [Fact]
    public async Task ATenantWithoutASettingsRow_GetsNone_AndIsLiveWithNothingOn()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration, Ct);
        await db.TenantOperationalSettings.ExecuteDeleteAsync(Ct);

        await migrator.MigrateAsync(Migration, Ct);

        Assert.Equal(0, await db.TenantOperationalSettings.CountAsync(Ct));
        var status = await TenantOperationalModes.ReadAutomationStatusAsync(db, Ct);
        Assert.Equal((false, false), (status.AutoApproveConfigured, status.AutoReceiptConfigured));
    }

    /// <summary>The columns this migration's schema has; the whole entity would also ask for later ones.</summary>
    private static async Task<TenantOperationalSettings> StoredAsync(Wasla.Infrastructure.Persistence.Tenant.TenantDbContext db) =>
        await db.TenantOperationalSettings.AsNoTracking()
            .Select(s => new TenantOperationalSettings
            {
                OperationalMode = s.OperationalMode,
                AutoApproveNewOrders = s.AutoApproveNewOrders,
                AutoPrintReceiptOnAutoApprove = s.AutoPrintReceiptOnAutoApprove,
                ReceiptPrintCopyCount = s.ReceiptPrintCopyCount,
                ReceiptTemplateSettingsJson = s.ReceiptTemplateSettingsJson,
                SetupGuidanceCompletedAtUtc = s.SetupGuidanceCompletedAtUtc,
                OrderNumbering = s.OrderNumbering,
                CreatedAt = s.CreatedAt,
                UpdatedAt = s.UpdatedAt
            })
            .SingleAsync(Ct);
}
