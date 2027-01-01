using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// An exclusive SQL Server application lock in the tenant database (<c>sp_getapplock</c>, session-owned) on the context's
/// own connection. It is shared by every Web, Api and Worker process using that database. A caller that finds it held does
/// not wait, unless it names a time to wait: it is refused at once. The lock ends with the session, so a crashed process
/// cannot leave it held, and no transaction or row lock stays open while it is held. Application locks are per database, so
/// per tenant. Each use names its own resource: <see cref="OrderActionLock"/> (WAS-104),
/// <see cref="PlatformManagement.PlatformCommandLock"/> (WAS-269) and <see cref="Deliveries.CourierStepService"/> (WAS-428).
/// </summary>
internal sealed class TenantApplicationLock : IAsyncDisposable
{
    private const string SqliteProvider = "Microsoft.EntityFrameworkCore.Sqlite";

    private readonly TenantDbContext? _db;
    private readonly string? _resource;

    private TenantApplicationLock(TenantDbContext? db, string? resource)
    {
        _db = db;
        _resource = resource;
    }

    /// <summary>
    /// The lock on <paramref name="resource"/>, or null when another session holds it. On SQLite, which only backs
    /// single-process unit tests, the lock is a no-op that always succeeds; any other provider throws
    /// <see cref="InvalidOperationException"/> with <paramref name="unsupportedProviderMessage"/>.
    /// </summary>
    public static Task<TenantApplicationLock?> TryAcquireAsync(
        TenantDbContext db,
        string resource,
        string unsupportedProviderMessage,
        CancellationToken ct) =>
        TryAcquireAsync(db, resource, unsupportedProviderMessage, TimeSpan.Zero, ct);

    /// <inheritdoc cref="TryAcquireAsync(TenantDbContext, string, string, CancellationToken)"/>
    /// <param name="wait">How long to wait for the session that holds it. Shorter than the command timeout.</param>
    public static async Task<TenantApplicationLock?> TryAcquireAsync(
        TenantDbContext db,
        string resource,
        string unsupportedProviderMessage,
        TimeSpan wait,
        CancellationToken ct)
    {
        if (!db.Database.IsSqlServer())
        {
            if (string.Equals(db.Database.ProviderName, SqliteProvider, StringComparison.Ordinal))
                return new TenantApplicationLock(null, null);
            throw new InvalidOperationException(unsupportedProviderMessage);
        }

        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = CreateCommand(
                db,
                "DECLARE @result int; " +
                "EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = N'Exclusive', " +
                "@LockOwner = N'Session', @LockTimeout = @wait; " +
                "SELECT @result;",
                resource);
            var timeout = command.CreateParameter();
            timeout.ParameterName = "@wait";
            timeout.DbType = DbType.Int32;
            timeout.Value = (int)wait.TotalMilliseconds;
            command.Parameters.Add(timeout);
            var result = Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false));
            if (result >= 0)
                return new TenantApplicationLock(db, resource);
        }
        catch
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
            throw;
        }

        await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_db is null)
            return;

        var connection = _db.Database.GetDbConnection();
        try
        {
            await using var command = CreateCommand(
                _db,
                "EXEC sys.sp_releaseapplock @Resource = @resource, @LockOwner = N'Session';",
                _resource!);
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            // A pooled connection keeps its session, and with it the lock. Discard the physical connection instead,
            // which ends the session and releases the lock. The holder's outcome is already decided.
            if (connection is SqlConnection sqlConnection)
                SqlConnection.ClearPool(sqlConnection);
        }
        finally
        {
            await _db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    private static DbCommand CreateCommand(TenantDbContext db, string sql, string resource)
    {
        var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@resource";
        parameter.DbType = DbType.String;
        parameter.Size = 255;
        parameter.Value = resource;
        command.Parameters.Add(parameter);
        return command;
    }
}
