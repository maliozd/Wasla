using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Setup;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// A throwaway tenant database on a real SQL Server for concurrency tests, migrated with this build's tenant
/// migrations. The server is <c>WASLA_TEST_SQLSERVER</c> (for example <c>(localdb)\WaslaTests</c>), otherwise
/// <c>(localdb)\MSSQLLocalDB</c>, which the Windows CI runner provides. The database name is generated here and only a
/// database with that generated prefix is ever dropped, so no existing database is touched.
/// </summary>
public sealed class SqlServerTenantDatabase : IAsyncLifetime
{
    public const string ServerVariable = "WASLA_TEST_SQLSERVER";
    private const string DefaultServer = @"(localdb)\MSSQLLocalDB";
    private const string NamePrefix = "Wasla_ConcurrencyTest_";
    private static readonly Regex SafeServer = new(@"^[A-Za-z0-9_.\\()\-,]+$", RegexOptions.CultureInvariant);

    // The pools of this database only; DisposeAsync clears them, never every pool in the process (WAS-229).
    private readonly OwnedSqlServerPools _pools = new();

    public string Server { get; } = ResolveServer();
    public string DatabaseName { get; } = NamePrefix + Guid.NewGuid().ToString("N")[..12];

    internal static string ResolveServer()
    {
        var configured = Environment.GetEnvironmentVariable(ServerVariable);
        var server = string.IsNullOrWhiteSpace(configured) ? DefaultServer : configured.Trim();
        if (!SafeServer.IsMatch(server))
            throw new InvalidOperationException($"{ServerVariable} must name a SQL Server instance only, not a connection string.");
        return server;
    }

    /// <summary>
    /// A connection string for one simulated application instance. Each distinct <paramref name="instance"/> gets its
    /// own connection pool (Application Name is part of the pool key), as separate Wasla processes would.
    /// </summary>
    public string ConnectionString(string instance) => _pools.Own(new SqlConnectionStringBuilder
    {
        DataSource = Server,
        InitialCatalog = DatabaseName,
        IntegratedSecurity = true,
        TrustServerCertificate = true,
        ApplicationName = "Wasla.ConcurrencyTests." + instance,
        MaxPoolSize = 32,
        ConnectTimeout = 60
    }.ConnectionString);

    private string MasterConnectionString() => new SqlConnectionStringBuilder
    {
        DataSource = Server,
        InitialCatalog = "master",
        IntegratedSecurity = true,
        TrustServerCertificate = true,
        ApplicationName = "Wasla.ConcurrencyTests.Setup",
        ConnectTimeout = 60
    }.ConnectionString;

    /// <summary>Tenant database contexts for one simulated application instance.</summary>
    public ITenantDbContextFactory Instance(string instance) => new InstanceFactory(ConnectionString(instance));

    public TenantDbContext Open(string instance = "Inspector") =>
        new(new DbContextOptionsBuilder<TenantDbContext>().UseSqlServer(ConnectionString(instance)).Options);

    /// <summary>
    /// Command timeout for creating and migrating a throwaway database, in every SQL Server test fixture (tenant and
    /// CentralDb). On a busy CI runner LocalDB has taken longer than the 30-second default for <c>CREATE DATABASE</c>:
    /// with several classes setting up at once (run 40398423581, WAS-18) and in run 42705726306 with no other SQL Server
    /// test class running. The tests' own commands keep their timeouts.
    /// </summary>
    internal static readonly TimeSpan SetupCommandTimeout = TimeSpan.FromMinutes(3);

    public async ValueTask InitializeAsync()
    {
        await using (var master = new SqlConnection(MasterConnectionString()))
        {
            await master.OpenAsync();
            await using var create = master.CreateCommand();
            create.CommandText = $"CREATE DATABASE [{DatabaseName}];";
            create.CommandTimeout = (int)SetupCommandTimeout.TotalSeconds;
            await create.ExecuteNonQueryAsync();
        }

        await using var db = Open("Setup");
        db.Database.SetCommandTimeout(SetupCommandTimeout);
        await db.Database.MigrateAsync();
    }

    /// <summary>
    /// Ends the session of <paramref name="holder"/>, as when its process dies, and waits until SQL Server has given up the
    /// application lock <paramref name="resource"/> it held. A busy server ends a closed session a moment later (up to
    /// 25 ms measured), and Wasla's own locks never wait.
    /// </summary>
    public async Task EndSessionAsync(SqlConnection holder, string resource, CancellationToken ct)
    {
        SqlConnection.ClearPool(holder);
        await holder.DisposeAsync();

        await using var connection = new SqlConnection(ConnectionString("lock-probe"));
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT APPLOCK_TEST(N'public', @resource, N'Exclusive', N'Session');";
        command.Parameters.AddWithValue("@resource", resource);

        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (Convert.ToInt32(await command.ExecuteScalarAsync(ct)) != 1)
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30), $"The closed session still holds {resource}.");
            await Task.Delay(10, ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _pools.Clear();
        if (!DatabaseName.StartsWith(NamePrefix, StringComparison.Ordinal))
            return;

        await using var master = new SqlConnection(MasterConnectionString());
        await master.OpenAsync();
        await using var drop = master.CreateCommand();
        drop.CommandText =
            $"IF DB_ID(N'{DatabaseName}') IS NOT NULL BEGIN " +
            $"ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; " +
            $"DROP DATABASE [{DatabaseName}]; END";
        await drop.ExecuteNonQueryAsync();
    }

    private sealed class InstanceFactory(string connectionString) : ITenantDbContextFactory
    {
        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(new TenantDbContext(
                new DbContextOptionsBuilder<TenantDbContext>().UseSqlServer(connectionString).Options));
    }
}
