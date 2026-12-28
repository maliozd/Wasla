using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Wasla.Infrastructure.Security.RateLimiting;

namespace Wasla.UnitTests.Auth;

/// <summary>
/// The per-network limit of the password checks (WAS-99, <see cref="CredentialAttemptLimiter"/>) on its own, with a
/// manual clock: attempts and failures are limited separately, and an attempt counts as a possible failure until it
/// reports its result; an attempt that finds no room only because of running checks waits for them. Central Admin login is used because its partitions need no tenant. Addresses are documentation
/// ranges.
/// </summary>
public sealed class CredentialAttemptLimiterTests
{
    private const string Policy = AuthenticationRateLimitPolicies.CentralAdminLogin;

    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 12, 8, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task SuccessfulAttempts_UseNoFailure_AndFailuresAreLimitedOnTheirOwn()
    {
        var limiter = Create(permitLimit: 100, failureLimit: 3);

        for (var i = 0; i < 50; i++)
            await AttemptAsync(limiter, "198.51.100.10", CredentialAttemptResult.Succeeded);

        for (var i = 0; i < 3; i++)
            Assert.True(await AttemptAsync(limiter, "198.51.100.10", CredentialAttemptResult.Failed));

        using var refused = await AcquireAsync(limiter, "198.51.100.10");
        Assert.False(refused.IsAcquired);
        Assert.Equal(TimeSpan.FromMinutes(5), refused.RetryAfter);
    }

    [Fact]
    public async Task Attempts_AreLimited_EvenWhenTheyAllSucceed()
    {
        var limiter = Create(permitLimit: 4, failureLimit: 2);

        for (var i = 0; i < 4; i++)
            Assert.True(await AttemptAsync(limiter, "198.51.100.10", CredentialAttemptResult.Succeeded));

        Assert.False(await AttemptAsync(limiter, "198.51.100.10", CredentialAttemptResult.Succeeded));
    }

    [Fact]
    public async Task AnAttemptThatReportsNothing_CountsAsAFailure_AndNotCheckedCountsAsNone()
    {
        var limiter = Create(permitLimit: 100, failureLimit: 2);

        for (var i = 0; i < 10; i++)
            Assert.True(await AttemptAsync(limiter, "198.51.100.10", CredentialAttemptResult.NotChecked));

        using (var unreported = await AcquireAsync(limiter, "198.51.100.10"))
            Assert.True(unreported.IsAcquired);
        Assert.True(await AttemptAsync(limiter, "198.51.100.10", null));

        Assert.False(await AttemptAsync(limiter, "198.51.100.10", CredentialAttemptResult.Succeeded));
    }

    [Fact]
    public async Task AnAttemptBehindRunningChecks_Waits_AndGoesThroughWhenOneOfThemSucceeds()
    {
        var limiter = Create(permitLimit: 100, failureLimit: 3);
        var running = new List<CredentialAttemptLease>();
        for (var i = 0; i < 3; i++)
            running.Add(await AcquireAsync(limiter, "198.51.100.10"));
        Assert.All(running, lease => Assert.True(lease.IsAcquired));

        // Three running checks could all fail, so a fourth does not run yet; it is not refused either.
        var waiting = AcquireAsync(limiter, "198.51.100.10").AsTask();
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted);

