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
/// Every check runs in one short transaction of its own context (never the request's), under a transaction-owned
/// application lock on the account's key, so the checks of one account are serialized across every process and a
/// concurrent check sees the failure the previous one counted. A transaction that adds a record, or rewrites a record
/// that has expired, also takes the table's insert lock before it writes anything, and counts the table under it: the
/// record limits hold for concurrent inserts, and cleanup (which deletes only expired rows, under the same lock) never
/// waits for a row such a transaction holds. Locks are always taken in the order account, then insert.
/// </para>
/// <para>
/// Fail closed: when the records cannot be read or written (CentralDb unreachable, the tables missing) or the account's
/// lock is not granted within <see cref="LockTimeout"/>, <see cref="TryBeginAsync"/> answers
/// <see cref="AccountBackoffOutcome.Unavailable"/> and the caller refuses the attempt without checking the password.
/// The insert lock is different: a flood of new records (random emails) could keep it busy, and refusing every login
/// then would let the flood lock everyone out. When it is not granted within <see cref="InsertLockTimeout"/>, a missing
/// or expired record is simply not kept for that attempt, as when the table is full, and the attempt goes on under the
/// per-network limit. <see cref="RecordSuccessAsync"/> logs any store failure and returns: the password was right, and
/// its failure simply stays counted.
/// </para>
/// </remarks>
internal sealed class CentralDbAccountAuthenticationBackoff : IAccountAuthenticationBackoff, IAsyncDisposable, IDisposable
{
    public const string AccountLockPrefix = "Wasla.AuthenticationBackoff.Account:";
    public const string FailureRecordsLock = "Wasla.AuthenticationBackoff.FailureRecords";
    public const string KnownNetworkRecordsLock = "Wasla.AuthenticationBackoff.KnownNetworks";

    /// <summary>How long a check waits for its account's lock before it answers unavailable.</summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How long a check waits for a table's insert lock before it goes on without adding its record.</summary>
    public static readonly TimeSpan InsertLockTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Expired rows one insert may delete when its table is full.</summary>
    private const int ExpiredRowsFreedPerInsert = 100;

    private static readonly TimeSpan CapacityWarningInterval = TimeSpan.FromMinutes(5);
    private static long _capacityWarnedAtTicks;

    private readonly CentralDbContext _central;
    private readonly AccountAuthenticationBackoffKeys _keys;
    private readonly AccountAuthenticationBackoffOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<CentralDbAccountAuthenticationBackoff> _logger;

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

    public async Task<AccountBackoffDecision> TryBeginAsync(AuthenticationAccount account, string clientNetwork, CancellationToken ct)
    {
        var accountKey = _keys.Account(account);
        var networkKey = _keys.AccountOnNetwork(accountKey, clientNetwork);
        var tag = _keys.Tag(accountKey);

        try
        {
            _central.ChangeTracker.Clear();
            await using var transaction = await _central.Database.BeginTransactionAsync(ct);
            if (!await CentralTransactionLock.TryAcquireAsync(_central, AccountLock(accountKey), LockTimeout, ct))
                return Unavailable(tag, "AccountLockNotGranted");

            var now = Now();
            var records = await _central.AuthenticationFailureCounters.AsNoTracking()
                .Where(c => c.KeyHash == accountKey || c.KeyHash == networkKey)
                .ToListAsync(ct);
            var accountRecord = records.FirstOrDefault(r => r.KeyHash.AsSpan().SequenceEqual(accountKey));
            var networkRecord = records.FirstOrDefault(r => r.KeyHash.AsSpan().SequenceEqual(networkKey));
            var known = await _central.AuthenticationKnownNetworks.AsNoTracking()
                .AnyAsync(n => n.KeyHash == networkKey && n.ExpiresAtUtc > now, ct);

            var coolingDownUntil = CooldownEnd(networkRecord, now);
            if (!known)
            {
                var accountWide = CooldownEnd(accountRecord, now);
                if (accountWide > coolingDownUntil)
                    coolingDownUntil = accountWide;
            }

            if (coolingDownUntil > now)
            {
                await transaction.CommitAsync(ct);
                return AccountBackoffDecision.CoolingDown(coolingDownUntil - now, tag);
            }

            // A missing or expired record is added or rewritten only under the insert lock, taken before any write.
            var holdsInsertLock = false;
            if (!IsLive(accountRecord, now) || !IsLive(networkRecord, now))
            {
                holdsInsertLock = await CentralTransactionLock.TryAcquireAsync(_central, FailureRecordsLock, InsertLockTimeout, ct);
                if (!holdsInsertLock)
                    WarnNotKept("Failures", "InsertLockBusy", _options.MaxFailureRecords);
            }

            await CountFailureAsync(accountKey, accountRecord, now, holdsInsertLock, ct);
            await CountFailureAsync(networkKey, networkRecord, now, holdsInsertLock, ct);
            await transaction.CommitAsync(ct);
            return AccountBackoffDecision.Allow(tag);
        }
        catch (Exception ex) when (IsStoreFailure(ex, ct))
        {
            return Unavailable(tag, ex.GetType().Name);
        }
        finally
        {
            _central.ChangeTracker.Clear();
        }
    }

    public async Task RecordSuccessAsync(AuthenticationAccount account, string clientNetwork, CancellationToken ct)
    {
        var accountKey = _keys.Account(account);
        var networkKey = _keys.AccountOnNetwork(accountKey, clientNetwork);

        try
        {
            _central.ChangeTracker.Clear();
            await using var transaction = await _central.Database.BeginTransactionAsync(ct);
            if (!await CentralTransactionLock.TryAcquireAsync(_central, AccountLock(accountKey), LockTimeout, ct))
            {
                LogSuccessNotRecorded(_keys.Tag(accountKey), "AccountLockNotGranted");
                return;
            }

            var now = Now();
            // Only live records: an expired count no longer applies, and cleanup may be deleting it.
            await _central.AuthenticationFailureCounters
                .Where(c => (c.KeyHash == accountKey || c.KeyHash == networkKey) && c.ExpiresAtUtc > now && c.Failures > 0)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Failures, c => c.Failures - 1), ct);

