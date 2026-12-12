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
    public static async Task<bool> TryAcquireAsync(CentralDbContext central, string resource, TimeSpan timeout, CancellationToken ct)
    {
        if (!central.Database.IsSqlServer())
        {
            if (string.Equals(central.Database.ProviderName, SqliteProvider, StringComparison.Ordinal))
                return true;
            throw new InvalidOperationException($"The CentralDb lock '{resource}' requires CentralDb on SQL Server.");
        }

        var transaction = central.Database.CurrentTransaction
                          ?? throw new InvalidOperationException("The CentralDb lock is owned by a transaction; begin one first.");

        await using var command = central.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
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
        return result >= 0;
    }
}