        running[0].Complete(CredentialAttemptResult.Succeeded);
        running[0].Dispose();
        using (var admitted = await waiting.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))
        {
            Assert.True(admitted.IsAcquired);
            admitted.Complete(CredentialAttemptResult.Succeeded);
        }

        // The failure limit still holds: two running checks fail, and with the third failure the window is used up.
        running[1].Dispose();
        running[2].Dispose();
        Assert.True(await AttemptAsync(limiter, "198.51.100.10", CredentialAttemptResult.Failed));
        Assert.False(await AttemptAsync(limiter, "198.51.100.10", CredentialAttemptResult.Succeeded));
    }

    [Fact]
    public async Task WaitingAttempts_AreRefused_WhenTheRunningChecksFail_OrAfterTheWaitLimit()
    {
        var limiter = Create(permitLimit: 100, failureLimit: 2);
        var first = await AcquireAsync(limiter, "198.51.100.10");
        var second = await AcquireAsync(limiter, "198.51.100.10");
        var waiting = AcquireAsync(limiter, "198.51.100.10").AsTask();

        // Both running checks fail: the failures are used up, so the waiting attempt is refused until the window ends.
        first.Dispose();
        second.Dispose();
        using (var refused = await waiting.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))
        {
            Assert.False(refused.IsAcquired);
            Assert.Equal(TimeSpan.FromMinutes(5), refused.RetryAfter);
        }

        // A check that never ends holds its place: the attempt behind it gives up after the wait limit, not before.
        var slow = Create(permitLimit: 100, failureLimit: 1);
        using var hung = await AcquireAsync(slow, "198.51.100.10");
        var behind = AcquireAsync(slow, "198.51.100.10").AsTask();
        _clock.Advance(slow.WaitLimit - TimeSpan.FromTicks(1));
        Assert.False(behind.IsCompleted);
        _clock.Advance(TimeSpan.FromTicks(1));
        using var gaveUp = await behind.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(gaveUp.IsAcquired);
        Assert.Equal(CredentialAttemptLimiter.InFlightRetryAfter, gaveUp.RetryAfter);
    }

    [Fact]
    public async Task AWaitingAttemptWhoseRequestIsCancelled_LeavesTheQueue()
    {
        var limiter = Create(permitLimit: 100, failureLimit: 1);
        var running = await AcquireAsync(limiter, "198.51.100.10");
        using var cancel = new CancellationTokenSource();
        var waiting = limiter.AcquireAsync(Policy, Request("198.51.100.10"), cancel.Token).AsTask();
        var next = AcquireAsync(limiter, "198.51.100.10").AsTask();

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        running.Complete(CredentialAttemptResult.Succeeded);
        running.Dispose();
        using var admitted = await next.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(admitted.IsAcquired);
    }

    [Fact]
    public async Task NoMoreAttemptsWait_ThanTheWindowHasAttemptsLeft()
    {
        var limiter = Create(permitLimit: 3, failureLimit: 1);
        using var running = await AcquireAsync(limiter, "198.51.100.10");
        var waiting = new[] { AcquireAsync(limiter, "198.51.100.10").AsTask(), AcquireAsync(limiter, "198.51.100.10").AsTask() };

        using var refused = await AcquireAsync(limiter, "198.51.100.10");
        Assert.False(refused.IsAcquired);
        Assert.Equal(CredentialAttemptLimiter.InFlightRetryAfter, refused.RetryAfter);
        Assert.All(waiting, request => Assert.False(request.IsCompleted));

        running.Complete(CredentialAttemptResult.Succeeded);
        running.Dispose();
        var first = await waiting[0].WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(first.IsAcquired);
        first.Complete(CredentialAttemptResult.Succeeded);
        first.Dispose();
        var second = await waiting[1].WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(second.IsAcquired);
        second.Dispose();
    }

    [Fact]
    public async Task ConcurrentFailingAttempts_NeverGetMoreThanTheFailureLimit()
    {
        var limiter = Create(permitLimit: 1_000, failureLimit: 7);
        var checks = 0;

        var results = await Task.WhenAll(Enumerable.Range(0, 300).Select(_ => Task.Run(async () =>
        {
            using var lease = await AcquireAsync(limiter, "198.51.100.10");
            if (!lease.IsAcquired)
                return false;
            Interlocked.Increment(ref checks);
            await Task.Delay(5);
            return true;
        })));

        Assert.Equal(7, results.Count(admitted => admitted));
        Assert.Equal(7, checks);
    }

    [Fact]
    public async Task ConcurrentSuccessfulAttempts_AllGoThrough_NeverMoreAtOnceThanTheFailureLimit()
    {
        var limiter = Create(permitLimit: 1_000, failureLimit: 7);
        var running = 0;
        var mostAtOnce = 0;
        // The checks stay open until seven of them run at the same time, so they really overlap.
        var overlapping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var results = await Task.WhenAll(Enumerable.Range(0, 60).Select(_ => Task.Run(async () =>
        {
            var context = Request("198.51.100.10");
            using var lease = await limiter.AcquireAsync(Policy, context, TestContext.Current.CancellationToken);
            if (!lease.IsAcquired)
                return false;
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref mostAtOnce, now);
            if (now == 7)
                overlapping.TrySetResult();
            await overlapping.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await Task.Delay(5);
            Interlocked.Decrement(ref running);
            CredentialAttempts.Complete(context, CredentialAttemptResult.Succeeded);
            return true;
        })));

        Assert.All(results, Assert.True);
        Assert.Equal(7, mostAtOnce);
    }

    [Fact]
    public async Task ANewWindow_StartsFromZero_AndAttemptsOfTheEndedWindowDoNotCountInIt()
    {
        var limiter = Create(permitLimit: 100, failureLimit: 2, waitLimit: TimeSpan.FromMilliseconds(100));
        var late = await AcquireAsync(limiter, "198.51.100.10");
        Assert.True(await AttemptAsync(limiter, "198.51.100.10", CredentialAttemptResult.Failed));
        var behind = AcquireAsync(limiter, "198.51.100.10").AsTask();
        _clock.Advance(limiter.WaitLimit);
        using (var full = await behind.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))
            Assert.False(full.IsAcquired);

        _clock.Advance(TimeSpan.FromMinutes(5));
        late.Dispose();

        Assert.True(await AttemptAsync(limiter, "198.51.100.10", CredentialAttemptResult.Failed));
        Assert.True(await AttemptAsync(limiter, "198.51.100.10", CredentialAttemptResult.Failed));
        Assert.False(await AttemptAsync(limiter, "198.51.100.10", CredentialAttemptResult.Failed));
    }

    [Fact]
    public async Task EachClientNetwork_HasItsOwnAllowance_AndEndedPartitionsAreDropped()
    {
        var limiter = Create(permitLimit: 100, failureLimit: 1);
        Assert.True(await AttemptAsync(limiter, "198.51.100.10", CredentialAttemptResult.Failed));
        Assert.False(await AttemptAsync(limiter, "198.51.100.10", CredentialAttemptResult.Failed));
        Assert.True(await AttemptAsync(limiter, "198.51.100.11", CredentialAttemptResult.Failed));
        // One IPv6 /64 is one client.
        Assert.True(await AttemptAsync(limiter, "2001:db8:1:2::1", CredentialAttemptResult.Failed));
        Assert.False(await AttemptAsync(limiter, "2001:db8:1:2::ffff", CredentialAttemptResult.Failed));
        Assert.Equal(3, limiter.PartitionCount);

        _clock.Advance(TimeSpan.FromMinutes(6));
        Assert.True(await AttemptAsync(limiter, "203.0.113.1", CredentialAttemptResult.Succeeded));

        Assert.Equal(1, limiter.PartitionCount);
    }

    private CredentialAttemptLimiter Create(int permitLimit, int failureLimit, TimeSpan? waitLimit = null)
    {
        var options = new AuthenticationRateLimitOptions
        {
            CentralAdminLogin = new CredentialAttemptRule { PermitLimit = permitLimit, FailureLimit = failureLimit, Window = TimeSpan.FromMinutes(5) }
        };
        Assert.True(new AuthenticationRateLimitOptionsValidator().Validate(null, options).Succeeded);
        return new CredentialAttemptLimiter(Options.Create(options), _clock) { WaitLimit = waitLimit ?? CredentialAttemptLimiter.InFlightWait };
    }

    private static ValueTask<CredentialAttemptLease> AcquireAsync(CredentialAttemptLimiter limiter, string address) =>
        limiter.AcquireAsync(Policy, Request(address), TestContext.Current.CancellationToken);

    /// <summary>One attempt that ends with <paramref name="result"/> (or reports nothing). False when it was refused.</summary>
    private static async Task<bool> AttemptAsync(CredentialAttemptLimiter limiter, string address, CredentialAttemptResult? result)
    {
        var context = Request(address);
        using var lease = await limiter.AcquireAsync(Policy, context, TestContext.Current.CancellationToken);
        if (!lease.IsAcquired)
            return false;

        Assert.Same(lease, context.Features.Get<ICredentialAttemptFeature>());
        if (result is not null)
            CredentialAttempts.Complete(context, result.Value);
        return true;
    }

    private static void InterlockedMax(ref int target, int value)
    {
        var current = Volatile.Read(ref target);
        while (value > current)
        {
            var seen = Interlocked.CompareExchange(ref target, value, current);
            if (seen == current)
                return;
            current = seen;
        }
    }

    private static DefaultHttpContext Request(string address)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(address);
        return context;
    }
}
