using System.Buffers.Binary;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Auth;
using Wasla.Domain.Entities.Central;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Security;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.Security.RateLimiting;

/// <summary>
/// The account backoff of WAS-99 with its records in CentralDb (<c>AuthenticationFailureCounters</c>,
/// <c>AuthenticationKnownNetworks</c>), so every Web and Api process shares one budget per account and a restart
/// forgets nothing.
/// </summary>
/// <remarks>
/// <para>
/// A record keeps verified failures and running checks apart. <see cref="BeginAsync"/> adds a running check with its own
/// end and a random token (<see cref="AuthenticationFailureCounter.RunningChecks"/>); the check's verdict then removes
/// that one entry and either counts one failure and sets
/// <see cref="AuthenticationFailureCounter.LastFailureUtc"/> and <see cref="AuthenticationFailureCounter.ExpiresAtUtc"/>
/// (a wrong password), or only ends the running check (a verified password, a cancelled request, an error). So only a
/// verified failure moves the time the failures are forgotten from. A new check runs only if the account would not be
/// cooling down even when every running check failed; otherwise it is refused for <see cref="PendingRetryAfter"/>. A
/// running check stops counting at its own end, <see cref="PendingLifetime"/> after it started, whether or not newer
/// checks still run; a verdict that arrives after that still counts its failure, and removes only its own entry, so it
/// never ends a newer check. At most <see cref="RunningCheckList.MaxEntries"/> checks of one record run at once; more
/// are refused as busy.
/// </para>
/// <para>
/// Every step runs in one short transaction of its own context (never the request's), under a transaction-owned
/// application lock on the account's key, so the steps of one account are serialized across every process. A
/// transaction that adds a record, or rewrites a record that has expired, also takes the table's insert lock before it
/// writes anything, and counts the table under it: the record limits hold for concurrent inserts, and cleanup (which
/// deletes only expired rows, under the same lock) never waits for a row such a transaction holds. Locks are always taken
/// in the order account, then insert.
/// </para>
/// <para>
/// A check's start has <see cref="StoreTimeout"/> for its locks and statements. When the records cannot be read or
/// written in that time (a counter query that is blocked or times out, CentralDb unreachable, the tables missing),
/// <see cref="BeginAsync"/> answers <see cref="AccountBackoffOutcome.Unavailable"/>: the caller checks the password as
/// usual under the per-network limit, without the account cooldown, and nothing of that check is written here. A login
/// so waits at most about <see cref="StoreTimeout"/> longer than usual. The account's lock is different: only other
/// checks of the same account hold it, so when it is not granted within <see cref="LockTimeout"/> many checks of that
/// account are running at once, as in an attack on it. Letting such a check run unrecorded would let anyone switch the
/// account's cooldown off by sending enough checks at once, so it is refused like a cooldown, for
/// <see cref="PendingRetryAfter"/>. A busy insert lock only skips the record: a flood of new records (random emails)
/// could keep it busy, and when it is not granted within <see cref="InsertLockTimeout"/>, a missing or expired record is
/// simply not kept for that check, as when the table is full. Recording a verdict has the longer
/// <see cref="VerdictTimeout"/>, so that verdicts are not lost while an account is busy; it logs any store failure and
/// returns.
/// </para>
/// </remarks>
internal sealed class CentralDbAccountAuthenticationBackoff : IAccountAuthenticationBackoff, IAsyncDisposable, IDisposable
{
    public const string AccountLockPrefix = "Wasla.AuthenticationBackoff.Account:";
    public const string FailureRecordsLock = "Wasla.AuthenticationBackoff.FailureRecords";
    public const string KnownNetworkRecordsLock = "Wasla.AuthenticationBackoff.KnownNetworks";

    /// <summary>The time a check's start has for its locks and statements before it answers unavailable.</summary>
    public static readonly TimeSpan StoreTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long a check's start waits for its account's lock before it is refused as busy.</summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(1.5);

    /// <summary>How long a check's start waits for the insert lock before it goes on without adding its record.</summary>
    public static readonly TimeSpan InsertLockTimeout = TimeSpan.FromSeconds(0.5);

    /// <summary>The time recording a verdict has for its locks and statements.</summary>
    public static readonly TimeSpan VerdictTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How long recording a verdict waits for its account's lock.</summary>
    public static readonly TimeSpan VerdictLockTimeout = TimeSpan.FromSeconds(4);

