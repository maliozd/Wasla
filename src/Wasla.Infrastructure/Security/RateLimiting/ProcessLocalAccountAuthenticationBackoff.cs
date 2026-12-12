using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Auth;

namespace Wasla.Infrastructure.Security.RateLimiting;

/// <summary>
/// The account backoff of WAS-99 with its records in this process's memory: two size-limited caches, one for failure
/// records and one for known networks. Each process counts on its own and a restart clears the records, so Web and Api
/// and several instances do not share one budget yet; the shared store waits for the CentralDb schema decision.
/// </summary>
/// <remarks>
/// Every record is keyed by an HMAC under a key drawn once per process, never by the email or the address. Two failure
/// records count each failure: one for the account (every network) and one for the account on the client network. The
/// account-wide record does not apply on a network that is known for the account, so failures from elsewhere cannot keep
/// its users out there; the account-and-network record always applies. When a cache is full, new records are not kept
/// (and the cache compacts its oldest); the per-network limit still applies to those attempts.
/// </remarks>
internal sealed class ProcessLocalAccountAuthenticationBackoff : IAccountAuthenticationBackoff, IDisposable
{
    private static readonly TimeSpan CapacityWarningInterval = TimeSpan.FromMinutes(5);

    private readonly AccountAuthenticationBackoffKeys _keys = new(RandomNumberGenerator.GetBytes(32));
    private readonly AccountAuthenticationBackoffOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<ProcessLocalAccountAuthenticationBackoff> _logger;
    private readonly object _gate = new();
    private readonly MemoryCache _failures;
    private readonly MemoryCache _knownNetworks;
    private DateTime _capacityWarnedAtUtc = DateTime.MinValue;

    public ProcessLocalAccountAuthenticationBackoff(
        IOptions<AccountAuthenticationBackoffOptions> options,
        TimeProvider time,
        ILogger<ProcessLocalAccountAuthenticationBackoff> logger)
    {
        _options = options.Value;
        _time = time;
        _logger = logger;
        _failures = new MemoryCache(new MemoryCacheOptions { SizeLimit = _options.MaxFailureRecords });
        _knownNetworks = new MemoryCache(new MemoryCacheOptions { SizeLimit = _options.MaxKnownNetworkRecords });
    }

    /// <summary>Failure records held; for tests.</summary>
    internal int FailureRecordCount => _failures.Count;

    /// <summary>Known networks held; for tests.</summary>
    internal int KnownNetworkCount => _knownNetworks.Count;

    public Task<AccountBackoffDecision> TryBeginAsync(AuthenticationAccount account, string clientNetwork, CancellationToken ct)
    {
        var accountKey = _keys.Account(account);
        var networkKey = _keys.AccountOnNetwork(accountKey, clientNetwork);
        var tag = _keys.Tag(accountKey);

        lock (_gate)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            var accountRecord = Current(accountKey, now);
            var networkRecord = Current(networkKey, now);

            var coolingDownUntil = CooldownEnd(networkRecord);
            if (!IsKnown(networkKey, now))
            {
                var accountWide = CooldownEnd(accountRecord);
                if (accountWide > coolingDownUntil)
                    coolingDownUntil = accountWide;
            }

            if (coolingDownUntil > now)
                return Task.FromResult(AccountBackoffDecision.CoolingDown(coolingDownUntil - now, tag));

            CountFailure(accountKey, accountRecord, now);
            CountFailure(networkKey, networkRecord, now);
        }

