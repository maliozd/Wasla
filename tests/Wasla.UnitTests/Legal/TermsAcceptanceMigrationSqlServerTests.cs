using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Wasla.Domain.Entities.Central;
using Wasla.UnitTests.Billing;

namespace Wasla.UnitTests.Legal;

/// <summary>
/// The WAS-314 migration on a real SQL Server (a throwaway database): its rollback is refused while an acceptance exists
/// (error 50314), and an empty table goes and comes back.
/// </summary>
public sealed class TermsAcceptanceMigrationSqlServerTests(SqlServerCentralDatabase database) : IClassFixture<SqlServerCentralDatabase>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheRollback_IsRefused_WhileAnAcceptanceExists()
    {
        await using var db = database.Open();
        var migrator = db.GetService<IMigrator>();
        var all = db.Database.GetMigrations().ToList();
        var index = all.FindIndex(m => m.EndsWith("AddTermsAcceptances", StringComparison.Ordinal));
        db.TermsAcceptances.Add(TermsAcceptance.Create(
            Guid.NewGuid(), "Kurgu Lokantası", "kurgu.app.wasla.local", "Deniz Örnek", "deniz@kurgu.test", "1", "1", DateTime.UtcNow));
        await db.SaveChangesAsync(Ct);
        await migrator.MigrateAsync(all[index], Ct);

        var refusal = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(all[index - 1], Ct));

        Assert.Equal(50314, refusal.Number);
        Assert.Equal(1, await db.TermsAcceptances.AsNoTracking().CountAsync(Ct));

        await db.TermsAcceptances.ExecuteDeleteAsync(Ct);
        await migrator.MigrateAsync(all[index - 1], Ct);
        Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM sys.tables WHERE [name] = N'TermsAcceptances'").SingleAsync(Ct));
        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
        Assert.Equal(0, await db.TermsAcceptances.CountAsync(Ct));
    }
}