    /// <summary>How long recording a verdict waits for an insert lock before it goes on without adding its record.</summary>
    public static readonly TimeSpan VerdictInsertLockTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long a running check counts if it never ends, because its process stopped.</summary>
    public static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(2);

    /// <summary>The retry delay of a check refused because the account's running checks could start a cooldown.</summary>
    public static readonly TimeSpan PendingRetryAfter = TimeSpan.FromSeconds(1);

    /// <summary>Expired rows one insert may delete when its table is full.</summary>
    private const int ExpiredRowsFreedPerInsert = 100;

    private static readonly TimeSpan CapacityWarningInterval = TimeSpan.FromMinutes(5);
    private static long _capacityWarnedAtTicks;

    private readonly CentralDbContext _central;
    private readonly AccountAuthenticationBackoffKeys _keys;
    private readonly AccountAuthenticationBackoffOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<CentralDbAccountAuthenticationBackoff> _logger;

    /// <summary>The time limits of the steps; longer in tests that race many checks on a slow machine.</summary>
    internal StoreTimeouts Timeouts { get; init; } = StoreTimeouts.Default;

    public CentralDbAccountAuthenticationBackoff(
        DbContextOptions<CentralDbContext> centralOptions,
        AccountAuthenticationBackoffKey key,
        IOptions<AccountAuthenticationBackoffOptions> options,
        TimeProvider time,
        ILogger<CentralDbAccountAuthenticationBackoff> logger)
    {
        _central = new CentralDbContext(centralOptions);
        _keys = new AccountAuthenticationBackoffKeys(key.Value);
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public async Task<IAccountAuthenticationCheck> BeginAsync(AuthenticationAccount account, string clientNetwork, CancellationToken ct)
    {
        var accountKey = _keys.Account(account);
        var networkKey = _keys.AccountOnNetwork(accountKey, clientNetwork);
        var tag = _keys.Tag(accountKey);
        using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
        step.CancelAfter(Timeouts.Begin);
        var token = step.Token;
        // A backstop for each command; the step itself is cancelled at the same limit.
        _central.Database.SetCommandTimeout(Timeouts.Begin);

        try
        {
            _central.ChangeTracker.Clear();
            await using var transaction = await _central.Database.BeginTransactionAsync(token);
            if (await WaitForAccountLockAsync(accountKey, Timeouts.BeginLock, step, ct) == AccountLockWait.Busy)
            {
                // Other checks of this account hold its lock: many run at once. Refused, never run unrecorded.
                _logger.LogDebug("Account authentication backoff refused a check: other checks of the account hold its lock. AccountTag={AccountTag}", tag);
                return Refused(AccountBackoffDecision.CoolingDown(PendingRetryAfter, tag));
            }

            var now = Now();
            var (accountRecord, networkRecord) = await ReadAsync(accountKey, networkKey, token);
            var known = await _central.AuthenticationKnownNetworks.AsNoTracking()
                .AnyAsync(n => n.KeyHash == networkKey && n.ExpiresAtUtc > now, token);

            // Failures elsewhere do not keep a known network out: there only its own record applies.
            AuthenticationFailureCounter?[] applicable = known ? [networkRecord] : [networkRecord, accountRecord];
            var coolingDownUntil = applicable.Max(record => CooldownEnd(record, now));
            if (coolingDownUntil > now)
            {
                await transaction.CommitAsync(token);
                return Refused(AccountBackoffDecision.CoolingDown(coolingDownUntil - now, tag));
            }

            if (applicable.Any(record => RunningChecksCouldStartCooldown(record, now) || RunningCheckList.Live(record?.RunningChecks, now).Count >= RunningCheckList.MaxEntries))
            {
                await transaction.CommitAsync(token);
                return Refused(AccountBackoffDecision.CoolingDown(PendingRetryAfter, tag));
            }

            // A missing or expired record is added or rewritten only under the insert lock, taken before any write.
            var holdsInsertLock = await TryTakeFailureInsertLockAsync(accountRecord, networkRecord, now, Timeouts.BeginInsertLock, token);
            var running = new RunningCheck(RunningCheckList.NewToken(), now + PendingLifetime);
            var onAccount = await AddRunningCheckAsync(accountKey, accountRecord, running, now, holdsInsertLock, token);
            var onNetwork = await AddRunningCheckAsync(networkKey, networkRecord, running, now, holdsInsertLock, token);
            await transaction.CommitAsync(token);
            return new Check(this, AccountBackoffDecision.Allow(tag), accountKey, networkKey, onAccount, onNetwork, running.Token);
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            // The request was cancelled; whatever the provider threw for it, it is not a store failure.
            throw new OperationCanceledException("The request was cancelled.", ex, ct);
        }
        catch (Exception ex) when (IsStoreFailure(ex, ct))
        {
            return Refused(Unavailable(tag, ex.GetType().Name));
        }
        finally
        {
            _central.ChangeTracker.Clear();
        }
    }

    public ValueTask DisposeAsync() => _central.DisposeAsync();

    public void Dispose() => _central.Dispose();

    /// <summary>A verified failure: one more failure on both records, from now; the check stops running.</summary>
    private async Task RecordFailureAsync(Check check)
    {
        using var step = new CancellationTokenSource(Timeouts.Verdict);
        var token = step.Token;
        _central.Database.SetCommandTimeout(Timeouts.Verdict);
        try
        {
            _central.ChangeTracker.Clear();
            await using var transaction = await _central.Database.BeginTransactionAsync(token);
            if (await WaitForAccountLockAsync(check.AccountKey, Timeouts.VerdictLock, step, CancellationToken.None) == AccountLockWait.Busy)
            {
                LogVerdictNotRecorded(check, "Failure", "AccountLockNotGranted");
                return;
            }

            var now = Now();
            var (accountRecord, networkRecord) = await ReadAsync(check.AccountKey, check.NetworkKey, token);
            var holdsInsertLock = await TryTakeFailureInsertLockAsync(accountRecord, networkRecord, now, Timeouts.VerdictInsertLock, token);
            await CountFailureAsync(check.AccountKey, accountRecord, check.RunsOnAccount ? check.RunToken : null, now, holdsInsertLock, token);
            await CountFailureAsync(check.NetworkKey, networkRecord, check.RunsOnNetwork ? check.RunToken : null, now, holdsInsertLock, token);
            await transaction.CommitAsync(token);
        }
        catch (Exception ex) when (IsStoreFailure(ex, CancellationToken.None))
        {
            LogVerdictNotRecorded(check, "Failure", ex.GetType().Name);
        }
        finally
        {
            _central.ChangeTracker.Clear();
        }
    }

    /// <summary>A verified password: the check stops running, no failure is counted, and the network is known for the account.</summary>
    private async Task RecordSuccessAsync(Check check)
    {
        using var step = new CancellationTokenSource(Timeouts.Verdict);
        var token = step.Token;
        _central.Database.SetCommandTimeout(Timeouts.Verdict);
        try
        {
            _central.ChangeTracker.Clear();
            await using var transaction = await _central.Database.BeginTransactionAsync(token);
            if (await WaitForAccountLockAsync(check.AccountKey, Timeouts.VerdictLock, step, CancellationToken.None) == AccountLockWait.Busy)
            {
                LogVerdictNotRecorded(check, "Success", "AccountLockNotGranted");
                return;
            }

            var now = Now();
            await EndRunningCheckAsync(check, now, token);

            var expiresAtUtc = now + _options.KnownNetworkLifetime;
            var refreshed = await _central.AuthenticationKnownNetworks
                .Where(n => n.KeyHash == check.NetworkKey && n.ExpiresAtUtc > now)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(n => n.LastSignInUtc, now)
                    .SetProperty(n => n.ExpiresAtUtc, expiresAtUtc), token);
            if (refreshed == 0)
            {
                if (!await CentralTransactionLock.TryAcquireAsync(_central, KnownNetworkRecordsLock, Timeouts.VerdictInsertLock, token))
                {
                    await transaction.CommitAsync(token);
                    WarnNotKept("KnownNetworks", "InsertLockBusy", _options.MaxKnownNetworkRecords);
                    return;
                }

                await _central.AuthenticationKnownNetworks.Where(n => n.KeyHash == check.NetworkKey).ExecuteDeleteAsync(token);
                if (await MakeRoomAsync(_central.AuthenticationKnownNetworks, _options.MaxKnownNetworkRecords, n => n.ExpiresAtUtc <= now, token))
                {
                    _central.AuthenticationKnownNetworks.Add(new AuthenticationKnownNetwork
                    {
                        KeyHash = check.NetworkKey,
                        LastSignInUtc = now,
                        ExpiresAtUtc = expiresAtUtc
                    });
                    await _central.SaveChangesAsync(token);
                }
                else
                {
                    WarnNotKept("KnownNetworks", "Full", _options.MaxKnownNetworkRecords);
                }
            }

            await transaction.CommitAsync(token);
        }
        catch (Exception ex) when (IsStoreFailure(ex, CancellationToken.None))
        {
            LogVerdictNotRecorded(check, "Success", ex.GetType().Name);
        }
        finally
        {
            _central.ChangeTracker.Clear();
        }
    }