        return Task.FromResult(AccountBackoffDecision.Allow(tag));
    }

    public Task RecordSuccessAsync(AuthenticationAccount account, string clientNetwork, CancellationToken ct)
    {
        var accountKey = _keys.Account(account);
        var networkKey = _keys.AccountOnNetwork(accountKey, clientNetwork);

        lock (_gate)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            Refund(accountKey);
            Refund(networkKey);
            _knownNetworks.Set(networkKey, now, new MemoryCacheEntryOptions
            {
                Size = 1,
                AbsoluteExpirationRelativeToNow = _options.KnownNetworkLifetime
            });
            if (!_knownNetworks.TryGetValue(networkKey, out _))
                WarnCapacity("KnownNetworks", _options.MaxKnownNetworkRecords, now);
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _failures.Dispose();
        _knownNetworks.Dispose();
    }

    private FailureRecord? Current(string key, DateTime now)
    {
        if (!_failures.TryGetValue(key, out FailureRecord? record) || record is null)
            return null;

        // Forgotten: the count starts again, as if the record had expired.
        if (now - record.LastFailureUtc >= _options.FailureMemory)
            record.Failures = 0;
        return record;
    }

    private DateTime CooldownEnd(FailureRecord? record) =>
        record is null || record.Failures == 0
            ? DateTime.MinValue
            : record.LastFailureUtc + AccountAuthenticationBackoffPolicy.Cooldown(record.Failures, _options);

    private bool IsKnown(string networkKey, DateTime now) =>
        _knownNetworks.TryGetValue(networkKey, out DateTime signedInAtUtc)
        && now - signedInAtUtc < _options.KnownNetworkLifetime;

    private void CountFailure(string key, FailureRecord? record, DateTime now)
    {
        if (record is null)
        {
            record = new FailureRecord();
            // The memory entry outlives its last use by the failure memory; whether the count still applies is decided
            // from the record's own time, so a stale entry never extends a cooldown.
            _failures.Set(key, record, new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = _options.FailureMemory });
            if (!_failures.TryGetValue(key, out _))
                WarnCapacity("Failures", _options.MaxFailureRecords, now);
        }

        if (record.Failures < int.MaxValue)
            record.Failures++;
        record.LastFailureUtc = now;
    }

    private void Refund(string key)
    {
        if (_failures.TryGetValue(key, out FailureRecord? record) && record is not null && record.Failures > 0)
            record.Failures--;
    }

    private void WarnCapacity(string store, int capacity, DateTime now)
    {
        if (now - _capacityWarnedAtUtc < CapacityWarningInterval)
            return;

        _capacityWarnedAtUtc = now;
        _logger.LogWarning(
            "Account authentication backoff store is full; new records are not kept until older ones expire or are compacted. Store={Store} Capacity={Capacity}",
            store,
            capacity);
    }

    private sealed class FailureRecord
    {
        public int Failures { get; set; }

        public DateTime LastFailureUtc { get; set; }
    }
}

/// <summary>
/// Keys of the account backoff records: HMAC-SHA256 under a secret key over the audience, the resolved tenant and the
/// email trimmed and upper-cased (invariant), and for a network record also the client network. The email and the
/// address never appear in a key, a tag or a log line.
/// </summary>
internal sealed class AccountAuthenticationBackoffKeys(byte[] key)
{
    private const string Version = "wasla-auth-backoff-v1";

    public string Account(AuthenticationAccount account)
    {
        var scope = account.Audience switch
        {
            AuthenticationAudience.Tenant => "tenant:" + account.TenantId.ToString("N"),
            AuthenticationAudience.CentralAdmin => "central-admin",
            _ => throw new ArgumentOutOfRangeException(nameof(account), account.Audience, "Unknown authentication audience.")
        };
        return Hash(Version + "\naccount\n" + scope + "\n" + NormalizeEmail(account.Email));
    }

    public string AccountOnNetwork(string accountKey, string clientNetwork) =>
        Hash(Version + "\nnetwork\n" + accountKey + "\n" + clientNetwork);

    /// <summary>Twelve hex characters for log lines; not the record key.</summary>
    public string Tag(string accountKey) => Hash(Version + "\ntag\n" + accountKey)[..12];

    public static string NormalizeEmail(string? email) => (email ?? string.Empty).Trim().ToUpperInvariant();

    private string Hash(string value) =>
        Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
