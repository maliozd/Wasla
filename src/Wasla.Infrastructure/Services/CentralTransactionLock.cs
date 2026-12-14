using System.Data;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// An exclusive, transaction-owned SQL Server application lock in CentralDb (<c>sp_getapplock</c>), released when the
/// context's current transaction ends. Every Web and Api process that takes the same resource is serialized by it.
/// </summary>
/// <remarks>SQLite backs single-process unit tests only and runs without the lock.</remarks>
internal static class CentralTransactionLock
{
    private const string SqliteProvider = "Microsoft.EntityFrameworkCore.Sqlite";

    /// <summary>True when the lock is held (or not needed); false when it was not granted within <paramref name="timeout"/>.</summary>
    public static async Task<bool> TryAcquireAsync(CentralDbContext central, string resource, TimeSpan timeout, CancellationToken ct) =>
        await AcquireAsync(central, resource, timeout, ct) == CentralLockOutcome.Granted;

    /// <summary>
    /// Waits for the lock at most <paramref name="timeout"/> and says how the wait ended, as <c>sp_getapplock</c> reported
    /// it. A failure of the store itself (a lost connection, a command timeout) and a cancellation of
    /// <paramref name="ct"/> are thrown, not reported.
    /// </summary>
    public static async Task<CentralLockOutcome> AcquireAsync(CentralDbContext central, string resource, TimeSpan timeout, CancellationToken ct)
    {
        if (!central.Database.IsSqlServer())
        {
            if (string.Equals(central.Database.ProviderName, SqliteProvider, StringComparison.Ordinal))
                return CentralLockOutcome.Granted;
            throw new InvalidOperationException($"The CentralDb lock '{resource}' requires CentralDb on SQL Server.");
        }

        var transaction = central.Database.CurrentTransaction
                          ?? throw new InvalidOperationException("The CentralDb lock is owned by a transaction; begin one first.");

        await using var command = central.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        // The command must outlast the lock wait, or a long wait would end as a command timeout instead of a result.
        // Waits shorter than the provider's default keep that default.
        command.CommandTimeout = Math.Max(command.CommandTimeout, (int)Math.Min(Math.Ceiling(timeout.TotalSeconds) + 5, int.MaxValue));
        command.CommandText =
            "DECLARE @result int; " +
            "EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = N'Exclusive', " +
            "@LockOwner = N'Transaction', @LockTimeout = @timeout; " +
            "SELECT @result;";

        var resourceParameter = command.CreateParameter();
        resourceParameter.ParameterName = "@resource";
        resourceParameter.DbType = DbType.String;
        resourceParameter.Size = 255;
        resourceParameter.Value = resource;
        command.Parameters.Add(resourceParameter);

        var timeoutParameter = command.CreateParameter();
        timeoutParameter.ParameterName = "@timeout";
        timeoutParameter.DbType = DbType.Int32;
        timeoutParameter.Value = (int)Math.Clamp(timeout.TotalMilliseconds, 0, int.MaxValue);
        command.Parameters.Add(timeoutParameter);

        var result = Convert.ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        return result switch
        {
            >= 0 => CentralLockOutcome.Granted,
            -1 => CentralLockOutcome.TimedOut,
            -2 or -3 => CentralLockOutcome.NotGranted,
            _ => CentralLockOutcome.CallError
        };
    }
}

/// <summary>How a wait for a <see cref="CentralTransactionLock"/> ended.</summary>
internal enum CentralLockOutcome
{
    /// <summary>The lock is held (<c>sp_getapplock</c> 0 or 1), or not needed (SQLite).</summary>
    Granted,

    /// <summary>Another transaction held the lock for the whole wait (-1).</summary>
    TimedOut,

    /// <summary>The lock request was cancelled or chosen as a deadlock victim (-2, -3).</summary>
    NotGranted,

    /// <summary><c>sp_getapplock</c> rejected the call (-999).</summary>
    CallError
}
