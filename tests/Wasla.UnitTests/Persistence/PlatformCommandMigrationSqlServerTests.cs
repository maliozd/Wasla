using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Persistence;

/// <summary>
/// The WAS-267 tenant migration on a real SQL Server (a throwaway database, see <see cref="SqlServerTenantDatabase"/>):
/// it adds <c>PlatformTargetStates</c> and <c>PlatformCommands</c> with their indexes and checks, changes no column,
/// index or constraint of any existing table, enforces its checks and unique indexes, and reverts and applies again.
/// </summary>
public sealed class PlatformCommandMigrationSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private const string PreviousMigration = "20261129204714_AddOrderAutomationState";
    private const string Migration = "20261201050441_AddPlatformTargetStatesAndCommands";
    private static readonly string[] NewTables = ["PlatformCommands", "PlatformTargetStates"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheMigration_AddsTwoTables_LeavesEveryOtherTableAsItWas_AndReverts()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync(PreviousMigration, Ct);
        var before = await SchemaAsync(db);
        Assert.DoesNotContain(before, IsNew);

        await migrator.MigrateAsync(Migration, Ct);
        var after = await SchemaAsync(db);
        var existingAfter = after.Where(row => !IsNew(row)).ToList();
        WriteComparison(before, existingAfter, after.Where(IsNew).ToList());
        Assert.Equal(before, existingAfter);
        Assert.Equal(
            Sorted(
                "column|PlatformCommands|ConnectionId|uniqueidentifier|16|False",
                "column|PlatformCommands|CreatedAt|datetime2|8|False",
                "column|PlatformCommands|DesiredVersion|int|4|False",
                "column|PlatformCommands|Id|uniqueidentifier|16|False",
                "column|PlatformCommands|IdempotencyKey|nvarchar|176|False",
                "column|PlatformCommands|LastError|nvarchar|1000|True",
                "column|PlatformCommands|LockedUntil|datetime2|8|True",
                "column|PlatformCommands|NextReadAt|datetime2|8|True",
                "column|PlatformCommands|Outcome|nvarchar|200|True",
                "column|PlatformCommands|ProviderStatusCode|int|4|True",
                "column|PlatformCommands|ProviderTargetId|nvarchar|256|False",
                "column|PlatformCommands|ReadBackAt|datetime2|8|True",
                "column|PlatformCommands|ReadBackStatus|int|4|True",
                "column|PlatformCommands|RequestedByUserId|uniqueidentifier|16|False",
                "column|PlatformCommands|Status|int|4|False",
                "column|PlatformCommands|StoreIdSnapshot|nvarchar|256|False",
                "column|PlatformCommands|SupplierIdSnapshot|nvarchar|128|True",
                "column|PlatformCommands|TargetKind|int|4|False",
                "column|PlatformCommands|TargetStatus|int|4|False",
                "column|PlatformCommands|UnknownAt|datetime2|8|True",
                "column|PlatformCommands|UpdatedAt|datetime2|8|False",
                "column|PlatformCommands|VerificationAttempts|int|4|False",
                "column|PlatformTargetStates|ConnectionId|uniqueidentifier|16|False",
                "column|PlatformTargetStates|CreatedAt|datetime2|8|False",
                "column|PlatformTargetStates|DesiredAt|datetime2|8|True",
                "column|PlatformTargetStates|DesiredByUserId|uniqueidentifier|16|True",
                "column|PlatformTargetStates|DesiredStatus|int|4|True",
                "column|PlatformTargetStates|DesiredVersion|int|4|False",
                "column|PlatformTargetStates|Id|uniqueidentifier|16|False",
                "column|PlatformTargetStates|ObservedAt|datetime2|8|True",
                "column|PlatformTargetStates|ObservedStatus|int|4|True",
                "column|PlatformTargetStates|ProviderTargetId|nvarchar|256|False",
                "column|PlatformTargetStates|Reconciliation|int|4|False",
                "column|PlatformTargetStates|StoreIdSnapshot|nvarchar|256|False",
                "column|PlatformTargetStates|TargetKind|int|4|False",
                "column|PlatformTargetStates|UpdatedAt|datetime2|8|False"),
            after.Where(row => IsNew(row) && row.StartsWith("column|", StringComparison.Ordinal)).ToList());
        Assert.Equal(
            Sorted(
                "index|PlatformCommands|IX_PlatformCommands_ConnectionId_TargetKind_ProviderTargetId|False||ConnectionId,TargetKind,ProviderTargetId",
                "index|PlatformCommands|IX_PlatformCommands_IdempotencyKey|True||IdempotencyKey",
                "index|PlatformCommands|IX_PlatformCommands_Status_NextReadAt|False||Status,NextReadAt",
                "index|PlatformCommands|PK_PlatformCommands|True||Id",
                "index|PlatformTargetStates|IX_PlatformTargetStates_ConnectionId_TargetKind_ProviderTargetId|True||ConnectionId,TargetKind,ProviderTargetId",
                "index|PlatformTargetStates|PK_PlatformTargetStates|True||Id"),
            after.Where(row => IsNew(row) && row.StartsWith("index|", StringComparison.Ordinal)).ToList());
        Assert.Equal(
            Sorted(
                "check|PlatformCommands|CK_PlatformCommands_DesiredVersion",
                "check|PlatformCommands|CK_PlatformCommands_ReadBack",
                "check|PlatformCommands|CK_PlatformCommands_Status",
                "check|PlatformCommands|CK_PlatformCommands_Target",
                "check|PlatformCommands|CK_PlatformCommands_VerificationAttempts",
                "check|PlatformTargetStates|CK_PlatformTargetStates_Desired",
                "check|PlatformTargetStates|CK_PlatformTargetStates_Observed",
                "check|PlatformTargetStates|CK_PlatformTargetStates_Reconciliation",
                "check|PlatformTargetStates|CK_PlatformTargetStates_Target"),
            after.Where(row => IsNew(row) && row.StartsWith("check|", StringComparison.Ordinal)).ToList());
        Assert.DoesNotContain(after, row => IsNew(row) && row.StartsWith("foreignkey|", StringComparison.Ordinal));

        await AssertRulesAsync(db);

        await migrator.MigrateAsync(PreviousMigration, Ct);
        Assert.Equal(before, await SchemaAsync(db));

        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Contains(Migration, await db.Database.GetAppliedMigrationsAsync(Ct));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
    }

    /// <summary>One valid row of each kind is stored; a product row without a request, a command for a status of the
    /// other kind and a repeated idempotency key are refused. Written in SQL against this migration's columns.</summary>
    private static async Task AssertRulesAsync(TenantDbContext db)
    {
        var connection = Guid.NewGuid();
        var user = Guid.NewGuid();
        var at = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        int store = (int)PlatformTargetKind.Store, product = (int)PlatformTargetKind.Product;
        int open = (int)PlatformTargetStatus.Open, closed = (int)PlatformTargetStatus.Closed, active = (int)PlatformTargetStatus.Active;
        int inSync = (int)PlatformTargetReconciliation.InSync, pending = (int)PlatformCommandStatus.Pending;

        // The observed status is always one of the row's own kind: Open for a store, Active for a product.
        Task<int> InsertStateAsync(int kind, string targetId, int? desired, int version, Guid? by, DateTime? desiredAt) =>
            db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO [PlatformTargetStates] ([Id], [ConnectionId], [TargetKind], [ProviderTargetId], [StoreIdSnapshot],
                    [DesiredStatus], [DesiredVersion], [DesiredByUserId], [DesiredAt], [ObservedStatus], [ObservedAt],
                    [Reconciliation], [CreatedAt], [UpdatedAt])
                VALUES ({Guid.NewGuid()}, {connection}, {kind}, {targetId}, 'store-1', {desired}, {version}, {by}, {desiredAt},
                    {(kind == store ? open : active)}, {at}, {inSync}, {at}, {at});
                """, Ct);

        Task<int> InsertCommandAsync(int kind, string targetId, int targetStatus, string key) =>
            db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO [PlatformCommands] ([Id], [ConnectionId], [TargetKind], [ProviderTargetId], [TargetStatus],
                    [DesiredVersion], [IdempotencyKey], [StoreIdSnapshot], [SupplierIdSnapshot], [Status], [RequestedByUserId],
                    [VerificationAttempts], [CreatedAt], [UpdatedAt])
                VALUES ({Guid.NewGuid()}, {connection}, {kind}, {targetId}, {targetStatus}, 1, {key}, 'store-1', 'supplier-1',
                    {pending}, {user}, 0, {at}, {at});
                """, Ct);

        // An observed-only branch and a product with its request; a command for each.
        Assert.Equal(1, await InsertStateAsync(store, "store-1", null, 0, null, null));
        Assert.Equal(1, await InsertStateAsync(product, "product-1", (int)PlatformTargetStatus.Passive, 1, user, at));
        Assert.Equal(1, await InsertCommandAsync(store, "store-1", closed, "key-1"));
        Assert.Equal(1, await InsertCommandAsync(product, "product-1", active, "key-2"));

        var noRequest = await Assert.ThrowsAsync<SqlException>(() => InsertStateAsync(product, "product-2", null, 0, null, null));
        Assert.Equal(547, noRequest.Number);
        Assert.Contains("CK_PlatformTargetStates_Target", noRequest.Message, StringComparison.Ordinal);

        var otherKind = await Assert.ThrowsAsync<SqlException>(() => InsertCommandAsync(store, "store-1", active, "key-3"));
        Assert.Equal(547, otherKind.Number);
        Assert.Contains("CK_PlatformCommands_Target", otherKind.Message, StringComparison.Ordinal);

        var sameTarget = await Assert.ThrowsAsync<SqlException>(() => InsertStateAsync(store, "store-1", closed, 1, user, at));
        Assert.Equal(2601, sameTarget.Number);
        Assert.Contains("IX_PlatformTargetStates_ConnectionId_TargetKind_ProviderTargetId", sameTarget.Message, StringComparison.Ordinal);

        var sameKey = await Assert.ThrowsAsync<SqlException>(() => InsertCommandAsync(store, "store-1", open, "key-1"));
        Assert.Equal(2601, sameKey.Number);
        Assert.Contains("IX_PlatformCommands_IdempotencyKey", sameKey.Message, StringComparison.Ordinal);
    }

    /// <summary>Writes the schema comparison to the test output, so a run shows what was compared and not only that it passed.</summary>
    private static void WriteComparison(List<string> before, List<string> existingAfter, List<string> added)
    {
        var output = TestContext.Current.TestOutputHelper;
        if (output is null)
            return;

        static string Counts(IEnumerable<string> rows)
        {
            var list = rows.ToList();
            var tables = list.Where(row => row.StartsWith("column|", StringComparison.Ordinal)).Select(row => row.Split('|')[1]).Distinct().Count();
            var kinds = list.GroupBy(row => row.Split('|')[0]).OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => $"{group.Key} {group.Count()}");
            return $"tables {tables}; {string.Join("; ", kinds)}";
        }

        output.WriteLine($"Existing objects at {PreviousMigration}: {Counts(before)}");
        output.WriteLine($"Existing objects at {Migration}: {Counts(existingAfter)}");
        output.WriteLine($"Only before: {before.Except(existingAfter, StringComparer.Ordinal).Count()}; only after: {existingAfter.Except(before, StringComparer.Ordinal).Count()}");
        output.WriteLine($"Added by {Migration}: {Counts(added)}");
        foreach (var row in added)
            output.WriteLine("  + " + row);
    }

    private static List<string> Sorted(params string[] values) => values.Order(StringComparer.Ordinal).ToList();

    private static bool IsNew(string row) => NewTables.Contains(row.Split('|')[1], StringComparer.Ordinal);

    /// <summary>Every user table's columns, indexes, check constraints and foreign keys, one row each, sorted.</summary>
    private static async Task<List<string>> SchemaAsync(TenantDbContext db)
    {
        var rows = new List<string>();
        rows.AddRange(await RowsAsync(db, "column", """
            SELECT t.name, c.name, ty.name, c.max_length, c.is_nullable
            FROM sys.tables t
            JOIN sys.columns c ON c.object_id = t.object_id
            JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            WHERE t.name <> '__EFMigrationsHistory'
            """));
        rows.AddRange(await RowsAsync(db, "index", """
            SELECT t.name, i.name, i.is_unique, i.filter_definition,
                (SELECT STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                 FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                 WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0)
            FROM sys.tables t
            JOIN sys.indexes i ON i.object_id = t.object_id
            WHERE i.name IS NOT NULL AND t.name <> '__EFMigrationsHistory'
            """));
        rows.AddRange(await RowsAsync(db, "check", """
            SELECT t.name, k.name FROM sys.tables t JOIN sys.check_constraints k ON k.parent_object_id = t.object_id
            """));
        rows.AddRange(await RowsAsync(db, "checkdefinition", """
            SELECT t.name, k.name, k.definition FROM sys.tables t JOIN sys.check_constraints k ON k.parent_object_id = t.object_id
            WHERE t.name NOT IN ('PlatformCommands', 'PlatformTargetStates')
            """));
        rows.AddRange(await RowsAsync(db, "foreignkey", """
            SELECT t.name, f.name, OBJECT_NAME(f.referenced_object_id), f.delete_referential_action_desc
            FROM sys.tables t JOIN sys.foreign_keys f ON f.parent_object_id = t.object_id
            """));
        return rows.Order(StringComparer.Ordinal).ToList();
    }

    private static async Task<List<string>> RowsAsync(TenantDbContext db, string kind, string sql)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(kind + "|" + string.Join("|", values));
        }

        return rows;
    }
}
