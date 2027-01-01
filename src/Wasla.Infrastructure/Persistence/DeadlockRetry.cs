using Microsoft.Data.SqlClient;

namespace Wasla.Infrastructure.Persistence;

/// <summary>
/// Runs a whole unit of work again when SQL Server ended it as a deadlock victim (error 1205). SQL Server has rolled a
/// victim back, so nothing was written, and the next attempt reads everything again.
/// </summary>
/// <remarks>
/// The tenant contexts use EF's default execution strategy, which retries nothing and reports a deadlock as an
/// InvalidOperationException around the SqlException, with a DbUpdateException between them when a save was the victim;
/// this loop is the only retry. An attempt opens its own context and transaction.
/// </remarks>
internal static class DeadlockRetry
{
    /// <summary>SQL Server's error number for a deadlock victim.</summary>
    public const int VictimError = 1205;

    /// <summary>
    /// Runs <paramref name="attemptAsync"/> at most <paramref name="maxAttempts"/> times in all. Every other error, and the
    /// deadlock of the last attempt, reach the caller. <paramref name="onRetry"/> gets the number of the attempt that
    /// follows. With a <paramref name="maxPause"/> each new attempt waits a random part of it first, longer after every
    /// attempt, so victims of one deadlock do not meet again in step.
    /// </summary>
    public static async Task<TResult> RunAsync<TResult>(
        int maxAttempts,
        Func<Task<TResult>> attemptAsync,
        Action<int> onRetry,
        TimeSpan maxPause = default,
        CancellationToken ct = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await attemptAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < maxAttempts && IsVictim(ex))
            {
                onRetry(attempt + 1);
            }

            if (maxPause > TimeSpan.Zero)
                await Task.Delay(maxPause * attempt * Random.Shared.NextDouble(), ct).ConfigureAwait(false);
        }
    }

    /// <summary>True when SQL Server chose the work as a deadlock victim, at any depth of the exception.</summary>
    public static bool IsVictim(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqlException sql)
                return sql.Number == VictimError;
        }

        return false;
    }
}