    /// <summary>A check that ended without a verdict (the request was cancelled, the check failed with an error): it only stops running.</summary>
    private async Task EndUndecidedAsync(Check check)
    {
        using var step = new CancellationTokenSource(Timeouts.Verdict);
        var token = step.Token;
        _central.Database.SetCommandTimeout(Timeouts.Verdict);
        try
        {
            _central.ChangeTracker.Clear();
            await using var transaction = await _central.Database.BeginTransactionAsync(token);
            if (await WaitForAccountLockAsync(check.AccountKey, Timeouts.VerdictLock, step, CancellationToken.None) == AccountLockWait.Busy)
            {
                LogVerdictNotRecorded(check, "Undecided", "AccountLockNotGranted");
                return;
            }

            await EndRunningCheckAsync(check, Now(), token);
            await transaction.CommitAsync(token);
        }
        catch (Exception ex) when (IsStoreFailure(ex, CancellationToken.None))
        {
            LogVerdictNotRecorded(check, "Undecided", ex.GetType().Name);
        }
        finally
        {
            _central.ChangeTracker.Clear();
        }
    }

    /// <summary>How a step's wait for its account's lock ended, when it ended without an exception.</summary>
    private enum AccountLockWait
    {
        Granted,

        /// <summary>Other checks of the account held the lock past the wait limit, or past the step's time limit.</summary>
        Busy
    }

