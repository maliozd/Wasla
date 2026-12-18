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

    /// <summary>
    /// No password was checked: the account was in its cooldown (<see cref="Wasla.Application.Abstractions.Auth.IAccountAuthenticationBackoff"/>),
    /// or a password change was refused for its new password before the current one was checked.
    /// </summary>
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
/// <para>
/// Checks still running and failures already confirmed are counted apart. A check runs only while the confirmed failures
/// plus the running checks stay below the failure limit, so even if every running check fails the limit holds, however
/// many attempts arrive at once. An attempt that finds no room because of running checks alone is not refused: it waits,
/// in arrival order, for one of them to end, at most <see cref="InFlightWait"/>. A check that succeeds frees its place
/// for the next waiting attempt, so the concurrent sign-ins of different people all go through; only an attempt still
/// waiting after <see cref="InFlightWait"/> is refused, for <see cref="InFlightRetryAfter"/>. No more attempts wait than
/// the window has attempts left.
/// </para>
/// <para>
/// Counters are in process memory: each process and instance counts on its own and a restart clears them. Partitions are
/// dropped once their window has ended.
/// </para>
/// </remarks>
public sealed class CredentialAttemptLimiter
{
    /// <summary>The retry delay of an attempt refused only because other attempts were still being checked.</summary>
    public static readonly TimeSpan InFlightRetryAfter = TimeSpan.FromSeconds(1);

    /// <summary>How long an attempt waits for running checks to make room before it is refused.</summary>
    public static readonly TimeSpan InFlightWait = TimeSpan.FromSeconds(10);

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

    /// <summary>How long an attempt waits for room; <see cref="InFlightWait"/>, shorter in tests.</summary>
    internal TimeSpan WaitLimit { get; init; } = InFlightWait;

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
    /// Lets the attempt through, possibly after waiting for running checks, or refuses it. A lease that is let through is
    /// the request's <see cref="ICredentialAttemptFeature"/> until it is disposed; it counts as a failure unless the
    /// request reports otherwise (<see cref="CredentialAttempts.Complete"/>).
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled while the attempt waited.</exception>
    public async ValueTask<CredentialAttemptLease> AcquireAsync(string policy, HttpContext context, CancellationToken ct)
    {
        var rule = _options.CredentialRule(policy);
        var key = policy + "|" + AuthenticationRateLimiting.PartitionKey(policy, context);
        Window window;
        LinkedListNode<Waiter> waiting;

        lock (_gate)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            SweepIfDue(now);

            if (!_windows.TryGetValue(key, out window!) || now >= window.EndsAtUtc)
            {
                // Attempts of an ended window that are still running or waiting go on in their own, dropped window.
                window = new Window(now + rule.Window, rule.PermitLimit, rule.FailureLimit);
                _windows[key] = window;
            }

            if (window.Attempts >= window.PermitLimit || window.Failures >= window.FailureLimit)
                return CredentialAttemptLease.Rejected(window.EndsAtUtc - now);

            if (window.Waiting.Count == 0 && window.HasRoom)
                return Admitted(context, window);

            // Every waiting attempt may still use one of the window's attempts.
            if (window.Attempts + window.Waiting.Count >= window.PermitLimit)
                return CredentialAttemptLease.Rejected(InFlightRefusal(window, now));

            waiting = window.Waiting.AddLast(new Waiter());
        }

        bool admitted;
        try
        {
            admitted = await waiting.Value.Decided.Task.WaitAsync(WaitLimit, _time, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            lock (_gate)
            {
                if (waiting.List is not null)
                {
                    // Still waiting: leave the queue. A cancelled request gets no answer; a timed-out one is refused.
                    window.Waiting.Remove(waiting);
                    ct.ThrowIfCancellationRequested();
                    return CredentialAttemptLease.Rejected(InFlightRefusal(window, _time.GetUtcNow().UtcDateTime));
                }
            }

            // Decided meanwhile.
            admitted = await waiting.Value.Decided.Task.ConfigureAwait(false);
            if (admitted && ct.IsCancellationRequested)
            {
                Release(window, CredentialAttemptResult.NotChecked);
                ct.ThrowIfCancellationRequested();
            }
        }

        if (admitted)
        {
            var lease = new CredentialAttemptLease(this, window);
            context.Features.Set<ICredentialAttemptFeature>(lease);
            return lease;
        }

        lock (_gate)
            return CredentialAttemptLease.Rejected(window.EndsAtUtc - _time.GetUtcNow().UtcDateTime);
    }

    internal void Release(Window window, CredentialAttemptResult result)
    {
        lock (_gate)
        {
            window.InFlight--;
            if (result == CredentialAttemptResult.Failed)
                window.Failures++;

            AdmitWaiting(window);
        }
    }

    /// <summary>Lets waiting attempts through, in arrival order, while there is room; refuses them all once the window is used up.</summary>
    private static void AdmitWaiting(Window window)
    {
        while (window.Waiting.First is { } next)
        {
            if (window.Attempts >= window.PermitLimit || window.Failures >= window.FailureLimit)
            {
                while (window.Waiting.First is { } refused)
                {
                    window.Waiting.RemoveFirst();
                    refused.Value.Decided.TrySetResult(false);
                }

                return;
            }

            if (!window.HasRoom)
                return;

            window.Waiting.RemoveFirst();
            window.Attempts++;
            window.InFlight++;
            next.Value.Decided.TrySetResult(true);
        }
    }

    private CredentialAttemptLease Admitted(HttpContext context, Window window)
    {
        window.Attempts++;
        window.InFlight++;
        var lease = new CredentialAttemptLease(this, window);
        context.Features.Set<ICredentialAttemptFeature>(lease);
        return lease;
    }

    private static TimeSpan InFlightRefusal(Window window, DateTime now)
    {
        var untilWindowEnds = window.EndsAtUtc - now;
        return untilWindowEnds < InFlightRetryAfter ? untilWindowEnds : InFlightRetryAfter;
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

    internal sealed class Window(DateTime endsAtUtc, int permitLimit, int failureLimit)
    {
        public DateTime EndsAtUtc { get; } = endsAtUtc;

        public int PermitLimit { get; } = permitLimit;

        public int FailureLimit { get; } = failureLimit;

        public int Attempts { get; set; }

        /// <summary>Confirmed failures.</summary>
        public int Failures { get; set; }

        /// <summary>Checks let through that have not reported yet; each may still fail.</summary>
        public int InFlight { get; set; }

        /// <summary>Attempts waiting for a running check to end, in arrival order.</summary>
        public LinkedList<Waiter> Waiting { get; } = new();

        /// <summary>Whether one more check fits even if it and every running check fail.</summary>
        public bool HasRoom => Failures + InFlight < FailureLimit;
    }

    internal sealed class Waiter
    {
        /// <summary>True when the attempt was let through, false when it was refused.</summary>
        public TaskCompletionSource<bool> Decided { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
