using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Infrastructure.Couriers;

namespace Wasla.Infrastructure.Security.RateLimiting;

/// <summary>
/// Finds the courier of a request to the courier app's API (WAS-428) under a per-network limit of missing and wrong tokens
/// (<see cref="AuthenticationRateLimitPolicies.CourierPhone"/>). Over it a request is answered 429 before any database is read.
/// </summary>
/// <remarks>
/// Phones share addresses: a mobile operator puts thousands behind one. So a token that worked before in this process is
/// never limited by its address. Knowing a token accepts nothing, every request reads the courier again; the one that
/// finds nobody forgets it. After a restart no token is known, and a phone behind an address that is over the limit waits
/// for the window to end, which is why the window is short. Hashes are kept in memory only and never logged.
/// </remarks>
public sealed class CourierPhoneAttempts(CredentialAttemptLimiter limiter)
{
    private const string Policy = AuthenticationRateLimitPolicies.CourierPhone;

    private readonly ConcurrentDictionary<string, byte> _known = new(StringComparer.Ordinal);

    /// <param name="Answered">The request was over the limit and has been answered.</param>
    public readonly record struct Result(ConnectedCourier? Courier, bool Answered = false);

    public async Task<Result> FindAsync(HttpContext context, string? token, ICourierPhoneAccess access)
    {
        var ct = context.RequestAborted;
        var hash = string.IsNullOrWhiteSpace(token) ? null : CourierCodes.HashSecret(token);
        if (hash is not null && _known.ContainsKey(hash))
        {
            var known = await access.FindCourierAsync(token, ct).ConfigureAwait(false);
            if (known is null)
                _known.TryRemove(hash, out _);
            return new Result(known);
        }

        using var lease = await limiter.AcquireAsync(Policy, context, ct).ConfigureAwait(false);
        if (!lease.IsAcquired)
        {
            AuthenticationRateLimiting.LogRejection(context, Policy, lease.RetryAfter);
            await AuthenticationRateLimiting.WriteJsonRejectionAsync(context, lease.RetryAfter, ct).ConfigureAwait(false);
            return new Result(null, Answered: true);
        }

        // An error or a cancelled request says nothing about the token.
        lease.Complete(CredentialAttemptResult.NotChecked);
        var courier = hash is null ? null : await access.FindCourierAsync(token, ct).ConfigureAwait(false);
        lease.Complete(courier is null ? CredentialAttemptResult.Failed : CredentialAttemptResult.Succeeded);
        if (courier is not null)
            _known.TryAdd(hash!, 0);
        return new Result(courier);
    }
}