    /// <summary>
    /// Waits for the account's lock at most <paramref name="waitLimit"/> within <paramref name="step"/>'s time limit, and
    /// keeps apart the three ways the wait can end without the lock. The lock still held by other checks when either
    /// limit ends is <see cref="AccountLockWait.Busy"/>. A cancelled <paramref name="request"/> throws
    /// <see cref="OperationCanceledException"/>. Anything else (a lost connection, an error of the lock call) is a store
    /// failure and is thrown.
    /// </summary>
    private async Task<AccountLockWait> WaitForAccountLockAsync(byte[] accountKey, TimeSpan waitLimit, CancellationTokenSource step, CancellationToken request)
    {
        CentralLockOutcome outcome;
        try
        {
            outcome = await CentralTransactionLock.AcquireAsync(_central, AccountLock(accountKey), waitLimit, step.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (request.IsCancellationRequested)
        {
            throw new OperationCanceledException("The request was cancelled.", ex, request);
        }
        catch (Exception) when (step.IsCancellationRequested)
        {
            // The step's time limit ended while the lock was still held by other checks.
            return AccountLockWait.Busy;
        }

        return outcome switch
        {
            CentralLockOutcome.Granted => AccountLockWait.Granted,
            CentralLockOutcome.TimedOut or CentralLockOutcome.NotGranted => AccountLockWait.Busy,
            _ => throw new InvalidOperationException($"The account lock call failed: {outcome}.")
        };
    }

    private async Task<(AuthenticationFailureCounter? Account, AuthenticationFailureCounter? Network)> ReadAsync(
        byte[] accountKey,
        byte[] networkKey,
        CancellationToken ct)
    {
        var records = await _central.AuthenticationFailureCounters.AsNoTracking()
            .Where(c => c.KeyHash == accountKey || c.KeyHash == networkKey)
            .ToListAsync(ct);
        return (
            records.FirstOrDefault(r => r.KeyHash.AsSpan().SequenceEqual(accountKey)),
            records.FirstOrDefault(r => r.KeyHash.AsSpan().SequenceEqual(networkKey)));
    }

    /// <summary>Takes the failure records' insert lock when a record is missing or expired; warns when it is busy.</summary>
    private async Task<bool> TryTakeFailureInsertLockAsync(
        AuthenticationFailureCounter? accountRecord,
        AuthenticationFailureCounter? networkRecord,
        DateTime now,
        TimeSpan timeout,
        CancellationToken ct)
    {
        if (IsLive(accountRecord, now) && IsLive(networkRecord, now))
            return false;

        if (await CentralTransactionLock.TryAcquireAsync(_central, FailureRecordsLock, timeout, ct))
            return true;

        WarnNotKept("Failures", "InsertLockBusy", _options.MaxFailureRecords);
        return false;
    }

    /// <summary>
    /// Adds <paramref name="running"/> to the record of <paramref name="key"/>, dropping its expired running checks and
    /// leaving its failures and their times as they are. A missing or expired record is added or rewritten only under the
    /// insert lock, and otherwise not kept for this check; a record that already holds
    /// <see cref="RunningCheckList.MaxEntries"/> running checks does not count this one.
    /// </summary>
    /// <returns>Whether the record now counts the check.</returns>
    private async Task<bool> AddRunningCheckAsync(
        byte[] key,
        AuthenticationFailureCounter? record,
        RunningCheck running,
        DateTime now,
        bool holdsInsertLock,
        CancellationToken ct)
    {
        var live = IsLive(record, now);
        if (record is not null && (live || holdsInsertLock))
        {
            var checks = live ? RunningCheckList.Live(record.RunningChecks, now) : [];
            if (checks.Count >= RunningCheckList.MaxEntries)
                return false;

            checks.Add(running);
            var (data, pending, endsAtUtc) = RunningCheckList.Write(checks);
            var updated = live
                ? await _central.AuthenticationFailureCounters
                    .Where(c => c.KeyHash == key)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(c => c.RunningChecks, data)
                        .SetProperty(c => c.Pending, pending)
                        .SetProperty(c => c.PendingExpiresAtUtc, endsAtUtc), ct)
                : await _central.AuthenticationFailureCounters
                    .Where(c => c.KeyHash == key)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(c => c.Failures, 0)
                        .SetProperty(c => c.LastFailureUtc, (DateTime?)null)
                        .SetProperty(c => c.ExpiresAtUtc, now)
                        .SetProperty(c => c.RunningChecks, data)
                        .SetProperty(c => c.Pending, pending)
                        .SetProperty(c => c.PendingExpiresAtUtc, endsAtUtc), ct);
            if (updated == 1)
                return true;
        }

        // Missing, or deleted since it was read. Without the insert lock it is not added: that lock is never taken after
        // a write, so a transaction never waits for it while holding a row cleanup may need.
        if (!holdsInsertLock)
            return false;

        if (!await MakeRoomAsync(_central.AuthenticationFailureCounters, _options.MaxFailureRecords, ExpiredFailureRecord(now), ct))
        {
            // Not kept: this check is still limited per network, and the warning says the store is full.
            WarnNotKept("Failures", "Full", _options.MaxFailureRecords);
            return false;
        }

        var (newData, newPending, newEndsAtUtc) = RunningCheckList.Write([running]);
        _central.AuthenticationFailureCounters.Add(new AuthenticationFailureCounter
        {
            KeyHash = key,
            Failures = 0,
            LastFailureUtc = null,
            ExpiresAtUtc = now,
            RunningChecks = newData,
            Pending = newPending,
            PendingExpiresAtUtc = newEndsAtUtc
        });
        await _central.SaveChangesAsync(ct);
        _central.ChangeTracker.Clear();
        return true;
    }

