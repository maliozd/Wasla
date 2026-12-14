using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Auth;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Security.RateLimiting;
using Wasla.Web;
using Wasla.Web.Security;

namespace Wasla.UnitTests.Auth;

/// <summary>
/// The WAS-99 login protection over HTTP, on the real Web and Api pipelines (<see cref="TenantSessionWebHost"/>,
/// <see cref="TenantSessionApiHost"/>): successful logins do not use the network's failures, so a restaurant's staff can
/// sign in behind one router at a shift change; an account cools down after its free failures, from any network, with
/// the same answer whatever the account's state; a network the account signed in from is not kept out by failures
/// elsewhere. Client networks come from <c>X-Forwarded-For</c> through the loopback test client as the trusted proxy.
/// The limiter and the backoff use a manual clock. Users and passwords are fake; addresses are documentation ranges.
/// </summary>
public sealed class AccountLoginBackoffTests : IAsyncLifetime
{
    private const string AdminEmail = "ops@wasla.test";
    private const string AdminPassword = "Ops-Test-Password-42";
    private const string CentralHost = "wasla.local";
    private const string WrongPassword = "Wrong-Password-1";
    private const string ValidatePath = "/api/auth/validate";

    private static readonly Regex AntiforgeryValue = new("(name=\"__RequestVerificationToken\"[^>]*value=\")[^\"]+", RegexOptions.Compiled);

