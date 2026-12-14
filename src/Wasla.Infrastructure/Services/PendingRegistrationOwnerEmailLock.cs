using System.Data;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// Serializes the registrations of one owner email across every Web process (WAS-99): transaction-owned SQL Server
/// application locks in CentralDb (<see cref="CentralTransactionLock"/>), taken before the email's active registrations
/// are counted and released when the transaction that inserts the registration ends. Simultaneous submits for one email
/// therefore cannot all pass a limit that only one of them may use.
/// </summary>
/// <remarks>
/// <para>
/// A lock name carries a hash of the email, never the address. The hash is SQL Server's <c>CHECKSUM</c>, under the
/// collation of <c>PendingRegistrations.OwnerEmail</c>, of the two values the count compares: the email as the new row
/// stores it, lower-cased by SQL Server as the count reads stored rows, and the email lower-cased as the count's
/// parameter (<see cref="PendingRegistrationService.StoredOwnerEmail"/>, <see cref="PendingRegistrationService.CountedOwnerEmail"/>).
/// <c>CHECKSUM</c> returns one value for values the collation calls equal, so any two emails the count treats as one
/// share a lock. A hash computed in .NET could not promise that: the default collation also equates, for example,
/// <c>ß</c> with <c>ss</c> and full-width letters with their ASCII forms. Different emails can share the 32-bit hash; they
/// then only wait for each other.
/// </para>
/// <para>
/// When the two hashes differ, both locks are taken, in ascending order, within one wait limit. SQLite backs
/// single-process unit tests only and runs without the lock.
/// </para>
/// </remarks>
internal static class PendingRegistrationOwnerEmailLock
{
    public const string ResourcePrefix = "Wasla.PendingRegistration.OwnerEmail.";

    // LEFT JOIN ON 1 = 0 reads no row; it gives each value the column's collation (a column outranks a parameter), so the
    // hashes follow the comparison the count makes.
    private const string HashesSql =
        "SELECT CHECKSUM(LOWER(COALESCE([p].[OwnerEmail], @stored))) AS [Value] " +
        "FROM (VALUES (0)) AS [one]([x]) LEFT JOIN [PendingRegistrations] AS [p] ON 1 = 0 " +
        "UNION ALL " +
        "SELECT CHECKSUM(COALESCE([p].[OwnerEmail], @counted)) AS [Value] " +
        "FROM (VALUES (0)) AS [one]([x]) LEFT JOIN [PendingRegistrations] AS [p] ON 1 = 0";

    /// <summary>
    /// Takes the locks of <paramref name="ownerEmail"/> in the context's current transaction, waiting at most
    /// <paramref name="timeout"/> in all, and says how the wait ended. Nothing is written in any case. A cancelled
    /// <paramref name="ct"/> throws <see cref="OperationCanceledException"/>; a failure of the store itself is thrown.
    /// </summary>
    public static async Task<CentralLockOutcome> AcquireAsync(
        CentralDbContext central,
        string ownerEmail,
        TimeSpan timeout,
        CancellationToken ct)
    {
        if (!central.Database.IsSqlServer())
            return await CentralTransactionLock.AcquireAsync(central, ResourcePrefix, timeout, ct);
        _ = central.Database.CurrentTransaction
            ?? throw new InvalidOperationException("The owner email lock is owned by a transaction; begin one first.");

        try
        {
            var started = Stopwatch.GetTimestamp();
            foreach (var resource in await ResourcesAsync(central, ownerEmail, ct))
            {
                var left = timeout - Stopwatch.GetElapsedTime(started);
                var outcome = await CentralTransactionLock.AcquireAsync(
                    central, resource, left > TimeSpan.Zero ? left : TimeSpan.Zero, ct);
                if (outcome != CentralLockOutcome.Granted)
                    return outcome;
            }

            return CentralLockOutcome.Granted;
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            // SqlClient reports a command cancelled by the token as a SqlException.
            throw new OperationCanceledException("The request was cancelled.", ex, ct);
        }
    }

    /// <summary>The lock names of <paramref name="ownerEmail"/>, in the order they are taken (SQL Server only).</summary>
    internal static async Task<IReadOnlyList<string>> ResourcesAsync(CentralDbContext central, string ownerEmail, CancellationToken ct)
    {
        var hashes = await central.Database
            .SqlQueryRaw<int>(
                HashesSql,
                Parameter("@stored", PendingRegistrationService.StoredOwnerEmail(ownerEmail)),
                Parameter("@counted", PendingRegistrationService.CountedOwnerEmail(ownerEmail)))
            .ToListAsync(ct);

        return hashes
            .Distinct()
            .Order()
            .Select(hash => ResourcePrefix + hash.ToString("X8", CultureInfo.InvariantCulture))
            .ToList();
    }

    private static SqlParameter Parameter(string name, string value) =>
        new(name, SqlDbType.NVarChar, 4000) { Value = value };
}