    /// <summary>
    /// Counts one verified failure on the record of <paramref name="key"/>, from <paramref name="now"/>, and ends the
    /// running check the record holds for it. A missing or expired record is added or rewritten only under the insert
    /// lock, and otherwise not kept for this failure.
    /// </summary>
    private async Task CountFailureAsync(byte[] key, AuthenticationFailureCounter? record, long? runToken, DateTime now, bool holdsInsertLock, CancellationToken ct)
    {
        var expiresAtUtc = now + _options.FailureMemory;
        var live = IsLive(record, now);
        if (record is not null && (live || holdsInsertLock))
        {
            var previous = FailuresAt(record, now);
            var failures = previous == int.MaxValue ? int.MaxValue : previous + 1;
            var checks = live ? RunningCheckList.Live(record.RunningChecks, now) : [];
            checks.RemoveAll(c => c.Token == runToken);
            var (data, pending, endsAtUtc) = RunningCheckList.Write(checks);
            var updated = await _central.AuthenticationFailureCounters
                .Where(c => c.KeyHash == key)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Failures, failures)
                    .SetProperty(c => c.LastFailureUtc, (DateTime?)now)
                    .SetProperty(c => c.ExpiresAtUtc, expiresAtUtc)
                    .SetProperty(c => c.RunningChecks, data)
                    .SetProperty(c => c.Pending, pending)
                    .SetProperty(c => c.PendingExpiresAtUtc, endsAtUtc), ct);
            if (updated == 1)
                return;
        }

        if (!holdsInsertLock)
            return;

        if (!await MakeRoomAsync(_central.AuthenticationFailureCounters, _options.MaxFailureRecords, ExpiredFailureRecord(now), ct))
        {
            WarnNotKept("Failures", "Full", _options.MaxFailureRecords);
            return;
        }

        _central.AuthenticationFailureCounters.Add(new AuthenticationFailureCounter
        {
            KeyHash = key,
            Failures = 1,
            LastFailureUtc = now,
            ExpiresAtUtc = expiresAtUtc,
            RunningChecks = null,
            Pending = 0,
            PendingExpiresAtUtc = null
        });
        await _central.SaveChangesAsync(ct);
        _central.ChangeTracker.Clear();
    }

    /// <summary>
    /// Ends the check on the records that count it: removes its own entry, and drops entries that have expired. Failures
    /// and their times stay as they are. An entry already gone (it expired and was dropped) leaves newer checks alone.
    /// </summary>
    private async Task EndRunningCheckAsync(Check check, DateTime now, CancellationToken ct)
    {
        if (!check.RunsOnAccount && !check.RunsOnNetwork)
            return;

        var (accountRecord, networkRecord) = await ReadAsync(check.AccountKey, check.NetworkKey, ct);
        foreach (var (key, record, runs) in new[] { (check.AccountKey, accountRecord, check.RunsOnAccount), (check.NetworkKey, networkRecord, check.RunsOnNetwork) })
        {
            if (!runs || record?.RunningChecks is null)
                continue;

            var stored = RunningCheckList.Read(record.RunningChecks);
            var checks = stored.Where(c => c.EndsAtUtc > now && c.Token != check.RunToken).ToList();
            if (checks.Count == stored.Count)
                continue;

            var (data, pending, endsAtUtc) = RunningCheckList.Write(checks);
            await _central.AuthenticationFailureCounters
                .Where(c => c.KeyHash == key)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.RunningChecks, data)
                    .SetProperty(c => c.Pending, pending)
                    .SetProperty(c => c.PendingExpiresAtUtc, endsAtUtc), ct);
        }
    }

    /// <summary>
    /// Whether one more row fits below <paramref name="maxRecords"/>, after deleting up to
    /// <see cref="ExpiredRowsFreedPerInsert"/> expired rows when the table is full. The caller holds the table's insert
    /// lock, so no other transaction adds or deletes rows meanwhile and the count is exact.
    /// </summary>
    private static async Task<bool> MakeRoomAsync<T>(
        DbSet<T> table,
        int maxRecords,
        System.Linq.Expressions.Expression<Func<T, bool>> expired,
        CancellationToken ct) where T : class
    {
        var count = await table.LongCountAsync(ct);
        if (count < maxRecords)
            return true;

        var freed = await table.Where(expired).Take(ExpiredRowsFreedPerInsert).ExecuteDeleteAsync(ct);
        return count - freed < maxRecords;
    }

    private static System.Linq.Expressions.Expression<Func<AuthenticationFailureCounter, bool>> ExpiredFailureRecord(DateTime now) =>
        c => c.ExpiresAtUtc <= now && (c.PendingExpiresAtUtc == null || c.PendingExpiresAtUtc <= now);

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    /// <summary>Whether the record still counts anything: failures not yet forgotten, or checks still running.</summary>
    private static bool IsLive(AuthenticationFailureCounter? record, DateTime now) =>
        record is not null && (record.ExpiresAtUtc > now || record.PendingExpiresAtUtc > now);

    private static int FailuresAt(AuthenticationFailureCounter? record, DateTime now) =>
        record is not null && record.ExpiresAtUtc > now ? Math.Max(record.Failures, 0) : 0;

    /// <summary>The checks of the record still running at <paramref name="now"/>, each counted until its own end.</summary>
    private static int PendingAt(AuthenticationFailureCounter? record, DateTime now) =>
        RunningCheckList.Live(record?.RunningChecks, now).Count;

    private DateTime CooldownEnd(AuthenticationFailureCounter? record, DateTime now)
    {
        var failures = FailuresAt(record, now);
        return failures == 0 || record!.LastFailureUtc is not { } last
            ? DateTime.MinValue
            : last + AccountAuthenticationBackoffPolicy.Cooldown(failures, _options);
    }

    /// <summary>Whether the record would be cooling down if all of its running checks failed.</summary>
    private bool RunningChecksCouldStartCooldown(AuthenticationFailureCounter? record, DateTime now)
    {
        var pending = PendingAt(record, now);
        if (pending == 0)
            return false;

        var failures = (int)Math.Min((long)FailuresAt(record, now) + pending, int.MaxValue);
        return AccountAuthenticationBackoffPolicy.Cooldown(failures, _options) > TimeSpan.Zero;
    }

    private static string AccountLock(byte[] accountKey) => AccountLockPrefix + Convert.ToHexString(accountKey);

    /// <summary>A failure of the store itself, never a cancellation of the request.</summary>
    private static bool IsStoreFailure(Exception ex, CancellationToken ct) =>
        !(ex is OperationCanceledException && ct.IsCancellationRequested)
        && ex is DbException or DbUpdateException or TimeoutException or InvalidOperationException or OperationCanceledException;

    private AccountBackoffDecision Unavailable(string tag, string reason)
    {
        _logger.LogError(
            "Account authentication backoff is unavailable; the password check runs under the network limit only. AccountTag={AccountTag} Reason={Reason}",
            tag,
            reason);
        return AccountBackoffDecision.Unavailable(tag);
    }

    private Check Refused(AccountBackoffDecision decision) => new(this, decision, [], [], false, false, 0);

    private void LogVerdictNotRecorded(Check check, string verdict, string reason) =>
        _logger.LogWarning(
            "Account authentication backoff could not record a check's verdict; a failure is then limited per network only, and a running check counts until it expires. AccountTag={AccountTag} Verdict={Verdict} Reason={Reason}",
            check.Decision.AccountTag,
            verdict,
            reason);

    /// <summary>A new record could not be kept: the table is full, or its insert lock busy. At most one warning per process per five minutes.</summary>
    private void WarnNotKept(string store, string reason, int capacity)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _capacityWarnedAtTicks);
        if (last != 0 && now - last < (long)CapacityWarningInterval.TotalMilliseconds)
            return;
        if (Interlocked.CompareExchange(ref _capacityWarnedAtTicks, now, last) != last)
            return;

        _logger.LogWarning(
            "Account authentication backoff did not keep a new record; the attempt is limited per network only. Store={Store} Reason={Reason} Capacity={Capacity}",
            store,
            reason,
            capacity);
    }

    /// <summary>
    /// One check. Only a check that was allowed records anything, and only its first verdict counts; disposing it without
    /// a verdict ends it as undecided.
    /// </summary>
    private sealed class Check(
        CentralDbAccountAuthenticationBackoff store,
        AccountBackoffDecision decision,
        byte[] accountKey,
        byte[] networkKey,
        bool runsOnAccount,
        bool runsOnNetwork,
        long runToken) : IAccountAuthenticationCheck
    {
        private int _ended;

        public AccountBackoffDecision Decision => decision;

        public byte[] AccountKey => accountKey;

        public byte[] NetworkKey => networkKey;

        public bool RunsOnAccount => runsOnAccount;

        public bool RunsOnNetwork => runsOnNetwork;

        /// <summary>The token of the check's own entry in the records' running checks.</summary>
        public long RunToken => runToken;

        public Task RecordFailureAsync() => TryEnd() ? store.RecordFailureAsync(this) : Task.CompletedTask;

        public Task RecordSuccessAsync() => TryEnd() ? store.RecordSuccessAsync(this) : Task.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            if (TryEnd() && (runsOnAccount || runsOnNetwork))
                await store.EndUndecidedAsync(this);
        }

        private bool TryEnd() => decision.Allowed && Interlocked.Exchange(ref _ended, 1) == 0;
    }
}

