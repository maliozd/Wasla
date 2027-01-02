using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Infrastructure.Couriers;

namespace Wasla.Infrastructure.Security.RateLimiting;

/// <summary>
/// Finds the courier of a request to the courier app's API (WAS-428) under two limits: a per-network one of missing and
/// wrong tokens (<see cref="AuthenticationRateLimitPolicies.CourierPhone"/>), and one of all requests of a token that works
/// (<see cref="AuthenticationRateLimitOptions.CourierPhoneRequests"/>). Over either a request is answered 429 before any
/// database is read.
/// </summary>
/// <remarks>
/// Phones share addresses: a mobile operator puts thousands behind one. So a token that worked before in this process is
/// never limited by its address, only by its own requests. Knowing a token accepts nothing, every request reads the courier
/// again; the one that finds nobody forgets it. After a restart no token is known, and a phone behind an address that is
/// over the limit waits for the window to end, which is why the window is short. Hashes are kept in memory only and never
/// logged.
/// </remarks>
public sealed class CourierPhoneAttempts(CredentialAttemptLimiter limiter, IOptions<AuthenticationRateLimitOptions> options, TimeProvider time)
{
    private const string Policy = AuthenticationRateLimitPolicies.CourierPhone;

    /// <summary>Names the limit per token in the log. No endpoint has it as its policy.</summary>
    private const string RequestsPolicy = "courier-phone-requests";

    private readonly ConcurrentDictionary<string, Requests> _known = new(StringComparer.Ordinal);

    /// <param name="Answered">The request was over a limit and has been answered.</param>
    public readonly record struct Result(ConnectedCourier? Courier, bool Answered = false);

    public async Task<Result> FindAsync(HttpContext context, string? token, ICourierPhoneAccess access)
    {
        var ct = context.RequestAborted;
        var hash = string.IsNullOrWhiteSpace(token) ? null : CourierCodes.HashSecret(token);
        if (hash is not null && _known.TryGetValue(hash, out var requests))
        {
            if (Count(requests) is { } wait)
                return await RejectAsync(context, RequestsPolicy, wait).ConfigureAwait(false);

            var known = await access.FindCourierAsync(token, ct).ConfigureAwait(false);
            if (known is null)
                _known.TryRemove(hash, out _);
            return new Result(known);
        }

        using var lease = await limiter.AcquireAsync(Policy, context, ct).ConfigureAwait(false);
        if (!lease.IsAcquired)
            return await RejectAsync(context, Policy, lease.RetryAfter).ConfigureAwait(false);

        // An error or a cancelled request says nothing about the token.
        lease.Complete(CredentialAttemptResult.NotChecked);
        var courier = hash is null ? null : await access.FindCourierAsync(token, ct).ConfigureAwait(false);
        lease.Complete(courier is null ? CredentialAttemptResult.Failed : CredentialAttemptResult.Succeeded);
        if (courier is not null)
            Count(_known.GetOrAdd(hash!, _ => new Requests()));
        return new Result(courier);
    }

    private TimeSpan? Count(Requests requests) => requests.Take(options.Value.CourierPhoneRequests, time.GetUtcNow().UtcDateTime);

    private static async Task<Result> RejectAsync(HttpContext context, string policy, TimeSpan retryAfter)
    {
        AuthenticationRateLimiting.LogRejection(context, policy, retryAfter);
        await AuthenticationRateLimiting.WriteJsonRejectionAsync(context, retryAfter, context.RequestAborted).ConfigureAwait(false);
        return new Result(null, Answered: true);
    }

    /// <summary>The requests of one token in its running window.</summary>
    private sealed class Requests
    {
        private readonly object _gate = new();
        private DateTime _endsAtUtc;
        private int _count;

        /// <summary>Counts a request, or says how long to wait when the window has no room for it.</summary>
        public TimeSpan? Take(AuthenticationRateLimitRule rule, DateTime nowUtc)
        {
            lock (_gate)
            {
                if (nowUtc >= _endsAtUtc)
                    (_endsAtUtc, _count) = (nowUtc + rule.Window, 0);
                if (_count >= rule.PermitLimit)
                    return _endsAtUtc - nowUtc;
                _count++;
                return null;
            }
        }
    }
}
