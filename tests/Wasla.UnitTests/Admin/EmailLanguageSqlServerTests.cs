using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Billing;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Admin;

/// <summary>
/// The <c>AddAppUserEmailLanguage</c> TenantDb migration (WAS-300) on a throwaway SQL Server database: one nullable
/// <c>int</c> column, existing users keep no saved language, and the migration reverts and applies again.
/// </summary>
public sealed class TenantEmailLanguageMigrationSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheMigration_AddsANullableColumn_KeepsExistingUsers_AndRevertsAndAppliesAgain()
    {
        await using var db = database.Open();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
        Assert.Equal(["EmailLanguage|int|YES"], await EmailLanguageColumnAsync(db.Database.GetDbConnection(), "AppUsers"));

        var migrations = db.Database.GetMigrations().ToList();
        var added = migrations.Single(m => m.EndsWith("_AddAppUserEmailLanguage", StringComparison.Ordinal));
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync(migrations[migrations.IndexOf(added) - 1], Ct);
        Assert.Empty(await EmailLanguageColumnAsync(db.Database.GetDbConnection(), "AppUsers"));

        // A user stored before the column existed.
        var existing = Guid.NewGuid();
        await ExecuteAsync(db.Database.GetDbConnection(), """
            INSERT INTO AppUsers (Id, Email, PasswordHash, FullName, Role, BranchId, IsActive, SecurityStamp, CreatedAt, UpdatedAt, LastLoginAt)
            VALUES (@id, 'existing@example.test', 'not-a-real-hash', 'Existing User', 1, NULL, 1, NEWID(), SYSUTCDATETIME(), SYSUTCDATETIME(), NULL)
            """, existing);

        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
        Assert.Equal(["EmailLanguage|int|YES"], await EmailLanguageColumnAsync(db.Database.GetDbConnection(), "AppUsers"));

        db.ChangeTracker.Clear();
        var user = await db.AppUsers.AsNoTracking().SingleAsync(u => u.Id == existing, Ct);
        Assert.Null(user.EmailLanguage);

        await db.AppUsers.Where(u => u.Id == existing)
            .ExecuteUpdateAsync(set => set.SetProperty(u => u.EmailLanguage, EmailLanguage.Arabic), Ct);
        Assert.Equal(EmailLanguage.Arabic, (await db.AppUsers.AsNoTracking().SingleAsync(u => u.Id == existing, Ct)).EmailLanguage);
        await db.AppUsers.Where(u => u.Id == existing).ExecuteDeleteAsync(Ct);
    }

    internal static async Task<List<string>> EmailLanguageColumnAsync(System.Data.Common.DbConnection connection, string table)
    {
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COLUMN_NAME, DATA_TYPE, IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_NAME = @table AND COLUMN_NAME = 'EmailLanguage'
            """;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@table";
        parameter.Value = table;
        command.Parameters.Add(parameter);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
            rows.Add(string.Join("|", reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return rows;
    }

    private static async Task ExecuteAsync(System.Data.Common.DbConnection connection, string sql, Guid id)
    {
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@id";
        parameter.Value = id;
        command.Parameters.Add(parameter);
        await command.ExecuteNonQueryAsync(Ct);
    }
}

/// <summary>
/// The <c>AddPendingRegistrationEmailLanguage</c> CentralDb migration (WAS-300) on a throwaway SQL Server database: one
/// nullable <c>int</c> column, and the migration reverts and applies again.
/// </summary>
public sealed class CentralEmailLanguageMigrationSqlServerTests(SqlServerCentralDatabase database) : IClassFixture<SqlServerCentralDatabase>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheMigration_AddsANullableColumn_AndRevertsAndAppliesAgain()
    {
        await using var db = database.Open("Setup");
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
        Assert.Equal(
            ["EmailLanguage|int|YES"],
            await TenantEmailLanguageMigrationSqlServerTests.EmailLanguageColumnAsync(db.Database.GetDbConnection(), "PendingRegistrations"));

        var migrations = db.Database.GetMigrations().ToList();
        var added = migrations.Single(m => m.EndsWith("_AddPendingRegistrationEmailLanguage", StringComparison.Ordinal));
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync(migrations[migrations.IndexOf(added) - 1], Ct);
        Assert.Empty(await TenantEmailLanguageMigrationSqlServerTests.EmailLanguageColumnAsync(db.Database.GetDbConnection(), "PendingRegistrations"));

        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
        Assert.Equal(
            ["EmailLanguage|int|YES"],
            await TenantEmailLanguageMigrationSqlServerTests.EmailLanguageColumnAsync(db.Database.GetDbConnection(), "PendingRegistrations"));
    }
}

/// <summary>
/// WAS-300 on a real SQL Server: <see cref="SqlServerTenantDatabaseProvisioningOperations"/> creates and migrates a new
/// tenant database and gives the owner account the registration's email language, the signup page's language. The
/// database is created here with a generated name and dropped afterwards; no other database is touched.
/// </summary>
public sealed class OwnerEmailLanguageProvisioningSqlServerTests
{
    private const string NamePrefix = "Wasla_EmailLanguageTest_";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(EmailLanguage.Arabic)]
    [InlineData(null)]
    public async Task TheOwner_StartsWithTheRegistrationsEmailLanguage(EmailLanguage? language)
    {
        var server = SqlServerTenantDatabase.ResolveServer();
        var databaseName = NamePrefix + Guid.NewGuid().ToString("N")[..12];
        var registration = new PendingRegistration
        {
            Id = Guid.NewGuid(),
            OwnerEmail = "owner@example.test",
            OwnerFullName = "Ayşe Kaya",
            PasswordHash = "not-a-real-hash",
            EmailLanguage = language
        };

        try
        {
            var work = await new SqlServerTenantDatabaseProvisioningOperations(NullLogger<SqlServerTenantDatabaseProvisioningOperations>.Instance)
                .ProvisionAsync(registration, server, "trusted", databaseName, createOwner: true, Ct);

            Assert.True(work.OwnerCreated);
            await using var db = new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>().UseSqlServer(work.ConnectionString).Options);
            var owner = await db.AppUsers.AsNoTracking().SingleAsync(Ct);
            Assert.Equal(UserRole.Owner, owner.Role);
            Assert.Equal(language, owner.EmailLanguage);
        }
        finally
        {
            await DropAsync(server, databaseName);
        }
    }

    private static async Task DropAsync(string server, string databaseName)
    {
        if (!databaseName.StartsWith(NamePrefix, StringComparison.Ordinal))
            throw new InvalidOperationException("Only a database this test created may be dropped.");

        SqlConnection.ClearPool(new SqlConnection(SqlServerTenantDatabases.BuildConnectionString(server, "trusted", databaseName)));
        await using var master = new SqlConnection(SqlServerTenantDatabases.BuildConnectionString(server, "trusted", "master"));
        await master.OpenAsync(CancellationToken.None);
        await using var drop = new SqlCommand($"""
            IF DB_ID(@name) IS NOT NULL
            BEGIN
                ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{databaseName}];
            END
            """, master) { CommandTimeout = 180 };
        drop.Parameters.AddWithValue("@name", databaseName);
        await drop.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