/// <summary>One running check of a record: a random token and the moment it stops counting.</summary>
internal readonly record struct RunningCheck(long Token, DateTime EndsAtUtc);

/// <summary>
/// The encoding of <see cref="AuthenticationFailureCounter.RunningChecks"/>: per check 16 bytes, its end (UTC ticks) and
/// its token, little-endian; null when no check runs.
/// </summary>
internal static class RunningCheckList
{
    public const int EntryLength = 16;

    public const int MaxEntries = Persistence.Central.Configurations.AuthenticationFailureCounterConfiguration.RunningChecksMaxLength / EntryLength;

    public static long NewToken() => BinaryPrimitives.ReadInt64LittleEndian(RandomNumberGenerator.GetBytes(8));

    public static List<RunningCheck> Read(byte[]? data)
    {
        var checks = new List<RunningCheck>();
        if (data is null)
            return checks;

        for (var offset = 0; offset + EntryLength <= data.Length; offset += EntryLength)
        {
            var ticks = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(offset, 8));
            var token = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(offset + 8, 8));
            if (ticks >= DateTime.MinValue.Ticks && ticks <= DateTime.MaxValue.Ticks)
                checks.Add(new RunningCheck(token, new DateTime(ticks, DateTimeKind.Utc)));
        }

        return checks;
    }

    /// <summary>The checks still running at <paramref name="now"/>.</summary>
    public static List<RunningCheck> Live(byte[]? data, DateTime now) => Read(data).Where(c => c.EndsAtUtc > now).ToList();

    /// <summary>The column values for <paramref name="checks"/>: the encoded list, their number, and their latest end.</summary>
    public static (byte[]? Data, int Count, DateTime? LatestEndUtc) Write(IReadOnlyCollection<RunningCheck> checks)
    {
        if (checks.Count == 0)
            return (null, 0, null);

        var data = new byte[checks.Count * EntryLength];
        var offset = 0;
        foreach (var check in checks)
        {
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(offset, 8), check.EndsAtUtc.Ticks);
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(offset + 8, 8), check.Token);
            offset += EntryLength;
        }

        return (data, checks.Count, checks.Max(c => c.EndsAtUtc));
    }
}

