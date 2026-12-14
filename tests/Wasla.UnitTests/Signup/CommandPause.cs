using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Wasla.UnitTests.Signup;

/// <summary>
/// Holds a context once, at the first command <c>match</c> accepts (a non-query or a reader): just before it runs, or
/// right after it has run, until <see cref="Resume"/>. The held caller keeps its transaction and its locks while a SQL
/// Server race test starts the next caller.
/// </summary>
internal sealed class CommandPause(Func<DbCommand, bool> match, bool beforeRunning) : DbCommandInterceptor
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _paused;

    public static CommandPause Before(Func<DbCommand, bool> match) => new(match, beforeRunning: true);

    public static CommandPause After(Func<DbCommand, bool> match) => new(match, beforeRunning: false);

    public Task Reached => _reached.Task;

    public void Resume() => _resume.TrySetResult();

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (beforeRunning)
            await HoldOnceAsync(command, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public override async ValueTask<int> NonQueryExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        if (!beforeRunning)
            await HoldOnceAsync(command, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        if (beforeRunning)
            await HoldOnceAsync(command, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        DbDataReader result,
        CancellationToken cancellationToken = default)
    {
        if (!beforeRunning)
            await HoldOnceAsync(command, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task HoldOnceAsync(DbCommand command, CancellationToken cancellationToken)
    {
        if (match(command) && Interlocked.Exchange(ref _paused, 1) == 0)
        {
            _reached.TrySetResult();
            await _resume.Task.WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
        }
    }
}
