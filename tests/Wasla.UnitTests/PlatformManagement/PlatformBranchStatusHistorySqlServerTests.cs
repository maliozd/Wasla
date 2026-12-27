using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.PlatformManagement;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-282 on a real SQL Server (a throwaway database): several Workers and screens that read one branch at the same
/// moment leave one unbroken history, and the migration adds only its own table and reverts.
/// </summary>
public sealed class PlatformBranchStatusHistorySqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string PreviousMigration = "20261227115657_AddOrderMilestoneSources";
    private const string Migration = "20261227124836_AddPlatformBranchStatusPeriods";
    private static readonly DateTime Start = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SimultaneousReads_LeaveOneCurrentStretch_WithoutOverlapOrGap()
    {
        var connection = new PlatformConnection { Id = Guid.NewGuid(), Platform = FoodPlatform.TrendyolYemek, StoreId = "race" };
        const int Readers = 6;

        for (var round = 0; round < 12; round++)
        {
            // Every round changes the state; the readers see it within the same second.
            var status = round % 2 == 0 ? PlatformTargetStatus.Open : PlatformTargetStatus.Closed;
            var at = Start.AddMinutes(5 * round);
            using var barrier = new Barrier(Readers);
            await Task.WhenAll(Enumerable.Range(0, Readers).Select(reader => Task.Run(async () =>
            {
                await using var db = database.Open($"reader-{reader}");
                await db.Database.OpenConnectionAsync(Ct);
                barrier.SignalAndWait(Ct);
                await PlatformBranchStatusHistory.RecordAsync(db, connection, status, null, at.AddMilliseconds(reader), at, Ct);
            }, Ct)));
        }

        await using var check = database.Open();
        var stretches = await check.PlatformBranchStatusPeriods.AsNoTracking().Where(p => p.ConnectionId == connection.Id).OrderBy(p => p.StartedAt).ToListAsync(Ct);
        Assert.Equal(12, stretches.Count);
        Assert.True(stretches[^1].IsCurrent);
        Assert.Single(stretches, s => s.IsCurrent);
        for (var i = 1; i < stretches.Count; i++)
        {
            Assert.NotEqual(stretches[i - 1].Status, stretches[i].Status);
            Assert.Equal(stretches[i - 1].Until, stretches[i].StartedAt);
        }
    }

    [Fact]
    public async Task TheMigration_AddsOnlyItsTable_EnforcesItsRules_AndReverts()
    {
        await using var throwaway = new SqlServerTenantDatabase();
        await throwaway.InitializeAsync();
        await using var db = throwaway.Open();
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync(PreviousMigration, Ct);
        var before = await ColumnsAsync(db);
        await migrator.MigrateAsync(Migration, Ct);
        var all = await ColumnsAsync(db);
        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Equal(before, await ColumnsAsync(db));
        await migrator.MigrateAsync(cancellationToken: Ct);

        Assert.All(all.Except(before), column => Assert.StartsWith("PlatformBranchStatusPeriods.", column, StringComparison.Ordinal));
        Assert.Equal(11, all.Except(before).Count());
        Assert.Empty(before.Except(all));

        var connection = Guid.NewGuid();
        PlatformBranchStatusPeriod Row(PlatformTargetStatus status, DateTime until) => new()
        {
            ConnectionId = connection, Platform = FoodPlatform.Yemeksepeti, StoreId = "s", Status = status, StartedAt = Start, Until = until, IsCurrent = true
        };
        async Task RefusedAsync(PlatformBranchStatusPeriod row)
        {
            db.Add(row);
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
            db.ChangeTracker.Clear();
        }

        await RefusedAsync(Row(PlatformTargetStatus.Active, Start));
        await RefusedAsync(Row(PlatformTargetStatus.Open, Start.AddSeconds(-1)));
        db.Add(Row(PlatformTargetStatus.Open, Start));
        await db.SaveChangesAsync(Ct);
        await RefusedAsync(Row(PlatformTargetStatus.Closed, Start));
    }

    private static async Task<List<string>> ColumnsAsync(DbContext db) =>
        (await db.Database.SqlQuery<string>($"SELECT t.[name] + '.' + c.[name] AS [Value] FROM sys.tables t JOIN sys.columns c ON c.[object_id] = t.[object_id]").ToListAsync(Ct)).Order(StringComparer.Ordinal).ToList();
}
