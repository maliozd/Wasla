using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Orders;
using Wasla.UnitTests.Setup;

namespace Wasla.UnitTests.Billing;

/// <summary>
/// A throwaway CentralDb on a real SQL Server, migrated with this build's central migrations (WAS-147). The server is
/// the one <see cref="SqlServerTenantDatabase"/> uses (<c>WASLA_TEST_SQLSERVER</c>, otherwise
/// <c>(localdb)\MSSQLLocalDB</c>). Only a database with the generated <c>Wasla_BillingTest_</c> prefix is ever dropped.
/// </summary>
public sealed class SqlServerCentralDatabase : IAsyncLifetime
{
    private const string NamePrefix = "Wasla_BillingTest_";

    private readonly string _server = SqlServerTenantDatabase.ResolveServer();

    // The pools of this database only; DisposeAsync clears them, never every pool in the process (WAS-229).
    private readonly OwnedSqlServerPools _pools = new();

    public string DatabaseName { get; } = NamePrefix + Guid.NewGuid().ToString("N")[..12];

    public BillingClock Time { get; } = new(BillingTestData.Now);

    /// <summary>The plan price seeded for Pro, Monthly after migrating.</summary>
    public Wasla.Domain.Entities.Central.BillingPlanPrice PlanPrice { get; } = BillingTestData.PlanPrice();

    /// <summary>Each distinct <paramref name="instance"/> has its own connection pool, as separate processes would.</summary>
    public CentralDbContext Open(string instance = "Inspector") => new(new DbContextOptionsBuilder<CentralDbContext>()
        .UseSqlServer(_pools.Own(ConnectionString(DatabaseName, instance)))
        .Options);

    /// <summary>A context of its own connection pool whose commands pass through <paramref name="interceptors"/>.</summary>
    public CentralDbContext Open(string instance, params IInterceptor[] interceptors) => new(new DbContextOptionsBuilder<CentralDbContext>()
        .UseSqlServer(_pools.Own(ConnectionString(DatabaseName, instance)))
        .AddInterceptors(interceptors)
        .Options);

    public BillingSubscriptionStore Store(CentralDbContext db) => new(db, Time, NullLogger<BillingSubscriptionStore>.Instance);

    /// <summary>Context options of their own connection pool, for a service that creates its own context.</summary>
    public DbContextOptions<CentralDbContext> Options(string instance) => new DbContextOptionsBuilder<CentralDbContext>()
        .UseSqlServer(_pools.Own(ConnectionString(DatabaseName, instance)))
        .Options;

    /// <summary>Context options for a database that does not exist on the same server: every connection fails at once.</summary>
    public DbContextOptions<CentralDbContext> MissingDatabaseOptions() => new DbContextOptionsBuilder<CentralDbContext>()
        .UseSqlServer(ConnectionString(NamePrefix + "missing_" + Guid.NewGuid().ToString("N")[..12], "Missing"))
        .Options;

    public async ValueTask InitializeAsync()
    {
        await using (var master = new SqlConnection(ConnectionString("master", "Setup")))
        {
            await master.OpenAsync();
            await using var create = master.CreateCommand();
            create.CommandText = $"CREATE DATABASE [{DatabaseName}];";
            create.CommandTimeout = (int)SqlServerTenantDatabase.SetupCommandTimeout.TotalSeconds;
            await create.ExecuteNonQueryAsync();
        }

        await using var db = Open("Setup");
        db.Database.SetCommandTimeout(SqlServerTenantDatabase.SetupCommandTimeout);
        await db.Database.MigrateAsync();
        db.BillingPlanPrices.Add(PlanPrice);
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _pools.Clear();
        if (!DatabaseName.StartsWith(NamePrefix, StringComparison.Ordinal))
            return;

        await using var master = new SqlConnection(ConnectionString("master", "Setup"));
        await master.OpenAsync();
        await using var drop = master.CreateCommand();
        drop.CommandText =
            $"IF DB_ID(N'{DatabaseName}') IS NOT NULL BEGIN " +
            $"ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; " +
            $"DROP DATABASE [{DatabaseName}]; END";
        await drop.ExecuteNonQueryAsync();
    }

    private string ConnectionString(string database, string instance) => new SqlConnectionStringBuilder
    {
        DataSource = _server,
        InitialCatalog = database,
        IntegratedSecurity = true,
        TrustServerCertificate = true,
        ApplicationName = "Wasla.BillingTests." + instance,
        MaxPoolSize = 32,
        ConnectTimeout = 60
    }.ConnectionString;
}
