using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Auth;
using Wasla.Infrastructure.Security.RateLimiting;

namespace Wasla.UnitTests.Auth;

/// <summary>
/// The account backoff of WAS-99 on its own (<see cref="ProcessLocalAccountAuthenticationBackoff"/>, the cooldown
/// arithmetic and the options), with a manual clock. The HTTP behaviour of the login endpoints is covered by
/// <see cref="AccountLoginBackoffTests"/>. Emails are fake; networks are documentation ranges.
/// </summary>
public sealed class AccountAuthenticationBackoffTests
{
    private const string Restaurant = "198.51.100.10";
    private const string Elsewhere = "203.0.113.20";
    private static readonly Guid Alpha = Guid.Parse("a1a1a1a1-0000-0000-0000-000000000001");
    private static readonly Guid Beta = Guid.Parse("b2b2b2b2-0000-0000-0000-000000000002");

    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 12, 8, 0, 0, TimeSpan.Zero));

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
        var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");

        for (var i = 0; i < 5; i++)
            Assert.True((await backoff.TryBeginAsync(account, Restaurant, Ct)).Allowed);

        var observed = new List<TimeSpan>();
        for (var i = 0; i < 8; i++)
        {
            var refused = await backoff.TryBeginAsync(account, Restaurant, Ct);
            Assert.False(refused.Allowed);
            observed.Add(refused.RetryAfter);

            // Refused attempts do not count: the same answer until the cooldown has passed.
            _clock.Advance(refused.RetryAfter - TimeSpan.FromSeconds(1));
            Assert.False((await backoff.TryBeginAsync(account, Restaurant, Ct)).Allowed);
            _clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True((await backoff.TryBeginAsync(account, Restaurant, Ct)).Allowed);
        }

        Assert.Equal(new[] { 30, 60, 120, 240, 480, 900, 900, 900 }.Select(seconds => TimeSpan.FromSeconds(seconds)), observed);
    }

    [Fact]
    public async Task Failures_AreForgotten_AfterTheFailureMemoryWithoutAFailure()
    {
        var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        for (var i = 0; i < 5; i++)
            await backoff.TryBeginAsync(account, Restaurant, Ct);
        Assert.False((await backoff.TryBeginAsync(account, Restaurant, Ct)).Allowed);

        _clock.Advance(TimeSpan.FromHours(1));

        // Five free failures again.
        for (var i = 0; i < 5; i++)
            Assert.True((await backoff.TryBeginAsync(account, Restaurant, Ct)).Allowed);
        Assert.False((await backoff.TryBeginAsync(account, Restaurant, Ct)).Allowed);
    }

    [Fact]
    public async Task ASuccess_UsesNoFailure()
    {
        var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");

        // Twenty successful sign-ins in a row, then the five free failures are all still there.
        for (var i = 0; i < 20; i++)
        {
            Assert.True((await backoff.TryBeginAsync(account, Restaurant, Ct)).Allowed);
            await backoff.RecordSuccessAsync(account, Restaurant, Ct);
        }

        for (var i = 0; i < 5; i++)
            Assert.True((await backoff.TryBeginAsync(account, Elsewhere, Ct)).Allowed);
        Assert.False((await backoff.TryBeginAsync(account, Elsewhere, Ct)).Allowed);
    }

    [Fact]
    public async Task EmailCaseAndSurroundingSpaces_AreTheSameAccount()
    {
        var backoff = Create();
        var spellings = new[] { "owner@alpha.test", "OWNER@ALPHA.TEST", "  Owner@Alpha.Test ", "owner@alpha.test\t", "oWnEr@alpha.TEST" };

        foreach (var email in spellings)
            Assert.True((await backoff.TryBeginAsync(AuthenticationAccount.Tenant(Alpha, email), Restaurant, Ct)).Allowed);

        Assert.False((await backoff.TryBeginAsync(AuthenticationAccount.Tenant(Alpha, "Owner@alpha.test"), Restaurant, Ct)).Allowed);
    }

    [Fact]
    public async Task EachTenant_AndCentralAdmin_CountTheirOwnAccounts()
    {
        var backoff = Create();
        const string email = "owner@shared.test";
        for (var i = 0; i < 5; i++)
            await backoff.TryBeginAsync(AuthenticationAccount.Tenant(Alpha, email), Restaurant, Ct);
        Assert.False((await backoff.TryBeginAsync(AuthenticationAccount.Tenant(Alpha, email), Restaurant, Ct)).Allowed);

        Assert.True((await backoff.TryBeginAsync(AuthenticationAccount.Tenant(Beta, email), Restaurant, Ct)).Allowed);
        Assert.True((await backoff.TryBeginAsync(AuthenticationAccount.CentralAdmin(email), Restaurant, Ct)).Allowed);
        Assert.Throws<ArgumentException>(() => AuthenticationAccount.Tenant(Guid.Empty, email));
    }

    // --- Distributed attacks and denial of service --------------------------------------------------

    [Fact]
    public async Task FailuresSpreadOverManyNetworks_CoolTheAccountDownOnEveryNewNetwork()
    {
        var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");

        for (var i = 0; i < 5; i++)
            Assert.True((await backoff.TryBeginAsync(account, $"198.51.100.{100 + i}", Ct)).Allowed);

        var refused = await backoff.TryBeginAsync(account, "198.51.100.200", Ct);
        Assert.False(refused.Allowed);
        Assert.Equal(TimeSpan.FromSeconds(30), refused.RetryAfter);
    }

    [Fact]
    public async Task ANetworkKnownForTheAccount_IsNotKeptOut_ByFailuresFromOtherNetworks()
    {
        var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        Assert.True((await backoff.TryBeginAsync(account, Restaurant, Ct)).Allowed);
        await backoff.RecordSuccessAsync(account, Restaurant, Ct);

        // An attacker who knows the email keeps the account at its longest cooldown from many networks for a day.
        for (var hour = 0; hour < 24; hour++)
        {
            for (var i = 0; i < 20; i++)
            {
                var attempt = await backoff.TryBeginAsync(account, $"203.0.113.{i}", Ct);
                if (attempt.Allowed)
                    continue;
                Assert.InRange(attempt.RetryAfter, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(15));
            }

            // The restaurant's own network is never refused.
            Assert.True((await backoff.TryBeginAsync(account, Restaurant, Ct)).Allowed);
            await backoff.RecordSuccessAsync(account, Restaurant, Ct);
            _clock.Advance(TimeSpan.FromMinutes(15));
        }
    }

    [Fact]
    public async Task OnAKnownNetwork_TheAccountStillCoolsDown_AfterItsOwnFailuresThere()
    {
        var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        await backoff.TryBeginAsync(account, Restaurant, Ct);
        await backoff.RecordSuccessAsync(account, Restaurant, Ct);

        for (var i = 0; i < 5; i++)
            Assert.True((await backoff.TryBeginAsync(account, Restaurant, Ct)).Allowed);

        var refused = await backoff.TryBeginAsync(account, Restaurant, Ct);
        Assert.False(refused.Allowed);
        Assert.Equal(TimeSpan.FromSeconds(30), refused.RetryAfter);
    }

    [Fact]
    public async Task AKnownNetwork_IsForgotten_AfterItsLifetime()
    {
        var backoff = Create(options => options.KnownNetworkLifetime = TimeSpan.FromDays(2));
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        await backoff.TryBeginAsync(account, Restaurant, Ct);
        await backoff.RecordSuccessAsync(account, Restaurant, Ct);
        _clock.Advance(TimeSpan.FromDays(2));

        for (var i = 0; i < 5; i++)
            await backoff.TryBeginAsync(account, $"203.0.113.{i}", Ct);

        Assert.False((await backoff.TryBeginAsync(account, Restaurant, Ct)).Allowed);
    }

    [Fact]
    public async Task OnANewNetwork_TheUserWaitsAtMostTheLongestCooldown_AfterTheLastFailure()
    {
        var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        // The attacker tries again from a new network the moment each cooldown ends, until twelve failures are counted.
        var failures = 0;
        while (failures < 12)
        {
            var attempt = await backoff.TryBeginAsync(account, $"203.0.113.{failures}", Ct);
            if (attempt.Allowed)
                failures++;
            else
                _clock.Advance(attempt.RetryAfter);
        }

        var refused = await backoff.TryBeginAsync(account, Restaurant, Ct);
        Assert.False(refused.Allowed);
        Assert.Equal(TimeSpan.FromMinutes(15), refused.RetryAfter);

        _clock.Advance(refused.RetryAfter);
        Assert.True((await backoff.TryBeginAsync(account, Restaurant, Ct)).Allowed);
    }

    // --- Concurrency, bounds and keys ---------------------------------------------------------------

    [Fact]
    public async Task ConcurrentChecks_NeverGetMoreThanTheFreeFailures()
    {
        var backoff = Create();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");

        var decisions = await Task.WhenAll(Enumerable.Range(0, 200).Select(i =>
            Task.Run(() => backoff.TryBeginAsync(account, $"203.0.113.{i % 50}", Ct))));

        Assert.Equal(5, decisions.Count(decision => decision.Allowed));
    }

    [Fact]
    public async Task AFloodOfRandomEmails_StaysWithinTheRecordLimit()
    {
        using var backoff = Create(options => options.MaxFailureRecords = 100);

        for (var i = 0; i < 5_000; i++)
            await backoff.TryBeginAsync(AuthenticationAccount.Tenant(Alpha, $"{Guid.NewGuid():N}@random.test"), $"203.0.113.{i % 200}", Ct);

        Assert.InRange(backoff.FailureRecordCount, 1, 100);
        Assert.Equal(0, backoff.KnownNetworkCount);
    }

    [Fact]
    public async Task KnownNetworks_StayWithinTheirOwnLimit_AndOnlySuccessesAddThem()
    {
        using var backoff = Create(options => options.MaxKnownNetworkRecords = 100);

        for (var i = 0; i < 1_000; i++)
        {
            var account = AuthenticationAccount.Tenant(Alpha, $"user{i}@alpha.test");
            await backoff.TryBeginAsync(account, Restaurant, Ct);
            await backoff.RecordSuccessAsync(account, Restaurant, Ct);
        }

        Assert.InRange(backoff.KnownNetworkCount, 1, 100);
    }

    [Fact]
    public void Keys_AndTags_ContainNeitherTheEmailNorTheNetwork_AndDifferPerProcessKey()
    {
        var keys = new AccountAuthenticationBackoffKeys(new byte[32]);
        var otherKeys = new AccountAuthenticationBackoffKeys(Enumerable.Repeat((byte)7, 32).ToArray());
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");

        var accountKey = keys.Account(account);
        var networkKey = keys.AccountOnNetwork(accountKey, Restaurant);
        var tag = keys.Tag(accountKey);

        Assert.Matches("^[0-9a-f]{64}$", accountKey);
        Assert.Matches("^[0-9a-f]{64}$", networkKey);
        Assert.Matches("^[0-9a-f]{12}$", tag);
        Assert.False(accountKey.StartsWith(tag, StringComparison.Ordinal));
        foreach (var value in new[] { accountKey, networkKey, tag })
        {
            Assert.DoesNotContain("owner", value, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("198.51", value, StringComparison.Ordinal);
        }

        Assert.NotEqual(accountKey, otherKeys.Account(account));
        Assert.NotEqual(accountKey, keys.Account(AuthenticationAccount.Tenant(Beta, "owner@alpha.test")));
        Assert.NotEqual(accountKey, keys.Account(AuthenticationAccount.CentralAdmin("owner@alpha.test")));
        Assert.Equal("Tenant", account.ToString());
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

    private ProcessLocalAccountAuthenticationBackoff Create(Action<AccountAuthenticationBackoffOptions>? configure = null)
    {
        var options = new AccountAuthenticationBackoffOptions();
        configure?.Invoke(options);
        Assert.True(new AccountAuthenticationBackoffOptionsValidator().Validate(null, options).Succeeded);
        return new ProcessLocalAccountAuthenticationBackoff(
            Options.Create(options),
            _clock,
            NullLogger<ProcessLocalAccountAuthenticationBackoff>.Instance);
    }

    private static AccountAuthenticationBackoffOptions Bind(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        using var provider = new ServiceCollection().AddLogging().AddWaslaCredentialAttemptProtection(configuration).BuildServiceProvider();
        return provider.GetRequiredService<IOptions<AccountAuthenticationBackoffOptions>>().Value;
    }
}

/// <summary>A clock the test moves by hand. Thread-safe, so concurrent requests can read it.</summary>
internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private long _utcTicks = start.UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _utcTicks, by.Ticks);
}
