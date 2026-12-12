using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Wasla.Infrastructure.Security.RateLimiting;

/// <summary>How a password check that held a <see cref="CredentialAttemptLease"/> ended.</summary>
public enum CredentialAttemptResult
{
    /// <summary>Anything that is not a verified password: a wrong or unknown login, an invalid form, an error. The default.</summary>
    Failed = 0,

    /// <summary>The password was verified.</summary>
    Succeeded = 1,

    /// <summary>No password was checked, because the account was in its cooldown (<see cref="Wasla.Application.Abstractions.Auth.IAccountAuthenticationBackoff"/>).</summary>
    NotChecked = 2
}

/// <summary>The request's credential attempt, set by the limiter for the action to report how the check ended.</summary>
public interface ICredentialAttemptFeature
{
    void Complete(CredentialAttemptResult result);
}

public static class CredentialAttempts
{
    /// <summary>Reports how the request's password check ended. Without a limited attempt on the request it does nothing.</summary>
    public static void Complete(HttpContext context, CredentialAttemptResult result) =>
        context.Features.Get<ICredentialAttemptFeature>()?.Complete(result);
}

/// <summary>
/// The per-network limit of the password-check endpoints (tenant login, Central Admin login, the Api credential check),
/// WAS-99. A partition is the policy, the resolved tenant (tenant-scoped policies) and the client network, as in
/// <see cref="AuthenticationRateLimiting.PartitionKey"/>. In each fixed window a partition allows at most
/// <see cref="AuthenticationRateLimitRule.PermitLimit"/> attempts and at most <see cref="CredentialAttemptRule.FailureLimit"/>
/// failed ones: a successful login uses an attempt but no failure, so the people of one restaurant signing in behind one
/// router at a shift change are not refused because of each other, while wrong passwords are limited as before.
/// </summary>
/// <remarks>
/// An attempt is counted as a possible failure from the moment it is let through until it reports its result, so
/// concurrent attempts can never use more failures than the limit. Counters are in process memory: each process and
/// instance counts on its own and a restart clears them. Partitions are dropped once their window has ended.
/// </remarks>
public sealed class CredentialAttemptLimiter
{
    /// <summary>The retry delay of an attempt refused only because other attempts are still being checked.</summary>
    public static readonly TimeSpan InFlightRetryAfter = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    private readonly AuthenticationRateLimitOptions _options;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private DateTime _nextSweepUtc = DateTime.MinValue;

    public CredentialAttemptLimiter(IOptions<AuthenticationRateLimitOptions> options, TimeProvider time)
    {
        _options = options.Value;
        _time = time;
    }

    public AuthenticationRateLimitRule Rule(string policy) => _options.CredentialRule(policy);

    /// <summary>Partitions currently held; for tests.</summary>
    internal int PartitionCount
    {
        get
        {
            lock (_gate)
                return _windows.Count;
        }
    }

    /// <summary>
    /// Lets the attempt through or refuses it. A lease that is let through is the request's
    /// <see cref="ICredentialAttemptFeature"/> until it is disposed; it counts as a failure unless the request reports
    /// otherwise (<see cref="CredentialAttempts.Complete"/>).
    /// </summary>
    public CredentialAttemptLease TryAcquire(string policy, HttpContext context)
    {
        var rule = _options.CredentialRule(policy);
        var key = policy + "|" + AuthenticationRateLimiting.PartitionKey(policy, context);
        CredentialAttemptLease lease;

        lock (_gate)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            SweepIfDue(now);

            if (!_windows.TryGetValue(key, out var window) || now >= window.EndsAtUtc)
            {
                // Attempts of an ended window that are still running report to their own, dropped window.
                window = new Window(now + rule.Window);
                _windows[key] = window;
            }

            if (window.Attempts >= rule.PermitLimit || window.Failures >= rule.FailureLimit)
            {
                lease = CredentialAttemptLease.Rejected(window.EndsAtUtc - now);
            }
            else if (window.Failures + window.InFlight >= rule.FailureLimit)
            {
                var untilWindowEnds = window.EndsAtUtc - now;
                lease = CredentialAttemptLease.Rejected(untilWindowEnds < InFlightRetryAfter ? untilWindowEnds : InFlightRetryAfter);
            }
            else
            {
                window.Attempts++;
                window.InFlight++;
                lease = new CredentialAttemptLease(this, window);
            }
        }

        if (lease.IsAcquired)
            context.Features.Set<ICredentialAttemptFeature>(lease);
        return lease;
    }

    internal void Release(Window window, CredentialAttemptResult result)
    {
        lock (_gate)
        {
            window.InFlight--;
            if (result == CredentialAttemptResult.Failed)
                window.Failures++;
        }
    }

    private void SweepIfDue(DateTime now)
    {
        if (now < _nextSweepUtc)
            return;

        _nextSweepUtc = now + SweepInterval;
        List<string>? ended = null;
        foreach (var (key, window) in _windows)
        {
            if (now >= window.EndsAtUtc)
                (ended ??= []).Add(key);
        }

        if (ended is not null)
        {
            foreach (var key in ended)
                _windows.Remove(key);
        }
    }

    internal sealed class Window(DateTime endsAtUtc)
    {
        public DateTime EndsAtUtc { get; } = endsAtUtc;

        public int Attempts { get; set; }

        public int Failures { get; set; }

        public int InFlight { get; set; }
    }
}

/// <summary>
/// One attempt of <see cref="CredentialAttemptLimiter"/>. Disposing a lease that was let through ends the attempt with
/// the result the request reported, or <see cref="CredentialAttemptResult.Failed"/>.
/// </summary>
public sealed class CredentialAttemptLease : ICredentialAttemptFeature, IDisposable
{
    private readonly CredentialAttemptLimiter? _limiter;
    private readonly CredentialAttemptLimiter.Window? _window;
    private CredentialAttemptResult _result = CredentialAttemptResult.Failed;
    private int _released;

    internal CredentialAttemptLease(CredentialAttemptLimiter limiter, CredentialAttemptLimiter.Window window)
    {
        _limiter = limiter;
        _window = window;
        IsAcquired = true;
    }

    private CredentialAttemptLease(TimeSpan retryAfter)
    {
        RetryAfter = retryAfter > TimeSpan.Zero ? retryAfter : TimeSpan.FromSeconds(1);
    }

    public bool IsAcquired { get; }

    /// <summary>For a refused attempt: how long until it may be tried again. Zero for an attempt that was let through.</summary>
    public TimeSpan RetryAfter { get; }

    internal static CredentialAttemptLease Rejected(TimeSpan retryAfter) => new(retryAfter);

    public void Complete(CredentialAttemptResult result) => _result = result;

    public void Dispose()
    {
        if (_limiter is null || Interlocked.Exchange(ref _released, 1) != 0)
            return;
        _limiter.Release(_window!, _result);
    }
}