            var expiresAtUtc = now + _options.KnownNetworkLifetime;
            var refreshed = await _central.AuthenticationKnownNetworks
                .Where(n => n.KeyHash == networkKey && n.ExpiresAtUtc > now)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(n => n.LastSignInUtc, now)
                    .SetProperty(n => n.ExpiresAtUtc, expiresAtUtc), ct);
            if (refreshed == 0)
            {
                if (!await CentralTransactionLock.TryAcquireAsync(_central, KnownNetworkRecordsLock, InsertLockTimeout, ct))
                {
                    await transaction.CommitAsync(ct);
                    WarnNotKept("KnownNetworks", "InsertLockBusy", _options.MaxKnownNetworkRecords);
                    return;
                }

                await _central.AuthenticationKnownNetworks.Where(n => n.KeyHash == networkKey).ExecuteDeleteAsync(ct);
                if (await MakeRoomAsync(_central.AuthenticationKnownNetworks, _options.MaxKnownNetworkRecords, n => n.ExpiresAtUtc <= now, ct))
                {
                    _central.AuthenticationKnownNetworks.Add(new AuthenticationKnownNetwork
                    {
                        KeyHash = networkKey,
                        LastSignInUtc = now,
                        ExpiresAtUtc = expiresAtUtc
                    });
                    await _central.SaveChangesAsync(ct);
                }
                else
                {
                    WarnNotKept("KnownNetworks", "Full", _options.MaxKnownNetworkRecords);
                }
            }

            await transaction.CommitAsync(ct);
        }
        catch (Exception ex) when (IsStoreFailure(ex, ct))
        {
            LogSuccessNotRecorded(_keys.Tag(accountKey), ex.GetType().Name);
        }
        finally
        {
            _central.ChangeTracker.Clear();
        }
    }

    public ValueTask DisposeAsync() => _central.DisposeAsync();

    public void Dispose() => _central.Dispose();

    /// <summary>
    /// Counts one failure on the record of <paramref name="key"/>. A live record is updated in place; a missing or expired
    /// one is added or rewritten only under the insert lock, and otherwise not kept for this attempt.
    /// </summary>
    private async Task CountFailureAsync(byte[] key, AuthenticationFailureCounter? record, DateTime now, bool holdsInsertLock, CancellationToken ct)
    {
        var expiresAtUtc = now + _options.FailureMemory;
        var live = IsLive(record, now);
        if (record is not null && (live || holdsInsertLock))
        {
            var failures = !live ? 1 : record.Failures == int.MaxValue ? int.MaxValue : record.Failures + 1;
            var updated = await _central.AuthenticationFailureCounters
                .Where(c => c.KeyHash == key)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Failures, failures)
                    .SetProperty(c => c.LastFailureUtc, now)
                    .SetProperty(c => c.ExpiresAtUtc, expiresAtUtc), ct);
            if (updated == 1)
                return;
        }

        // Missing, or deleted since it was read. Without the insert lock it is not added: that lock is never taken after
        // a write, so a transaction never waits for it while holding a row cleanup may need.
        if (!holdsInsertLock)
            return;

        if (!await MakeRoomAsync(_central.AuthenticationFailureCounters, _options.MaxFailureRecords, c => c.ExpiresAtUtc <= now, ct))
        {
            // Not kept: this attempt is still limited per network, and the warning says the store is full.
            WarnNotKept("Failures", "Full", _options.MaxFailureRecords);
            return;
        }

        _central.AuthenticationFailureCounters.Add(new AuthenticationFailureCounter
        {
            KeyHash = key,
            Failures = 1,
            LastFailureUtc = now,
            ExpiresAtUtc = expiresAtUtc
        });
        await _central.SaveChangesAsync(ct);
        _central.ChangeTracker.Clear();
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

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    private static bool IsLive(AuthenticationFailureCounter? record, DateTime now) => record is not null && record.ExpiresAtUtc > now;

    private DateTime CooldownEnd(AuthenticationFailureCounter? record, DateTime now) =>
        !IsLive(record, now) || record!.Failures == 0
            ? DateTime.MinValue
            : record.LastFailureUtc + AccountAuthenticationBackoffPolicy.Cooldown(record.Failures, _options);

    private static string AccountLock(byte[] accountKey) => AccountLockPrefix + Convert.ToHexString(accountKey);

    /// <summary>A failure of the store itself, never a cancellation of the request.</summary>
    private static bool IsStoreFailure(Exception ex, CancellationToken ct) =>
        !(ex is OperationCanceledException && ct.IsCancellationRequested)
        && ex is DbException or DbUpdateException or TimeoutException or InvalidOperationException or OperationCanceledException;

    private AccountBackoffDecision Unavailable(string tag, string reason)
    {
        _logger.LogError(
            "Account authentication backoff is unavailable; refusing the password check. AccountTag={AccountTag} Reason={Reason}",
            tag,
            reason);
        return AccountBackoffDecision.Unavailable(tag);
    }

    private void LogSuccessNotRecorded(string tag, string reason) =>
        _logger.LogWarning(
            "Account authentication backoff could not record a successful sign-in; the failure stays counted. AccountTag={AccountTag} Reason={Reason}",
            tag,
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
