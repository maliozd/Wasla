using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Wasla.Infrastructure.Security.RateLimiting;

namespace Wasla.UnitTests.Auth;

/// <summary>
/// The per-network limit of the password checks (WAS-99, <see cref="CredentialAttemptLimiter"/>) on its own, with a
/// manual clock: attempts and failures are limited separately, and an attempt counts as a possible failure until it
/// reports its result. Central Admin login is used because its partitions need no tenant. Addresses are documentation
/// ranges.
/// </summary>
public sealed class CredentialAttemptLimiterTests
{
    private const string Policy = AuthenticationRateLimitPolicies.CentralAdminLogin;

    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 12, 8, 0, 0, TimeSpan.Zero));

    [Fact]
    public void SuccessfulAttempts_UseNoFailure_AndFailuresAreLimitedOnTheirOwn()
    {
        var limiter = Create(permitLimit: 100, failureLimit: 3);

        for (var i = 0; i < 50; i++)
            Attempt(limiter, "198.51.100.10", CredentialAttemptResult.Succeeded);

        for (var i = 0; i < 3; i++)
            Assert.True(Attempt(limiter, "198.51.100.10", CredentialAttemptResult.Failed));

        using var refused = limiter.TryAcquire(Policy, Request("198.51.100.10"));
        Assert.False(refused.IsAcquired);
        Assert.Equal(TimeSpan.FromMinutes(5), refused.RetryAfter);
    }

    [Fact]
    public void Attempts_AreLimited_EvenWhenTheyAllSucceed()
    {
        var limiter = Create(permitLimit: 4, failureLimit: 2);

        for (var i = 0; i < 4; i++)
            Assert.True(Attempt(limiter, "198.51.100.10", CredentialAttemptResult.Succeeded));

        Assert.False(Attempt(limiter, "198.51.100.10", CredentialAttemptResult.Succeeded));
    }

    [Fact]
    public void AnAttemptThatReportsNothing_CountsAsAFailure_AndNotCheckedCountsAsNone()
    {
        var limiter = Create(permitLimit: 100, failureLimit: 2);

        for (var i = 0; i < 10; i++)
            Assert.True(Attempt(limiter, "198.51.100.10", CredentialAttemptResult.NotChecked));

        using (var unreported = limiter.TryAcquire(Policy, Request("198.51.100.10")))
            Assert.True(unreported.IsAcquired);
        Assert.True(Attempt(limiter, "198.51.100.10", null));

        Assert.False(Attempt(limiter, "198.51.100.10", CredentialAttemptResult.Succeeded));
    }

    [Fact]
    public void AttemptsStillBeingChecked_CountAgainstTheFailures_AndAreRefusedForOneSecond()
    {
        var limiter = Create(permitLimit: 100, failureLimit: 3);
        var running = Enumerable.Range(0, 3).Select(_ => limiter.TryAcquire(Policy, Request("198.51.100.10"))).ToList();
        Assert.All(running, lease => Assert.True(lease.IsAcquired));

        using (var refused = limiter.TryAcquire(Policy, Request("198.51.100.10")))
        {
            Assert.False(refused.IsAcquired);
            Assert.Equal(CredentialAttemptLimiter.InFlightRetryAfter, refused.RetryAfter);
        }

        running[0].Complete(CredentialAttemptResult.Succeeded);
        running[0].Dispose();
        Assert.True(Attempt(limiter, "198.51.100.10", CredentialAttemptResult.Succeeded));

        running[1].Dispose();
        running[2].Dispose();
        Assert.True(Attempt(limiter, "198.51.100.10", CredentialAttemptResult.Failed));
        Assert.False(Attempt(limiter, "198.51.100.10", CredentialAttemptResult.Succeeded));
    }

    [Fact]
    public async Task ConcurrentAttempts_NeverGetMoreThanTheFailureLimit()
    {
        var limiter = Create(permitLimit: 1_000, failureLimit: 7);

        var leases = await Task.WhenAll(Enumerable.Range(0, 300).Select(_ => Task.Run(() => limiter.TryAcquire(Policy, Request("198.51.100.10")))));

        Assert.Equal(7, leases.Count(lease => lease.IsAcquired));
        foreach (var lease in leases)
            lease.Dispose();
    }

    [Fact]
    public void ANewWindow_StartsFromZero_AndAttemptsOfTheEndedWindowDoNotCountInIt()
    {
        var limiter = Create(permitLimit: 100, failureLimit: 2);
        var late = limiter.TryAcquire(Policy, Request("198.51.100.10"));
        Assert.True(Attempt(limiter, "198.51.100.10", CredentialAttemptResult.Failed));
        Assert.False(Attempt(limiter, "198.51.100.10", CredentialAttemptResult.Failed));

        _clock.Advance(TimeSpan.FromMinutes(5));
        late.Dispose();

        Assert.True(Attempt(limiter, "198.51.100.10", CredentialAttemptResult.Failed));
        Assert.True(Attempt(limiter, "198.51.100.10", CredentialAttemptResult.Failed));
        Assert.False(Attempt(limiter, "198.51.100.10", CredentialAttemptResult.Failed));
    }

    [Fact]
    public void EachClientNetwork_HasItsOwnAllowance_AndEndedPartitionsAreDropped()
    {
        var limiter = Create(permitLimit: 100, failureLimit: 1);
        Assert.True(Attempt(limiter, "198.51.100.10", CredentialAttemptResult.Failed));
        Assert.False(Attempt(limiter, "198.51.100.10", CredentialAttemptResult.Failed));
        Assert.True(Attempt(limiter, "198.51.100.11", CredentialAttemptResult.Failed));
        // One IPv6 /64 is one client.
        Assert.True(Attempt(limiter, "2001:db8:1:2::1", CredentialAttemptResult.Failed));
        Assert.False(Attempt(limiter, "2001:db8:1:2::ffff", CredentialAttemptResult.Failed));
        Assert.Equal(3, limiter.PartitionCount);

        _clock.Advance(TimeSpan.FromMinutes(6));
        Assert.True(Attempt(limiter, "203.0.113.1", CredentialAttemptResult.Succeeded));

        Assert.Equal(1, limiter.PartitionCount);
    }

    private CredentialAttemptLimiter Create(int permitLimit, int failureLimit)
    {
        var options = new AuthenticationRateLimitOptions
        {
            CentralAdminLogin = new CredentialAttemptRule { PermitLimit = permitLimit, FailureLimit = failureLimit, Window = TimeSpan.FromMinutes(5) }
        };
        Assert.True(new AuthenticationRateLimitOptionsValidator().Validate(null, options).Succeeded);
        return new CredentialAttemptLimiter(Options.Create(options), _clock);
    }

    /// <summary>One attempt that ends with <paramref name="result"/> (or reports nothing). False when it was refused.</summary>
    private static bool Attempt(CredentialAttemptLimiter limiter, string address, CredentialAttemptResult? result)
    {
        var context = Request(address);
        using var lease = limiter.TryAcquire(Policy, context);
        if (!lease.IsAcquired)
            return false;

        Assert.Same(lease, context.Features.Get<ICredentialAttemptFeature>());
        if (result is not null)
            CredentialAttempts.Complete(context, result.Value);
        return true;
    }

    private static DefaultHttpContext Request(string address)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(address);
        return context;
    }
}