    private readonly CredentialCheckProbe _probe = new();
    private readonly ManualClock _clock = new(DateTimeOffset.UtcNow);
    private DirectoryInfo? _keys;
    private TenantSessionWebHost _web = null!;
    private TenantSessionApiHost? _api;
    private AppUser _alphaOwner = null!;
    private int _nextNetwork;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_api is not null)
            await _api.DisposeAsync();
        if (_web is not null)
            await _web.DisposeAsync();
        if (_keys is not null)
        {
            try { _keys.Delete(recursive: true); } catch (IOException) { }
        }
    }

    private async Task StartWebAsync(Dictionary<string, string?>? configuration = null)
    {
        _web = await TenantSessionWebHost.StartAsync(
            configuration: configuration ?? new Dictionary<string, string?>(),
            configureServices: services =>
            {
                _probe.Register(services);
                UseClock(services, _clock);
            });
        _alphaOwner = _web.SeedUser(_web.AlphaId, "owner@alpha.test", UserRole.Owner);
        await using var central = _web.Central.CreateContext();
        central.CentralAdminUsers.Add(new CentralAdminUser
        {
            Email = AdminEmail,
            NormalizedEmail = AdminEmail.ToUpperInvariant(),
            DisplayName = "Ops",
            // Low work factor: fake test credentials only.
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(AdminPassword, workFactor: 4),
            IsActive = true
        });
        await central.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private async Task StartApiAsync(Dictionary<string, string?> configuration)
    {
        _keys = Directory.CreateTempSubdirectory("wasla-backoff-keys-");
        _web = await TenantSessionWebHost.StartAsync(_keys);
        _api = await TenantSessionApiHost.StartAsync(_web, _keys, configuration, services =>
        {
            _probe.Register(services);
            UseClock(services, _clock);
        });
        _alphaOwner = _web.SeedUser(_web.AlphaId, "owner@alpha.test", UserRole.Owner);
    }

    // --- Shift change: successful logins behind one router ------------------------------------------

    [Fact]
    public async Task ShiftChange_ThirtyStaffBehindOneRouter_AllSignIn_AndWrongPasswordsAreStillLimited()
    {
        // The production defaults: 60 attempts and 10 failures per tenant and network per 5 minutes, 5 free failures per
        // account. Every request comes from 127.0.0.1, the restaurant's one public address.
        await StartWebAsync();
        var roles = new[] { UserRole.Manager, UserRole.Kitchen, UserRole.Cashier, UserRole.Viewer, UserRole.Owner };
        var staff = Enumerable.Range(1, 30).Select(i => _web.SeedUser(_web.AlphaId, $"staff{i}@alpha.test", roles[i % roles.Length])).ToList();

        // Eight of them mistype their password once first.
        for (var i = 0; i < staff.Count; i++)
        {
            using var terminal = _web.Client(TenantSessionWebHost.AlphaHost);
            if (i % 4 == 0 && i < 32)
                Assert.Equal(HttpStatusCode.OK, (await PostLoginAsync(terminal, "/auth/login", staff[i].Email, WrongPassword)).StatusCode);
            await terminal.LoginAsync(staff[i].Email);
        }

        Assert.Equal(38, _probe.TenantChecks);

        // A wrong-password flood from the same network is limited after the tenth failure in the window.
        using var attacker = _web.Client(TenantSessionWebHost.AlphaHost);
        Assert.Equal(HttpStatusCode.OK, (await PostLoginAsync(attacker, "/auth/login", "guess1@alpha.test", WrongPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostLoginAsync(attacker, "/auth/login", "guess2@alpha.test", WrongPassword)).StatusCode);
        var limited = await PostLoginAsync(attacker, "/auth/login", "guess3@alpha.test", WrongPassword);
        Assert.InRange(RateLimitTestConfig.RetryAfterSeconds(limited), 1, 300);
        Assert.Equal(40, _probe.TenantChecks);
    }

    [Fact]
    public async Task ShiftChange_ThirtyStaffSigningInAtTheSameMoment_AllGetIn_AndWrongPasswordsAreStillLimited()
    {
        // The production defaults (10 failures per tenant and network). The checks are held until ten of them run at once,
        // so the thirty requests really overlap; ten is also the most that may run at once, as each could still fail.
        await StartWebAsync();
        var staff = Enumerable.Range(1, 30).Select(i => _web.SeedUser(_web.AlphaId, $"staff{i}@alpha.test", UserRole.Cashier)).ToList();
        var terminals = staff.Select(_ => _web.Client(TenantSessionWebHost.AlphaHost)).ToList();
        try
        {
            _probe.HoldUntilOverlapping(10);
            var signIns = await Task.WhenAll(staff.Select((user, i) =>
                PostLoginAsync(terminals[i], "/auth/login", user.Email, TenantSessionWebHost.Password)));

            Assert.All(signIns, response => Assert.Equal(HttpStatusCode.Redirect, response.StatusCode));
            Assert.All(terminals, terminal => Assert.NotNull(terminal.AuthCookie));
            Assert.Equal(30, _probe.TenantChecks);
            Assert.Equal(10, _probe.MostTenantChecksAtOnce);

            // The failure budget is untouched, and still holds for a concurrent wrong-password burst from the same network.
            var guesses = await Task.WhenAll(Enumerable.Range(1, 30).Select(async i =>
            {
                using var attacker = _web.Client(TenantSessionWebHost.AlphaHost);
                return await PostLoginAsync(attacker, "/auth/login", $"guess{i}@alpha.test", WrongPassword);
            }));
            Assert.Equal(10, guesses.Count(response => response.StatusCode == HttpStatusCode.OK));
            Assert.Equal(20, guesses.Count(response => response.StatusCode == HttpStatusCode.TooManyRequests));
            Assert.Equal(40, _probe.TenantChecks);
        }
        finally
        {
            terminals.ForEach(terminal => terminal.Dispose());
        }
    }

    [Fact]
    public async Task Api_ThirtyStaffCheckingAtTheSameMoment_AllSucceed_AndWrongPasswordsAreStillLimited()
    {
        await StartApiAsync(new Dictionary<string, string?>());
        var staff = Enumerable.Range(1, 30).Select(i => _web.SeedUser(_web.AlphaId, $"staff{i}@alpha.test", UserRole.Cashier)).ToList();

        _probe.HoldUntilOverlapping(10);
        var checks = await Task.WhenAll(staff.Select(async user =>
        {
            using var device = _api!.Client(TenantSessionWebHost.AlphaHost);
            return await ValidateAsync(device, user.Email, TenantSessionWebHost.Password);
        }));

        Assert.All(checks, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Equal(30, _probe.TenantChecks);
        Assert.Equal(10, _probe.MostTenantChecksAtOnce);

        var guesses = await Task.WhenAll(Enumerable.Range(1, 30).Select(async i =>
        {
            using var attacker = _api!.Client(TenantSessionWebHost.AlphaHost);
            return await ValidateAsync(attacker, $"guess{i}@alpha.test", WrongPassword);
        }));
        Assert.Equal(10, guesses.Count(response => response.StatusCode == HttpStatusCode.Unauthorized));
        Assert.Equal(20, guesses.Count(response => response.StatusCode == HttpStatusCode.TooManyRequests));
        Assert.Equal(40, _probe.TenantChecks);
    }

    [Fact]
    public async Task Api_SuccessfulChecksBehindOneRouter_UseNoFailures()
    {
        await StartApiAsync(new Dictionary<string, string?>());
        using var client = _api!.Client(TenantSessionWebHost.AlphaHost);

        for (var i = 0; i < 30; i++)
            Assert.Equal(HttpStatusCode.OK, (await ValidateAsync(client, _alphaOwner.Email, TenantSessionWebHost.Password)).StatusCode);

        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await ValidateAsync(client, $"guess{i}@alpha.test", WrongPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await ValidateAsync(client, _alphaOwner.Email, TenantSessionWebHost.Password)).StatusCode);
        Assert.Equal(40, _probe.TenantChecks);
    }

    // --- Checks that end without a verdict (review of PR #204) --------------------------------------

    [Fact]
    public async Task ASignInWhoseCheckFails_OrWhoseRequestIsCancelled_EndsItsRunningCheck_WithoutAFailure()
    {
        await StartWebAsync();

        // The tenant database fails during the check.
        _probe.FailNextTenantCheck();
        using (var terminal = _web.Client(TenantSessionWebHost.AlphaHost))
        {
            var failed = await PostLoginAsync(terminal, "/auth/login", _alphaOwner.Email, TenantSessionWebHost.Password);
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        }

        await WaitUntilNoCheckRunsAsync();

        // The browser goes away while the password is being checked.
        _probe.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checksBefore = _probe.TenantChecks;
        using (var terminal = _web.Client(TenantSessionWebHost.AlphaHost))
        using (var leave = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken))
        {
            var token = await terminal.AntiforgeryTokenAsync("/auth/login");
            var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Email"] = _alphaOwner.Email,
                ["Password"] = TenantSessionWebHost.Password,
                ["RememberMe"] = "false",
                ["__RequestVerificationToken"] = token
            });
            var request = terminal.SendUntilLeftAsync(HttpMethod.Post, "/auth/login", form, leave.Token);
            while (_probe.TenantChecks == checksBefore)
                await Task.Delay(10, TestContext.Current.CancellationToken);

            await leave.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        }

        await WaitUntilNoCheckRunsAsync();
        _probe.Gate = null;

        // Neither check counted a failure or moved a failure time, so the account still has its five free failures.
        await using (var central = _web.Central.CreateContext())
        {
            var counters = await central.AuthenticationFailureCounters.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, counters.Count);
            Assert.All(counters, counter =>
            {
                Assert.Equal(0, counter.Failures);
                Assert.Null(counter.LastFailureUtc);
                Assert.Equal(0, counter.Pending);
            });
        }

        using var client = _web.Client(TenantSessionWebHost.AlphaHost);
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.OK, (await PostLoginAsync(client, "/auth/login", _alphaOwner.Email, WrongPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostLoginAsync(client, "/auth/login", _alphaOwner.Email, TenantSessionWebHost.Password)).StatusCode);
    }

    [Fact]
    public async Task Api_ACheckThatFails_EndsItsRunningCheck_WithoutAFailure()
    {
        await StartApiAsync(new Dictionary<string, string?>());
        using var client = _api!.Client(TenantSessionWebHost.AlphaHost);

        _probe.FailNextTenantCheck();
        Assert.Equal(HttpStatusCode.InternalServerError, (await ValidateAsync(client, _alphaOwner.Email, TenantSessionWebHost.Password)).StatusCode);
        await WaitUntilNoCheckRunsAsync();

        await using (var central = _web.Central.CreateContext())
        {
            Assert.All(
                await central.AuthenticationFailureCounters.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken),
                counter =>
                {
                    Assert.Equal(0, counter.Failures);
                    Assert.Equal(0, counter.Pending);
                });
        }

        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await ValidateAsync(client, _alphaOwner.Email, WrongPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await ValidateAsync(client, _alphaOwner.Email, TenantSessionWebHost.Password)).StatusCode);
    }

    /// <summary>Waits until no account backoff record counts a running check: the server has ended every check.</summary>
    private async Task WaitUntilNoCheckRunsAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            await using (var central = _web.Central.CreateContext())
            {
                if (!await central.AuthenticationFailureCounters.AnyAsync(c => c.Pending != 0, timeout.Token))
                    return;
            }

            await Task.Delay(20, timeout.Token);
        }
    }

    // --- Environments that set only the WAS-90 PermitLimit ------------------------------------------

    [Fact]
    public async Task OnlyPermitLimit10Set_SuccessfulLoginsStillCountAgainstIt_AsBeforeWas99()
    {
        // An environment that kept AuthenticationRateLimiting__TenantLogin__PermitLimit=10 from WAS-90 and has no FailureLimit:
        // PermitLimit still counts every attempt, so the eleventh login in the window is refused even when all succeeded.
        await StartWebAsync(new Dictionary<string, string?> { ["AuthenticationRateLimiting:TenantLogin:PermitLimit"] = "10" });
        var staff = Enumerable.Range(1, 11).Select(i => _web.SeedUser(_web.AlphaId, $"staff{i}@alpha.test", UserRole.Manager)).ToList();

        for (var i = 0; i < 10; i++)
        {
            using var terminal = _web.Client(TenantSessionWebHost.AlphaHost);
            await terminal.LoginAsync(staff[i].Email);
        }

        using var eleventh = _web.Client(TenantSessionWebHost.AlphaHost);
        Assert.InRange(RateLimitTestConfig.RetryAfterSeconds(await PostLoginAsync(eleventh, "/auth/login", staff[10].Email, TenantSessionWebHost.Password)), 1, 300);
        Assert.Equal(10, _probe.TenantChecks);
    }

    [Fact]
    public async Task OnlyPermitLimit10Set_ThirtyStaffAtTheSameMoment_TenGetIn_TheRestAreRefusedUntilTheWindowEnds()
    {
        // The same override under concurrency: no attempt waits beyond the window's attempts, so the twenty over
        // PermitLimit are refused at once with the time until the window ends.
        await StartWebAsync(new Dictionary<string, string?> { ["AuthenticationRateLimiting:TenantLogin:PermitLimit"] = "10" });
        var staff = Enumerable.Range(1, 30).Select(i => _web.SeedUser(_web.AlphaId, $"staff{i}@alpha.test", UserRole.Cashier)).ToList();

        var responses = await Task.WhenAll(staff.Select(async user =>
        {
            using var terminal = _web.Client(TenantSessionWebHost.AlphaHost);
            return await PostLoginAsync(terminal, "/auth/login", user.Email, TenantSessionWebHost.Password);
        }));

        Assert.Equal(10, responses.Count(response => response.StatusCode == HttpStatusCode.Redirect));
        var refused = responses.Where(response => response.StatusCode == HttpStatusCode.TooManyRequests).ToList();
        Assert.Equal(20, refused.Count);
        Assert.All(refused, response => Assert.InRange(RateLimitTestConfig.RetryAfterSeconds(response), 2, 300));
        Assert.Equal(10, _probe.TenantChecks);
    }

    [Theory]
    [InlineData("3", 3)]
    [InlineData("100", 10)]
    public async Task OnlyPermitLimitSet_FailuresStopAtTheSmallerOfItAndTheDefaultFailureLimit(string permitLimit, int failuresAllowed)
    {
        await StartWebAsync(new Dictionary<string, string?> { ["AuthenticationRateLimiting:TenantLogin:PermitLimit"] = permitLimit });
        using var client = _web.Client(TenantSessionWebHost.AlphaHost);

        // Each failure for another email, so that no account cools down first.
        for (var i = 0; i < failuresAllowed; i++)
            Assert.Equal(HttpStatusCode.OK, (await PostLoginAsync(client, "/auth/login", $"guess{i}@alpha.test", WrongPassword)).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostLoginAsync(client, "/auth/login", _alphaOwner.Email, TenantSessionWebHost.Password)).StatusCode);
        Assert.Equal(failuresAllowed, _probe.TenantChecks);
    }

    [Fact]
    public async Task Api_OnlyPermitLimit10Set_SuccessfulChecksStillCountAgainstIt()
    {
        await StartApiAsync(new Dictionary<string, string?> { ["AuthenticationRateLimiting:ApiCredentialValidation:PermitLimit"] = "10" });
        using var client = _api!.Client(TenantSessionWebHost.AlphaHost);

        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.OK, (await ValidateAsync(client, _alphaOwner.Email, TenantSessionWebHost.Password)).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await ValidateAsync(client, _alphaOwner.Email, TenantSessionWebHost.Password)).StatusCode);
    }

    [Fact]
    public async Task AccountCooldownRejections_UseNoneOfTheNetworksFailures()
    {
        await StartWebAsync(new Dictionary<string, string?> { ["AuthenticationRateLimiting:TenantLogin:FailureLimit"] = "7" });
        var colleague = _web.SeedUser(_web.AlphaId, "manager@alpha.test", UserRole.Manager);
        using var terminal = _web.Client(TenantSessionWebHost.AlphaHost);

        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.OK, (await PostLoginAsync(terminal, "/auth/login", _alphaOwner.Email, WrongPassword)).StatusCode);
        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.TooManyRequests, (await PostLoginAsync(terminal, "/auth/login", _alphaOwner.Email, TenantSessionWebHost.Password)).StatusCode);

        // The network has used 5 of its 7 failures: the colleague still signs in and may mistype twice.
        using (var signedIn = _web.Client(TenantSessionWebHost.AlphaHost))
            await signedIn.LoginAsync(colleague.Email);
        using var other = _web.Client(TenantSessionWebHost.AlphaHost);
        Assert.Equal(HttpStatusCode.OK, (await PostLoginAsync(other, "/auth/login", colleague.Email, WrongPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostLoginAsync(other, "/auth/login", colleague.Email, WrongPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostLoginAsync(other, "/auth/login", colleague.Email, TenantSessionWebHost.Password)).StatusCode);
        Assert.Equal(8, _probe.TenantChecks);
    }

    // --- Account cooldown ---------------------------------------------------------------------------

    [Fact]
    public async Task FailuresFromManyNetworks_CoolTheAccountDown_WithThePageOfTheNetworkLimit_AndNoCredentialWork()
    {
        await StartWebAsync(RateLimitTestConfig.Limits(60).With("AuthenticationRateLimiting:TenantLogin:FailureLimit", "2").TrustingLoopbackProxy());
        using var client = _web.Client(TenantSessionWebHost.AlphaHost);
        var invalidCredentials = Localized("Auth.InvalidCredentials");

        for (var i = 0; i < 5; i++)
        {
            var failed = await PostLoginAsync(client, "/auth/login", _alphaOwner.Email, WrongPassword, "/orders/live-display", NewNetwork());
            Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
            Assert.Contains(invalidCredentials, await HtmlAsync(failed), StringComparison.Ordinal);
        }

        var opened = _web.Tenants.Opened.Count;
        // The right password from a network that never failed is refused too, before any database read.
        var cooling = await PostLoginAsync(client, "/auth/login", _alphaOwner.Email, TenantSessionWebHost.Password, "/orders/live-display", NewNetwork());

        Assert.Equal(30, RateLimitTestConfig.RetryAfterSeconds(cooling));
        Assert.Equal(5, _probe.TenantChecks);
        Assert.Equal(opened, _web.Tenants.Opened.Count);
        Assert.Null(cooling.Headers.Location);
        Assert.True(cooling.Headers.CacheControl?.NoStore);
        Assert.DoesNotContain(client.LastSetCookies, cookie => cookie.StartsWith(TenantAuthCookieNames.Active + "=", StringComparison.Ordinal));
        var coolingHtml = await HtmlAsync(cooling);
        Assert.Contains($"role=\"alert\">{Localized("Auth.Login.TooManyAttempts")}</div>", coolingHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(invalidCredentials, coolingHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(TenantSessionWebHost.Password, coolingHtml, StringComparison.Ordinal);

        // The per-network limit's page for the same submission is the same page: which limit applied cannot be told.
        var exhausted = NewNetwork();
        await PostLoginAsync(client, "/auth/login", "guess1@alpha.test", WrongPassword, "/orders/live-display", exhausted);
        await PostLoginAsync(client, "/auth/login", "guess2@alpha.test", WrongPassword, "/orders/live-display", exhausted);
        var networkLimited = await PostLoginAsync(client, "/auth/login", _alphaOwner.Email, TenantSessionWebHost.Password, "/orders/live-display", exhausted);
        Assert.Equal(HttpStatusCode.TooManyRequests, networkLimited.StatusCode);
        Assert.Equal(Normalize(await HtmlAsync(networkLimited)), Normalize(coolingHtml));
        Assert.Equal(networkLimited.Content.Headers.ContentType, cooling.Content.Headers.ContentType);

        var warning = Assert.Single(_web.Logs.Entries, entry => entry.StartsWith($"Warning {AuthenticationRateLimiting.LoggerCategory}: Authentication account cooldown", StringComparison.Ordinal));
        Assert.Contains($"Policy={AuthenticationRateLimitPolicies.TenantLogin}", warning, StringComparison.Ordinal);
        Assert.Contains($"TenantId={_web.AlphaId}", warning, StringComparison.Ordinal);
        Assert.Matches("AccountTag=[0-9a-f]{12} ", warning);
        foreach (var entry in _web.Logs.Entries.Where(entry => entry.Contains(AuthenticationRateLimiting.LoggerCategory, StringComparison.Ordinal)))
        {
            Assert.DoesNotContain(_alphaOwner.Email, entry, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("198.51.100.", entry, StringComparison.Ordinal);
            Assert.DoesNotContain(WrongPassword, entry, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task UnknownInactiveAndWrongPasswordAccounts_GetIdenticalAnswers_ThroughTheCooldown()
    {
        await StartWebAsync(RateLimitTestConfig.Limits(60).TrustingLoopbackProxy());
        var inactive = _web.SeedUser(_web.AlphaId, "former@alpha.test", UserRole.Manager, isActive: false);
        var cases = new[]
        {
            (Email: _alphaOwner.Email, Password: WrongPassword),
            // An inactive user with the right password.
            (Email: inactive.Email, Password: TenantSessionWebHost.Password),
            (Email: "nobody@alpha.test", Password: TenantSessionWebHost.Password)
        };

        var answers = new List<List<string>>();
        foreach (var (email, password) in cases)
        {
            using var client = _web.Client(TenantSessionWebHost.AlphaHost);
            var checksBefore = _probe.TenantChecks;
            var sequence = new List<string>();
            for (var i = 0; i < 7; i++)
            {
                var response = await PostLoginAsync(client, "/auth/login", email, password, "/orders/live-display", NewNetwork());
                sequence.Add(string.Join("\n",
                    (int)response.StatusCode,
                    response.Headers.TryGetValues("Retry-After", out var retryAfter) ? string.Join(",", retryAfter) : "-",
                    response.Headers.CacheControl?.ToString() ?? "-",
                    string.Join(",", client.LastSetCookies.Select(cookie => cookie.Split('=')[0])),
                    Normalize((await HtmlAsync(response)).Replace(email, "{email}", StringComparison.Ordinal))));
            }

            // One password verification per allowed attempt, none during the cooldown, whatever the account's state.
            Assert.Equal(5, _probe.TenantChecks - checksBefore);
            answers.Add(sequence);
        }

        Assert.Equal(answers[0], answers[1]);
        Assert.Equal(answers[0], answers[2]);
        Assert.StartsWith("429\n30\n", answers[0][5], StringComparison.Ordinal);
    }

    // --- Denial of service --------------------------------------------------------------------------

    [Fact]
    public async Task ANetworkTheAccountSignedInFrom_IsNotKeptOut_AndANewNetworkWaitsAtMostTheLongestCooldown()
    {
        await StartWebAsync(RateLimitTestConfig.Limits(60).TrustingLoopbackProxy());
        const string restaurant = "198.51.100.10";
        using var terminal = _web.Client(TenantSessionWebHost.AlphaHost);
        Assert.Equal(HttpStatusCode.Redirect, (await PostLoginAsync(terminal, "/auth/login", _alphaOwner.Email, TenantSessionWebHost.Password, forwardedFor: restaurant)).StatusCode);

        // Someone who knows the email keeps the account at its longest cooldown from many networks for two hours.
        using var attacker = _web.Client(TenantSessionWebHost.AlphaHost);
        for (var round = 0; round < 8; round++)
        {
            for (var i = 0; i < 5; i++)
                await PostLoginAsync(attacker, "/auth/login", _alphaOwner.Email, WrongPassword, forwardedFor: NewNetwork());

            // The restaurant's terminal signs in throughout.
            using var shift = _web.Client(TenantSessionWebHost.AlphaHost);
            Assert.Equal(HttpStatusCode.Redirect, (await PostLoginAsync(shift, "/auth/login", _alphaOwner.Email, TenantSessionWebHost.Password, forwardedFor: restaurant)).StatusCode);
            _clock.Advance(TimeSpan.FromMinutes(15));
            await PostLoginAsync(attacker, "/auth/login", _alphaOwner.Email, WrongPassword, forwardedFor: NewNetwork());
        }

        // A phone on a network the account never used waits for the cooldown, never longer than 15 minutes.
        using var phone = _web.Client(TenantSessionWebHost.AlphaHost);
        var refused = await PostLoginAsync(phone, "/auth/login", _alphaOwner.Email, TenantSessionWebHost.Password, forwardedFor: "192.0.2.50");
        var retryAfter = RateLimitTestConfig.RetryAfterSeconds(refused);
        Assert.InRange(retryAfter, 1, 900);

        _clock.Advance(TimeSpan.FromSeconds(retryAfter));
        Assert.Equal(HttpStatusCode.Redirect, (await PostLoginAsync(phone, "/auth/login", _alphaOwner.Email, TenantSessionWebHost.Password, forwardedFor: "192.0.2.50")).StatusCode);
    }

    // --- Isolation ----------------------------------------------------------------------------------

    [Fact]
    public async Task TheAccountIsPerTenantFromTheHost_AndCentralAdminIsSeparate()
    {
        await StartWebAsync(RateLimitTestConfig.Limits(60).TrustingLoopbackProxy());
        const string email = "owner@shared.test";
        _web.SeedUser(_web.AlphaId, email, UserRole.Owner);
        _web.SeedUser(_web.BetaId, email, UserRole.Owner);
        using var alpha = _web.Client(TenantSessionWebHost.AlphaHost);
        for (var i = 0; i < 5; i++)
            await PostLoginAsync(alpha, "/auth/login", email, WrongPassword, forwardedFor: NewNetwork());
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostLoginAsync(alpha, "/auth/login", email, TenantSessionWebHost.Password, forwardedFor: NewNetwork())).StatusCode);

        using var beta = _web.Client(TenantSessionWebHost.BetaHost);
        Assert.Equal(HttpStatusCode.Redirect, (await PostLoginAsync(beta, "/auth/login", email, TenantSessionWebHost.Password, forwardedFor: NewNetwork())).StatusCode);
        using var admin = _web.Client(CentralHost);
        Assert.Equal(HttpStatusCode.OK, (await PostLoginAsync(admin, "/admin/login", email, WrongPassword, forwardedFor: NewNetwork())).StatusCode);
    }

    [Fact]
    public async Task CentralAdmin_KnownAndUnknownEmails_CoolDownAlike()
    {
        await StartWebAsync(RateLimitTestConfig.Limits(60).TrustingLoopbackProxy());
        var invalidAdmin = Localized("Admin.InvalidCredentials");

        var answers = new List<List<string>>();
        foreach (var email in new[] { AdminEmail, "nobody@wasla.test" })
        {
            using var client = _web.Client(CentralHost);
            var sequence = new List<string>();
            for (var i = 0; i < 5; i++)
            {
                var failed = await PostLoginAsync(client, "/admin/login", email, WrongPassword, "/admin/restaurants", NewNetwork());
                Assert.Contains(invalidAdmin, await HtmlAsync(failed), StringComparison.Ordinal);
                sequence.Add($"{(int)failed.StatusCode}");
            }

            // The admin's right password is refused during the cooldown, exactly like an unknown email.
            var cooling = await PostLoginAsync(client, "/admin/login", email, email == AdminEmail ? AdminPassword : WrongPassword, "/admin/restaurants", NewNetwork());
            sequence.Add($"{RateLimitTestConfig.RetryAfterSeconds(cooling)}\n{Normalize((await HtmlAsync(cooling)).Replace(email, "{email}", StringComparison.Ordinal))}");
            Assert.DoesNotContain(client.LastSetCookies, cookie => cookie.StartsWith(CentralAdminAuthCookieNames.Active + "=", StringComparison.Ordinal));
            answers.Add(sequence);
        }

        Assert.Equal(answers[0], answers[1]);
        Assert.Equal(10, _probe.AdminChecks);
    }

    // --- Api ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Api_AccountCooldown_AnswersExactlyLikeTheNetworkLimit_WithoutCredentialWork()
    {
        await StartApiAsync(RateLimitTestConfig.Limits(60).With("AuthenticationRateLimiting:ApiCredentialValidation:FailureLimit", "2").TrustingLoopbackProxy());
        using var client = _api!.Client(TenantSessionWebHost.AlphaHost);
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await ValidateAsync(client, _alphaOwner.Email, WrongPassword, NewNetwork())).StatusCode);
        var opened = _web.Tenants.Opened.Count;

        var cooling = await ValidateAsync(client, _alphaOwner.Email, TenantSessionWebHost.Password, NewNetwork());

        Assert.Equal(30, RateLimitTestConfig.RetryAfterSeconds(cooling));
        Assert.Equal(5, _probe.TenantChecks);
        Assert.Equal(opened, _web.Tenants.Opened.Count);

        var exhausted = NewNetwork();
        await ValidateAsync(client, "guess1@alpha.test", WrongPassword, exhausted);
        await ValidateAsync(client, "guess2@alpha.test", WrongPassword, exhausted);
        var networkLimited = await ValidateAsync(client, _alphaOwner.Email, TenantSessionWebHost.Password, exhausted);
        Assert.Equal(HttpStatusCode.TooManyRequests, networkLimited.StatusCode);

        Assert.Equal(await BodyAsync(networkLimited), await BodyAsync(cooling));
        Assert.Equal("{\"error\":\"too_many_requests\"}", await BodyAsync(cooling));
        Assert.Equal(networkLimited.Content.Headers.ContentType, cooling.Content.Headers.ContentType);
        Assert.Equal(HeaderNames(networkLimited), HeaderNames(cooling));
        Assert.True(cooling.Headers.CacheControl?.NoStore);
        Assert.False(cooling.Headers.Contains("Set-Cookie"));
        Assert.Null(cooling.Headers.Location);
    }

    // --- Helpers ------------------------------------------------------------------------------------

    /// <summary>The limiter and the backoff with <paramref name="clock"/>, as the application registers them otherwise.</summary>
    internal static void UseClock(IServiceCollection services, TimeProvider clock)
    {
        services.RemoveAll<CredentialAttemptLimiter>();
        services.AddSingleton(provider => new CredentialAttemptLimiter(provider.GetRequiredService<IOptions<AuthenticationRateLimitOptions>>(), clock));
        services.RemoveAll<IAccountAuthenticationBackoff>();
        services.AddScoped<IAccountAuthenticationBackoff>(provider => new CentralDbAccountAuthenticationBackoff(
            provider.GetRequiredService<Microsoft.EntityFrameworkCore.DbContextOptions<Wasla.Infrastructure.Persistence.Central.CentralDbContext>>(),
            provider.GetRequiredService<AccountAuthenticationBackoffKey>(),
            provider.GetRequiredService<IOptions<AccountAuthenticationBackoffOptions>>(),
            clock,
            provider.GetRequiredService<ILogger<CentralDbAccountAuthenticationBackoff>>()));
    }

    /// <summary>A client network no other request of the test has used.</summary>
    private string NewNetwork() => $"198.51.100.{Interlocked.Increment(ref _nextNetwork) + 100}";

    internal static async Task<HttpResponseMessage> PostLoginAsync(
        TenantSessionClient client,
        string path,
        string email,
        string password,
        string? returnUrl = null,
        string? forwardedFor = null)
    {
        var token = await client.AntiforgeryTokenAsync(returnUrl is null ? path : $"{path}?returnUrl={Uri.EscapeDataString(returnUrl)}");
        var form = new List<KeyValuePair<string, string>>
        {
            new("Email", email),
            new("Password", password),
            new("RememberMe", "false"),
            new("__RequestVerificationToken", token)
        };
        if (returnUrl is not null)
            form.Add(new("ReturnUrl", returnUrl));

        KeyValuePair<string, string>[] headers = forwardedFor is null ? [] : [RateLimitTestConfig.ForwardedFor(forwardedFor)];
        return await client.SendAsync(HttpMethod.Post, path, new FormUrlEncodedContent(form), headers);
    }

    internal static Task<HttpResponseMessage> ValidateAsync(TenantSessionClient client, string email, string password, string? forwardedFor = null) =>
        client.SendAsync(HttpMethod.Post, ValidatePath, JsonContent.Create(new { email, password }),
            forwardedFor is null ? [] : [RateLimitTestConfig.ForwardedFor(forwardedFor)]);

    internal static async Task<string> HtmlAsync(HttpResponseMessage response) =>
        WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

    private static Task<string> BodyAsync(HttpResponseMessage response) =>
        response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

    private static string Normalize(string html) => AntiforgeryValue.Replace(html, "${1}{token}");

    private static List<string> HeaderNames(HttpResponseMessage response) =>
        response.Headers.Select(header => header.Key).Where(name => name != "Date").Order(StringComparer.OrdinalIgnoreCase).ToList();

    private string Localized(string key) =>
        _web.Services.GetRequiredService<IStringLocalizer<SharedResource>>().WithCulture("en-US", key);
}

internal static class LocalizerTestExtensions
{
    /// <summary>The resource value of <paramref name="key"/> in <paramref name="culture"/>; it must exist.</summary>
    public static string WithCulture(this IStringLocalizer localizer, string culture, string key)
    {
        var previous = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(culture);
        try
        {
            var value = localizer[key];
            Assert.False(value.ResourceNotFound, $"{key} has no {culture} resource.");
            return value.Value;
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = previous;
        }
    }
}