/// <summary>The time limits of <see cref="CentralDbAccountAuthenticationBackoff"/>'s steps.</summary>
internal sealed record StoreTimeouts(
    TimeSpan Begin,
    TimeSpan BeginLock,
    TimeSpan BeginInsertLock,
    TimeSpan Verdict,
    TimeSpan VerdictLock,
    TimeSpan VerdictInsertLock)
{
    public static readonly StoreTimeouts Default = new(
        CentralDbAccountAuthenticationBackoff.StoreTimeout,
        CentralDbAccountAuthenticationBackoff.LockTimeout,
        CentralDbAccountAuthenticationBackoff.InsertLockTimeout,
        CentralDbAccountAuthenticationBackoff.VerdictTimeout,
        CentralDbAccountAuthenticationBackoff.VerdictLockTimeout,
        CentralDbAccountAuthenticationBackoff.VerdictInsertLockTimeout);
}

/// <summary>
/// The HMAC key of the account backoff records. Every Web and Api process must use the same key, or they would count
/// one account under different keys; by default it is derived from <c>ENCRYPTION_MASTER_KEY</c> with HKDF-SHA256 for
/// this purpose only, so no new secret is needed and the encryption key itself is never used. Replacing the master key
/// only starts the counts again.
/// </summary>
public sealed class AccountAuthenticationBackoffKey
{
    public const string Purpose = "Wasla.AuthenticationBackoff.RecordKey.v1";

