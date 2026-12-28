using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Auth;
using Wasla.Domain.Entities.Central;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Security.RateLimiting;

namespace Wasla.UnitTests.Auth;

/// <summary>
/// The account backoff of WAS-99 (<see cref="CentralDbAccountAuthenticationBackoff"/>, the cooldown arithmetic, the
/// options and the cleanup) on a SQLite CentralDb with a manual clock, one call at a time. Concurrency, several
/// processes and restarts on SQL Server are in <see cref="AccountAuthenticationBackoffSqlServerTests"/>; the login
/// endpoints over HTTP in <see cref="AccountLoginBackoffTests"/>. Emails are fake; networks are documentation ranges.
/// </summary>
public sealed class AccountAuthenticationBackoffTests : IDisposable
{
    private const string Restaurant = "198.51.100.10";
    private const string Elsewhere = "203.0.113.20";
    private static readonly Guid Alpha = Guid.Parse("a1a1a1a1-0000-0000-0000-000000000001");
    private static readonly Guid Beta = Guid.Parse("b2b2b2b2-0000-0000-0000-000000000002");

    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 12, 8, 0, 0, TimeSpan.Zero));
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"wasla-backoff-{Guid.NewGuid():N}.db");
    private readonly DbContextOptions<CentralDbContext> _central;

    public AccountAuthenticationBackoffTests()
    {
        _central = new DbContextOptionsBuilder<CentralDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = _databasePath, Pooling = false }.ConnectionString)
            .Options;
        using var db = new CentralDbContext(_central);
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        try { File.Delete(_databasePath); } catch (IOException) { }
    }

    // --- Cooldown arithmetic ------------------------------------------------------------------------

    [Fact]
    public void Cooldown_IsFreeAtFirst_ThenDoubles_AndStopsAtTheMaximum()
    {
        var options = new AccountAuthenticationBackoffOptions();

        var cooldowns = Enumerable.Range(1, 12).Select(failures => AccountAuthenticationBackoffPolicy.Cooldown(failures, options)).ToList();

        Assert.Equal(
            new[] { 0, 0, 0, 0, 30, 60, 120, 240, 480, 900, 900, 900 }.Select(seconds => TimeSpan.FromSeconds(seconds)),
            cooldowns);
        Assert.Equal(options.MaxCooldown, AccountAuthenticationBackoffPolicy.Cooldown(int.MaxValue, options));
    }

    [Fact]
    public void Cooldown_NeverExceedsTheLargestAllowedMaximum_WithTheShortestFirstCooldown()
    {
        var options = new AccountAuthenticationBackoffOptions
        {
            FreeFailures = 1,
            FirstCooldown = AccountAuthenticationBackoffOptionsValidator.MinCooldown,
            MaxCooldown = AccountAuthenticationBackoffOptionsValidator.MaxCooldownLimit
        };

        for (var failures = 1; failures < 80; failures++)
            Assert.InRange(AccountAuthenticationBackoffPolicy.Cooldown(failures, options), TimeSpan.FromSeconds(1), options.MaxCooldown);
    }

    // --- Counting -----------------------------------------------------------------------------------

    [Fact]
    public async Task FailuresBeyondTheFreeOnes_StartACooldown_ThatGrowsAndIsBounded()
    {
        await using var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");

        for (var i = 0; i < 5; i++)
            Assert.True((await backoff.FailAsync(account, Restaurant, Ct)).Allowed);

        var observed = new List<TimeSpan>();
        for (var i = 0; i < 8; i++)
        {
            var refused = await backoff.FailAsync(account, Restaurant, Ct);
            Assert.Equal(AccountBackoffOutcome.CoolingDown, refused.Outcome);
            observed.Add(refused.RetryAfter);

            // Refused attempts do not count: the same answer until the cooldown has passed.
            _clock.Advance(refused.RetryAfter - TimeSpan.FromSeconds(1));
            Assert.False((await backoff.FailAsync(account, Restaurant, Ct)).Allowed);
            _clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True((await backoff.FailAsync(account, Restaurant, Ct)).Allowed);
        }

        Assert.Equal(new[] { 30, 60, 120, 240, 480, 900, 900, 900 }.Select(seconds => TimeSpan.FromSeconds(seconds)), observed);
    }

    [Fact]
    public async Task Failures_AreForgotten_AfterTheFailureMemoryWithoutAFailure()
    {
        await using var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        for (var i = 0; i < 5; i++)
            await backoff.FailAsync(account, Restaurant, Ct);
        Assert.False((await backoff.FailAsync(account, Restaurant, Ct)).Allowed);

        _clock.Advance(TimeSpan.FromHours(1));

        // Five free failures again.
        for (var i = 0; i < 5; i++)
            Assert.True((await backoff.FailAsync(account, Restaurant, Ct)).Allowed);
        Assert.False((await backoff.FailAsync(account, Restaurant, Ct)).Allowed);
    }

    [Fact]
    public async Task ASuccess_UsesNoFailure()
    {
        await using var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");

        for (var i = 0; i < 20; i++)
        {
            Assert.True((await backoff.SucceedAsync(account, Restaurant, Ct)).Allowed);
        }

        for (var i = 0; i < 5; i++)
            Assert.True((await backoff.FailAsync(account, Elsewhere, Ct)).Allowed);
        Assert.False((await backoff.FailAsync(account, Elsewhere, Ct)).Allowed);
    }

    [Fact]
    public async Task TheCountsAreInCentralDb_SoAnotherProcessOrARestartSeesThem()
    {
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        await using (var first = Create())
        {
            for (var i = 0; i < 5; i++)
                await first.FailAsync(account, Restaurant, Ct);
        }

        await using var second = Create();
        var refused = await second.FailAsync(account, Elsewhere, Ct);

        Assert.Equal(AccountBackoffOutcome.CoolingDown, refused.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(30), refused.RetryAfter);
    }

    [Fact]
    public async Task EmailCaseAndSurroundingSpaces_AreTheSameAccount()
    {
        await using var backoff = Create();
        var spellings = new[] { "owner@alpha.test", "OWNER@ALPHA.TEST", "  Owner@Alpha.Test ", "owner@alpha.test\t", "oWnEr@alpha.TEST" };

        foreach (var email in spellings)
            Assert.True((await backoff.FailAsync(AuthenticationAccount.Tenant(Alpha, email), Restaurant, Ct)).Allowed);

        Assert.False((await backoff.FailAsync(AuthenticationAccount.Tenant(Alpha, "Owner@alpha.test"), Restaurant, Ct)).Allowed);
    }

    [Fact]
    public async Task EachTenant_AndCentralAdmin_CountTheirOwnAccounts()
    {
        await using var backoff = Create();
        const string email = "owner@shared.test";
        for (var i = 0; i < 5; i++)
            await backoff.FailAsync(AuthenticationAccount.Tenant(Alpha, email), Restaurant, Ct);
        Assert.False((await backoff.FailAsync(AuthenticationAccount.Tenant(Alpha, email), Restaurant, Ct)).Allowed);

        Assert.True((await backoff.FailAsync(AuthenticationAccount.Tenant(Beta, email), Restaurant, Ct)).Allowed);
        Assert.True((await backoff.FailAsync(AuthenticationAccount.CentralAdmin(email), Restaurant, Ct)).Allowed);
        Assert.Throws<ArgumentException>(() => AuthenticationAccount.Tenant(Guid.Empty, email));
    }

    // --- Distributed attacks and denial of service --------------------------------------------------

    [Fact]
    public async Task FailuresSpreadOverManyNetworks_CoolTheAccountDownOnEveryNewNetwork()
    {
        await using var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");

        for (var i = 0; i < 5; i++)
            Assert.True((await backoff.FailAsync(account, $"198.51.100.{100 + i}", Ct)).Allowed);

        var refused = await backoff.FailAsync(account, "198.51.100.200", Ct);
        Assert.False(refused.Allowed);
        Assert.Equal(TimeSpan.FromSeconds(30), refused.RetryAfter);
    }

    [Fact]
    public async Task ANetworkKnownForTheAccount_IsNotKeptOut_ByFailuresFromOtherNetworks()
    {
        await using var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        Assert.True((await backoff.SucceedAsync(account, Restaurant, Ct)).Allowed);

        // An attacker who knows the email keeps the account at its longest cooldown from many networks for six hours.
        for (var round = 0; round < 24; round++)
        {
            for (var i = 0; i < 6; i++)
            {
                var attempt = await backoff.FailAsync(account, $"203.0.113.{i}", Ct);
                if (!attempt.Allowed)
                    Assert.InRange(attempt.RetryAfter, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(15));
            }

            Assert.True((await backoff.SucceedAsync(account, Restaurant, Ct)).Allowed);
            _clock.Advance(TimeSpan.FromMinutes(15));
        }
    }

    [Fact]
    public async Task OnAKnownNetwork_TheAccountStillCoolsDown_AfterItsOwnFailuresThere()
    {
        await using var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        await backoff.SucceedAsync(account, Restaurant, Ct);

        for (var i = 0; i < 5; i++)
            Assert.True((await backoff.FailAsync(account, Restaurant, Ct)).Allowed);

        var refused = await backoff.FailAsync(account, Restaurant, Ct);
        Assert.False(refused.Allowed);
        Assert.Equal(TimeSpan.FromSeconds(30), refused.RetryAfter);
    }

    [Fact]
    public async Task AKnownNetwork_IsForgotten_AfterItsLifetime()
    {
        await using var backoff = Create(options => options.KnownNetworkLifetime = TimeSpan.FromDays(2));
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        await backoff.SucceedAsync(account, Restaurant, Ct);
        _clock.Advance(TimeSpan.FromDays(2));

        for (var i = 0; i < 5; i++)
            await backoff.FailAsync(account, $"203.0.113.{i}", Ct);

        Assert.False((await backoff.FailAsync(account, Restaurant, Ct)).Allowed);
    }

    [Fact]
    public async Task OnANewNetwork_TheUserWaitsAtMostTheLongestCooldown_AfterTheLastFailure()
    {
        await using var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        // The attacker tries again from a new network the moment each cooldown ends, until twelve failures are counted.
        var failures = 0;
        while (failures < 12)
        {
            var attempt = await backoff.FailAsync(account, $"203.0.113.{failures}", Ct);
            if (attempt.Allowed)
                failures++;
            else
                _clock.Advance(attempt.RetryAfter);
        }

        var refused = await backoff.FailAsync(account, Restaurant, Ct);
        Assert.False(refused.Allowed);
        Assert.Equal(TimeSpan.FromMinutes(15), refused.RetryAfter);

        _clock.Advance(refused.RetryAfter);
        Assert.True((await backoff.FailAsync(account, Restaurant, Ct)).Allowed);
    }

    // --- Bounds, keys and stored data ---------------------------------------------------------------

    [Fact]
    public async Task AFloodOfRandomEmails_StaysWithinTheRecordLimit_AndExpiredRowsMakeRoomAgain()
    {
        await using var backoff = Create(options => options.MaxFailureRecords = 100);

        for (var i = 0; i < 300; i++)
            Assert.True((await backoff.FailAsync(AuthenticationAccount.Tenant(Alpha, $"{Guid.NewGuid():N}@random.test"), $"203.0.113.{i % 200}", Ct)).Allowed);
        Assert.Equal(100, await CountAsync<AuthenticationFailureCounter>());
        Assert.Equal(0, await CountAsync<AuthenticationKnownNetwork>());

        // An hour later every row has expired: the next new record deletes up to 100 expired rows to make room.
        _clock.Advance(TimeSpan.FromHours(1));
        var latest = AuthenticationAccount.Tenant(Alpha, "latest@random.test");
        Assert.True((await backoff.FailAsync(latest, Restaurant, Ct)).Allowed);
        Assert.Equal(2, await CountAsync<AuthenticationFailureCounter>());
        await using var db = new CentralDbContext(_central);
        Assert.Equal(2, await db.AuthenticationFailureCounters.CountAsync(c => c.LastFailureUtc == _clock.GetUtcNow().UtcDateTime, Ct));
    }

    [Fact]
    public async Task KnownNetworks_StayWithinTheirOwnLimit_AndOnlySuccessesAddThem()
    {
        await using var backoff = Create(options => options.MaxKnownNetworkRecords = 100);

        for (var i = 0; i < 150; i++)
        {
            var account = AuthenticationAccount.Tenant(Alpha, $"user{i}@alpha.test");
            await backoff.SucceedAsync(account, Restaurant, Ct);
        }

        Assert.Equal(100, await CountAsync<AuthenticationKnownNetwork>());
    }

    [Fact]
    public async Task StoredRows_HoldOnlyAKeyHashCountsAndTimes()
    {
        await using var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        await backoff.SucceedAsync(account, Restaurant, Ct);
        await backoff.FailAsync(account, Restaurant, Ct);
        var failedAt = _clock.GetUtcNow().UtcDateTime;

        await using var db = new CentralDbContext(_central);
        var counters = await db.AuthenticationFailureCounters.AsNoTracking().ToListAsync(Ct);
        var known = Assert.Single(await db.AuthenticationKnownNetworks.AsNoTracking().ToListAsync(Ct));
        Assert.Equal(2, counters.Count);
        Assert.All(counters, counter =>
        {
            Assert.Equal(32, counter.KeyHash.Length);
            Assert.Equal(1, counter.Failures);
            Assert.Equal(failedAt, counter.LastFailureUtc);
            Assert.Equal(failedAt + TimeSpan.FromHours(1), counter.ExpiresAtUtc);
            Assert.Equal(0, counter.Pending);
            Assert.Null(counter.PendingExpiresAtUtc);
            Assert.Null(counter.RunningChecks);
        });
        Assert.Equal(32, known.KeyHash.Length);
        Assert.Equal(known.LastSignInUtc + TimeSpan.FromDays(30), known.ExpiresAtUtc);
        Assert.Equal(new[] { "ExpiresAtUtc", "Failures", "KeyHash", "LastFailureUtc", "Pending", "PendingExpiresAtUtc", "RunningChecks" }, Columns<AuthenticationFailureCounter>(db));
        Assert.Equal(new[] { "ExpiresAtUtc", "KeyHash", "LastSignInUtc" }, Columns<AuthenticationKnownNetwork>(db));
    }

    [Fact]
    public void Keys_AndTags_ContainNeitherTheEmailNorTheNetwork_AndDifferPerKey()
    {
        var keys = new AccountAuthenticationBackoffKeys(new byte[32]);
        var otherKeys = new AccountAuthenticationBackoffKeys(Enumerable.Repeat((byte)7, 32).ToArray());
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");

        var accountKey = keys.Account(account);
        var networkKey = keys.AccountOnNetwork(accountKey, Restaurant);
        var tag = keys.Tag(accountKey);

        Assert.Equal(32, accountKey.Length);
        Assert.Equal(32, networkKey.Length);
        Assert.Matches("^[0-9a-f]{12}$", tag);
        Assert.False(Convert.ToHexString(accountKey).StartsWith(tag, StringComparison.OrdinalIgnoreCase));
        foreach (var value in new[] { System.Text.Encoding.UTF8.GetString(accountKey), System.Text.Encoding.UTF8.GetString(networkKey), tag })
        {
            Assert.DoesNotContain("owner", value, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("198.51", value, StringComparison.Ordinal);
        }

        Assert.NotEqual(accountKey, otherKeys.Account(account));
        Assert.NotEqual(accountKey, keys.Account(AuthenticationAccount.Tenant(Beta, "owner@alpha.test")));
        Assert.NotEqual(accountKey, keys.Account(AuthenticationAccount.CentralAdmin("owner@alpha.test")));
        Assert.Equal("Tenant", account.ToString());
        Assert.Throws<ArgumentException>(() => new AccountAuthenticationBackoffKey(new byte[16]));
    }

    // --- Verified failures and running checks (review of PR #204) -------------------------------------

    [Fact]
    public async Task ASuccess_DoesNotMoveWhenEarlierFailuresAreForgotten()
    {
        await using var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        for (var i = 0; i < 3; i++)
            Assert.True((await backoff.FailAsync(account, Restaurant, Ct)).Allowed);
        var failedAt = _clock.GetUtcNow().UtcDateTime;
        var before = await CountersAsync();

        _clock.Advance(TimeSpan.FromMinutes(50));
        Assert.True((await backoff.SucceedAsync(account, Restaurant, Ct)).Allowed);

        // The records still say three failures, last at failedAt, forgotten an hour after it.
        var after = await CountersAsync();
        Assert.Equal(2, after.Count);
        Assert.All(after, counter =>
        {
            Assert.Equal(3, counter.Failures);
            Assert.Equal(failedAt, counter.LastFailureUtc);
            Assert.Equal(failedAt + TimeSpan.FromHours(1), counter.ExpiresAtUtc);
            Assert.Equal(0, counter.Pending);
        });
        Assert.Equal(
            before.Select(c => (Convert.ToHexString(c.KeyHash), c.ExpiresAtUtc)).Order(),
            after.Select(c => (Convert.ToHexString(c.KeyHash), c.ExpiresAtUtc)).Order());

        // One hour after the last failure they are forgotten: the account has its five free failures again.
        _clock.Advance(TimeSpan.FromMinutes(10));
        for (var i = 0; i < 5; i++)
            Assert.True((await backoff.FailAsync(account, Elsewhere, Ct)).Allowed);
        Assert.False((await backoff.FailAsync(account, Elsewhere, Ct)).Allowed);
    }

    [Fact]
    public async Task ASuccessAfterACooldown_DoesNotStartAnotherOne()
    {
        await using var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        for (var i = 0; i < 5; i++)
            Assert.True((await backoff.FailAsync(account, Restaurant, Ct)).Allowed);
        Assert.False((await backoff.FailAsync(account, Restaurant, Ct)).Allowed);

        _clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True((await backoff.SucceedAsync(account, Restaurant, Ct)).Allowed);

        // The next sign-in right after it is not held back by a cooldown counted from the success.
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True((await backoff.SucceedAsync(account, Restaurant, Ct)).Allowed);
    }

    [Fact]
    public async Task AFailure_IsCountedWhenItIsVerified_FromThatMoment()
    {
        await using var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        var startedAt = _clock.GetUtcNow().UtcDateTime;

        await using (var check = await backoff.BeginAsync(account, Restaurant, Ct))
        {
            var running = await CountersAsync();
            Assert.Equal(2, running.Count);
            Assert.All(running, counter =>
            {
                Assert.Equal(0, counter.Failures);
                Assert.Null(counter.LastFailureUtc);
                Assert.Equal(1, counter.Pending);
                Assert.Equal(startedAt + CentralDbAccountAuthenticationBackoff.PendingLifetime, counter.PendingExpiresAtUtc);
            });

            _clock.Advance(TimeSpan.FromSeconds(3));
            await check.RecordFailureAsync();
        }

        var verifiedAt = startedAt + TimeSpan.FromSeconds(3);
        Assert.All(await CountersAsync(), counter =>
        {
            Assert.Equal(1, counter.Failures);
            Assert.Equal(verifiedAt, counter.LastFailureUtc);
            Assert.Equal(verifiedAt + TimeSpan.FromHours(1), counter.ExpiresAtUtc);
            Assert.Equal(0, counter.Pending);
        });
    }

    [Fact]
    public async Task ChecksEndedWithoutAVerdict_CountNoFailure_AndStopRunning()
    {
        await using var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");

        for (var i = 0; i < 20; i++)
            Assert.True((await backoff.AbandonAsync(account, Restaurant, Ct)).Allowed);

        Assert.All(await CountersAsync(), counter =>
        {
            Assert.Equal(0, counter.Failures);
            Assert.Null(counter.LastFailureUtc);
            Assert.Equal(0, counter.Pending);
        });
        for (var i = 0; i < 5; i++)
            Assert.True((await backoff.FailAsync(account, Restaurant, Ct)).Allowed);
        Assert.False((await backoff.FailAsync(account, Restaurant, Ct)).Allowed);
    }

    [Fact]
    public async Task RunningChecks_CountAsPossibleFailures_SoTheyCannotPassMoreThanTheFreeFailures()
    {
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        var running = new List<(CentralDbAccountAuthenticationBackoff Store, IAccountAuthenticationCheck Check)>();
        try
        {
            for (var i = 0; i < 5; i++)
            {
                var store = Create();
                running.Add((store, await store.BeginAsync(account, Restaurant, Ct)));
            }

            Assert.All(running, entry => Assert.True(entry.Check.Decision.Allowed));
            await using (var sixth = Create())
            {
                var refused = await sixth.FailAsync(account, Restaurant, Ct);
                Assert.Equal(AccountBackoffOutcome.CoolingDown, refused.Outcome);
                Assert.Equal(CentralDbAccountAuthenticationBackoff.PendingRetryAfter, refused.RetryAfter);
            }

            // They all succeed: no failure was counted, and the account may be checked again.
            foreach (var (store, check) in running)
            {
                await check.RecordSuccessAsync();
                await check.DisposeAsync();
            }

            await using var next = Create();
            Assert.True((await next.SucceedAsync(account, Restaurant, Ct)).Allowed);
            Assert.All(await CountersAsync(), counter => Assert.Equal(0, counter.Failures));
        }
        finally
        {
            foreach (var (store, check) in running)
            {
                await check.DisposeAsync();
                await store.DisposeAsync();
            }
        }
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("success")]
    [InlineData("undecided")]
    public async Task OverlappingChecks_WhenTheFirstExpires_OnlyTheSecondCounts_AndItsEndLeavesNoneRunning(string lateVerdict)
    {
        // Three verified failures: two running checks then fill the five free ones, so a third check shows whether
        // one or two checks are counted as running.
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        await using (var setup = Create())
        {
            for (var i = 0; i < 3; i++)
                Assert.True((await setup.FailAsync(account, Restaurant, Ct)).Allowed);
        }

        // A starts; B starts one minute later, before A's running count expires. Both run on the same two records (the
        // account, and the account on the restaurant's network).
        await using var storeA = Create();
        var a = await storeA.BeginAsync(account, Restaurant, Ct);
        Assert.True(a.Decision.Allowed);
        _clock.Advance(TimeSpan.FromMinutes(1));
        var bEndsAtUtc = _clock.GetUtcNow().UtcDateTime + CentralDbAccountAuthenticationBackoff.PendingLifetime;
        await using var storeB = Create();
        var b = await storeB.BeginAsync(account, Restaurant, Ct);
        Assert.True(b.Decision.Allowed);
        var counters = await CountersAsync();
        Assert.Equal(2, counters.Count);
        Assert.All(counters, counter => Assert.Equal(2, counter.Pending));
        await using (var probe = Create())
            Assert.Equal(AccountBackoffOutcome.CoolingDown, (await probe.AbandonAsync(account, Restaurant, Ct)).Outcome);

        // A's running count expires; B's has a minute left. Only B counts, before anything is written...
        _clock.Advance(CentralDbAccountAuthenticationBackoff.PendingLifetime - TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.All(await CountersAsync(), counter =>
            Assert.Equal(bEndsAtUtc, Assert.Single(RunningCheckList.Live(counter.RunningChecks, _clock.GetUtcNow().UtcDateTime)).EndsAtUtc));

        // ...so a third check may run again, and once it has ended the records hold B alone.
        await using (var probe = Create())
            Assert.True((await probe.AbandonAsync(account, Restaurant, Ct)).Allowed);
        Assert.All(await CountersAsync(), counter =>
        {
            Assert.Equal(1, counter.Pending);
            Assert.Equal(bEndsAtUtc, Assert.Single(RunningCheckList.Read(counter.RunningChecks)).EndsAtUtc);
        });

        // A's verdict arrives late: B still counts, and a late failure is still a failure.
        switch (lateVerdict)
        {
            case "failure":
                await a.RecordFailureAsync();
                break;
            case "success":
                await a.RecordSuccessAsync();
                break;
        }

        await a.DisposeAsync();
        Assert.All(await CountersAsync(), counter =>
        {
            Assert.Equal(1, counter.Pending);
            Assert.Equal(bEndsAtUtc, Assert.Single(RunningCheckList.Read(counter.RunningChecks)).EndsAtUtc);
            Assert.Equal(lateVerdict == "failure" ? 4 : 3, counter.Failures);
        });

        // B ends within its own time: no check runs any more.
        await b.RecordSuccessAsync();
        await b.DisposeAsync();
        Assert.All(await CountersAsync(), counter =>
        {
            Assert.Equal(0, counter.Pending);
            Assert.Null(counter.RunningChecks);
            Assert.Null(counter.PendingExpiresAtUtc);
        });
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("success")]
    [InlineData("undecided")]
    public async Task ALateVerdict_OfACheckThatStoppedCounting_LeavesTheNewerCheckRunning(string verdict)
    {
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        await using (var setup = Create())
        {
            for (var i = 0; i < 4; i++)
                Assert.True((await setup.FailAsync(account, Restaurant, Ct)).Allowed);
        }

        // Check A starts, and its verdict is late: after its running count has expired, check B starts and counts alone.
        await using var first = Create();
        var a = await first.BeginAsync(account, Restaurant, Ct);
        Assert.True(a.Decision.Allowed);
        _clock.Advance(CentralDbAccountAuthenticationBackoff.PendingLifetime + TimeSpan.FromSeconds(1));
        await using var second = Create();
        await using var b = await second.BeginAsync(account, Restaurant, Ct);
        Assert.True(b.Decision.Allowed);
        Assert.All(await CountersAsync(), counter => Assert.Equal(1, counter.Pending));

        _clock.Advance(TimeSpan.FromSeconds(5));
        var lateAt = _clock.GetUtcNow().UtcDateTime;
        switch (verdict)
        {
            case "failure":
                await a.RecordFailureAsync();
                break;
            case "success":
                await a.RecordSuccessAsync();
                break;
        }

        await a.DisposeAsync();

        // B still counts as running on both records; a late failure is still a failure, from when it was verified.
        Assert.All(await CountersAsync(), counter =>
        {
            Assert.Equal(1, counter.Pending);
            Assert.Equal(verdict == "failure" ? 5 : 4, counter.Failures);
            if (verdict == "failure")
                Assert.Equal(lateAt, counter.LastFailureUtc);
        });

        // With four failures and B still running, one more check could start a cooldown, so it is refused.
        if (verdict != "failure")
        {
            await using var third = Create();
            var refused = await third.FailAsync(account, Elsewhere, Ct);
            Assert.Equal(AccountBackoffOutcome.CoolingDown, refused.Outcome);
            Assert.Equal(CentralDbAccountAuthenticationBackoff.PendingRetryAfter, refused.RetryAfter);
        }
    }

    [Fact]
    public async Task ARunningCheckWhoseProcessStopped_StopsCounting_AfterItsLifetime()
    {
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        // Five checks begin and their process stops: they never end.
        for (var i = 0; i < 5; i++)
        {
            var store = Create();
            Assert.True((await store.BeginAsync(account, Restaurant, Ct)).Decision.Allowed);
        }

        await using var backoff = Create();
        Assert.False((await backoff.FailAsync(account, Restaurant, Ct)).Allowed);

        _clock.Advance(CentralDbAccountAuthenticationBackoff.PendingLifetime);
        for (var i = 0; i < 5; i++)
            Assert.True((await backoff.FailAsync(account, Restaurant, Ct)).Allowed);
        Assert.False((await backoff.FailAsync(account, Restaurant, Ct)).Allowed);
    }

    // --- Store unavailable --------------------------------------------------------------------------

    [Fact]
    public async Task WhenCentralDbCannotBeUsed_TheCheckIsUnavailable_AndItsVerdictIsNotThrown()
    {
        // A database without the backoff tables, as before migrate-central: every statement fails.
        var emptyPath = Path.Combine(Path.GetTempPath(), $"wasla-backoff-empty-{Guid.NewGuid():N}.db");
        try
        {
            var empty = new DbContextOptionsBuilder<CentralDbContext>()
                .UseSqlite(new SqliteConnectionStringBuilder { DataSource = emptyPath, Pooling = false }.ConnectionString)
                .Options;
            var logs = new ListLogger<CentralDbAccountAuthenticationBackoff>();
            await using var backoff = new CentralDbAccountAuthenticationBackoff(
                empty, BackoffTestKey.Key, Options.Create(new AccountAuthenticationBackoffOptions()), _clock, logs);
            var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");

            await using (var check = await backoff.BeginAsync(account, Restaurant, Ct))
            {
                Assert.Equal(AccountBackoffOutcome.Unavailable, check.Decision.Outcome);
                Assert.False(check.Decision.Allowed);
                await check.RecordFailureAsync();
                await check.RecordSuccessAsync();
            }

            Assert.Contains(logs.Entries, entry => entry.StartsWith("Error Account authentication backoff is unavailable", StringComparison.Ordinal));
            Assert.All(logs.Entries, entry => Assert.DoesNotContain("owner@alpha.test", entry, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { File.Delete(emptyPath); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task AVerdictTheStoreCannotTake_IsLogged_NotThrown()
    {
        var logs = new ListLogger<CentralDbAccountAuthenticationBackoff>();
        await using var backoff = new CentralDbAccountAuthenticationBackoff(
            _central, BackoffTestKey.Key, Options.Create(new AccountAuthenticationBackoffOptions()), _clock, logs);
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");

        await using var check = await backoff.BeginAsync(account, Restaurant, Ct);
        Assert.True(check.Decision.Allowed);
        await using (var db = new CentralDbContext(_central))
            await db.Database.ExecuteSqlRawAsync("DROP TABLE AuthenticationFailureCounters", Ct);

        await check.RecordFailureAsync();

        Assert.Contains(logs.Entries, entry =>
            entry.StartsWith("Warning Account authentication backoff could not record a check's verdict", StringComparison.Ordinal)
            && entry.Contains("Verdict=Failure", StringComparison.Ordinal));
        Assert.All(logs.Entries, entry => Assert.DoesNotContain("owner@alpha.test", entry, StringComparison.OrdinalIgnoreCase));
    }

    // --- Cleanup ------------------------------------------------------------------------------------

    [Fact]
    public async Task Cleanup_DeletesOnlyRowsPastTheirExpiryAndTheGrace_InBatches()
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        await using (var seed = new CentralDbContext(_central))
        {
            for (var i = 0; i < 1_200; i++)
                seed.AuthenticationFailureCounters.Add(Counter(now - TimeSpan.FromMinutes(6)));
            seed.AuthenticationFailureCounters.Add(Counter(now - TimeSpan.FromMinutes(4)));
            seed.AuthenticationFailureCounters.Add(Counter(now + TimeSpan.FromMinutes(30)));
            seed.AuthenticationKnownNetworks.Add(new AuthenticationKnownNetwork { KeyHash = RandomKey(), LastSignInUtc = now, ExpiresAtUtc = now - TimeSpan.FromHours(1) });
            seed.AuthenticationKnownNetworks.Add(new AuthenticationKnownNetwork { KeyHash = RandomKey(), LastSignInUtc = now, ExpiresAtUtc = now + TimeSpan.FromDays(1) });
            await seed.SaveChangesAsync(Ct);
        }

        await using var db = new CentralDbContext(_central);
        var result = await new AuthenticationBackoffCleanup(db, _clock, NullLogger<AuthenticationBackoffCleanup>.Instance).RunOnceAsync(Ct);

        Assert.Equal(new AuthenticationBackoffCleanup.Result(1_200, 1), result);
        Assert.Equal(2, await CountAsync<AuthenticationFailureCounter>());
        Assert.Equal(1, await CountAsync<AuthenticationKnownNetwork>());
        Assert.Equal(new AuthenticationBackoffCleanup.Result(0, 0),
            await new AuthenticationBackoffCleanup(db, _clock, NullLogger<AuthenticationBackoffCleanup>.Instance).RunOnceAsync(Ct));
    }

    // --- Options ------------------------------------------------------------------------------------

    [Fact]
    public void Defaults_AreValid()
    {
        var options = Bind(new Dictionary<string, string?>());

        Assert.Equal(5, options.FreeFailures);
        Assert.Equal(TimeSpan.FromSeconds(30), options.FirstCooldown);
        Assert.Equal(TimeSpan.FromMinutes(15), options.MaxCooldown);
        Assert.Equal(TimeSpan.FromHours(1), options.FailureMemory);
        Assert.Equal(TimeSpan.FromDays(30), options.KnownNetworkLifetime);
        Assert.Equal(50_000, options.MaxFailureRecords);
        Assert.Equal(50_000, options.MaxKnownNetworkRecords);
        Assert.Equal(TimeSpan.FromMinutes(15), options.CleanupInterval);
    }

    [Theory]
    [InlineData("FreeFailures", "0")]
    [InlineData("FreeFailures", "1001")]
    [InlineData("FirstCooldown", "00:00:00.5")]
    [InlineData("FirstCooldown", "01:00:01")]
    [InlineData("MaxCooldown", "00:00:10")]
    [InlineData("MaxCooldown", "1.00:00:01")]
    [InlineData("FailureMemory", "00:15:00")]
    [InlineData("FailureMemory", "7.00:00:01")]
    [InlineData("KnownNetworkLifetime", "00:59:59")]
    [InlineData("KnownNetworkLifetime", "366.00:00:00")]
    [InlineData("MaxFailureRecords", "99")]
    [InlineData("MaxKnownNetworkRecords", "10000001")]
    [InlineData("CleanupInterval", "00:00:59")]
    [InlineData("CleanupInterval", "1.00:00:01")]
    public void InvalidOptions_FailValidation(string setting, string value)
    {
        var exception = Assert.Throws<OptionsValidationException>(() => Bind(new Dictionary<string, string?>
        {
            [$"AuthenticationBackoff:{setting}"] = value
        }));

        Assert.Contains($"AuthenticationBackoff:{setting}", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WebHost_DoesNotStart_WithAnInvalidBackoff()
    {
        await Assert.ThrowsAsync<OptionsValidationException>(() => TenantSessionWebHost.StartAsync(
            configuration: new Dictionary<string, string?> { ["AuthenticationBackoff:MaxCooldown"] = "2.00:00:00" }));
    }

    // --- Helpers ------------------------------------------------------------------------------------

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private CentralDbAccountAuthenticationBackoff Create(Action<AccountAuthenticationBackoffOptions>? configure = null)
    {
        var options = new AccountAuthenticationBackoffOptions();
        configure?.Invoke(options);
        Assert.True(new AccountAuthenticationBackoffOptionsValidator().Validate(null, options).Succeeded);
        return new CentralDbAccountAuthenticationBackoff(
            _central,
            BackoffTestKey.Key,
            Options.Create(options),
            _clock,
            NullLogger<CentralDbAccountAuthenticationBackoff>.Instance);
    }

    private async Task<List<AuthenticationFailureCounter>> CountersAsync()
    {
        await using var db = new CentralDbContext(_central);
        return await db.AuthenticationFailureCounters.AsNoTracking().ToListAsync(Ct);
    }

    private async Task<int> CountAsync<T>() where T : class
    {
        await using var db = new CentralDbContext(_central);
        return await db.Set<T>().CountAsync(Ct);
    }

    private static string[] Columns<T>(CentralDbContext db) =>
        db.Model.FindEntityType(typeof(T))!.GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();

    private static AuthenticationFailureCounter Counter(DateTime expiresAtUtc) => new()
    {
        KeyHash = RandomKey(),
        Failures = 3,
        LastFailureUtc = expiresAtUtc - TimeSpan.FromHours(1),
        ExpiresAtUtc = expiresAtUtc
    };

    private static byte[] RandomKey() => System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    private static AccountAuthenticationBackoffOptions Bind(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        using var provider = new ServiceCollection().AddLogging().AddWaslaCredentialAttemptProtection(configuration).BuildServiceProvider();
        return provider.GetRequiredService<IOptions<AccountAuthenticationBackoffOptions>>().Value;
    }
}

/// <summary>
/// A clock the test moves by hand. Thread-safe, so concurrent requests can read it. Its timers are due only when the test
/// moves it past them: a wait measured with this clock never ends because the computer is slow.
/// </summary>
internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<OneShotTimer> _timers = [];
    private DateTimeOffset _utcNow = start.ToUniversalTime();

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
            return _utcNow;
    }

    public void Advance(TimeSpan by)
    {
        List<OneShotTimer> due;
        lock (_gate)
        {
            _utcNow += by;
            due = _timers.Where(timer => timer.DueAt <= _utcNow).ToList();
            _timers.RemoveAll(due.Contains);
        }

        due.ForEach(timer => timer.Fire());
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new OneShotTimer(this, () => callback(state));
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class OneShotTimer(ManualClock clock, Action fire) : ITimer
    {
        public DateTimeOffset DueAt { get; private set; }

        public void Fire() => fire();

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan)
                throw new NotSupportedException("The manual clock has no repeating timers.");

            lock (clock._gate)
            {
                clock._timers.Remove(this);
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    DueAt = clock._utcNow + dueTime;
                    clock._timers.Add(this);
                }
            }

            return true;
        }

        public void Dispose()
        {
            lock (clock._gate)
                clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Keeps "Level Message" lines, for asserting what a service logs.</summary>
internal sealed class ListLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _entries = new();

    public IReadOnlyList<string> Entries => _entries.ToArray();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        _entries.Enqueue($"{logLevel} {formatter(state, exception)}");
}

/// <summary>The backoff record key every Web and Api process derives from the shared master key (WAS-99).</summary>
public sealed class AccountAuthenticationBackoffKeyDerivationTests
{
    [Fact]
    public void TheKey_IsTheSameForTheSameMasterKey_AndIsNeverTheMasterKeyItself()
    {
        var master = Enumerable.Range(0, 32).Select(i => (byte)(i * 7)).ToArray();
        var otherMaster = Enumerable.Range(0, 32).Select(i => (byte)(i * 7 + 1)).ToArray();

        var key = Wasla.Infrastructure.Security.AesSecretManager.DeriveKey(master, AccountAuthenticationBackoffKey.Purpose);

        Assert.Equal(32, key.Length);
        Assert.Equal(key, Wasla.Infrastructure.Security.AesSecretManager.DeriveKey((byte[])master.Clone(), AccountAuthenticationBackoffKey.Purpose));
        Assert.NotEqual(master, key);
        Assert.NotEqual(key, Wasla.Infrastructure.Security.AesSecretManager.DeriveKey(otherMaster, AccountAuthenticationBackoffKey.Purpose));
        Assert.NotEqual(key, Wasla.Infrastructure.Security.AesSecretManager.DeriveKey(master, "Wasla.SomethingElse.v1"));
    }
}