    public AccountAuthenticationBackoffKey(byte[] value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length != 32)
            throw new ArgumentException("The account backoff key must be 32 bytes.", nameof(value));
        Value = value;
    }

    internal byte[] Value { get; }

    public static AccountAuthenticationBackoffKey FromMasterKey() => new(AesSecretManager.DeriveKey(Purpose));
}

/// <summary>
/// Keys of the account backoff records: HMAC-SHA256 over the audience, the resolved tenant and the email trimmed and
/// upper-cased (invariant), and for a network record also the client network. The email and the address never appear in
/// a key, a tag or a log line.
/// </summary>
internal sealed class AccountAuthenticationBackoffKeys(byte[] key)
{
    private const string Version = "wasla-auth-backoff-v1";

    public byte[] Account(AuthenticationAccount account)
    {
        var scope = account.Audience switch
        {
            AuthenticationAudience.Tenant => "tenant:" + account.TenantId.ToString("N"),
            AuthenticationAudience.CentralAdmin => "central-admin",
            _ => throw new ArgumentOutOfRangeException(nameof(account), account.Audience, "Unknown authentication audience.")
        };
        return Hash(Version + "\naccount\n" + scope + "\n" + NormalizeEmail(account.Email));
    }

    public byte[] AccountOnNetwork(byte[] accountKey, string clientNetwork) =>
        Hash(Version + "\nnetwork\n" + Convert.ToHexString(accountKey) + "\n" + clientNetwork);

    /// <summary>Twelve hex characters for log lines; not the record key.</summary>
    public string Tag(byte[] accountKey) =>
        Convert.ToHexString(Hash(Version + "\ntag\n" + Convert.ToHexString(accountKey)), 0, 6).ToLowerInvariant();

    public static string NormalizeEmail(string? email) => (email ?? string.Empty).Trim().ToUpperInvariant();

    private byte[] Hash(string value) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value));
}
