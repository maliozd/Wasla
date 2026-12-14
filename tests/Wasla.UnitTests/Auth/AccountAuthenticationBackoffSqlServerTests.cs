using System.Data;
using System.Diagnostics;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Auth;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Security.RateLimiting;
using Wasla.UnitTests.Billing;
using Wasla.Web;
using Wasla.Web.Security;

namespace Wasla.UnitTests.Auth;

/// <summary>
/// The CentralDb account backoff of WAS-99 on a real SQL Server (a throwaway CentralDb from
/// <see cref="SqlServerCentralDatabase"/>). Over HTTP, two Web hosts and an Api host, each with its own service provider
/// and connection pool as separate processes would have, share one account budget, and a Web host started again over
/// the same databases keeps it. At the store, callers on eight pools released at one barrier never get more than the
/// free failures, and concurrent inserts never exceed the record limits. A CentralDb that cannot be reached refuses the
/// login with 503 and no password check. The hosts' tenant registry stays on their SQLite CentralDb; only the backoff
/// records are on SQL Server. Users and passwords are fake; addresses are documentation ranges.
/// </summary>
public sealed class AccountAuthenticationBackoffSqlServerTests : IClassFixture<SqlServerCentralDatabase>, IAsyncLifetime
{
    private const string WrongPassword = "Wrong-Password-1";
    private const string CentralHost = "wasla.local";
    private static readonly Guid Alpha = Guid.Parse("a1a1a1a1-0000-0000-0000-0000000000a1");
    private static readonly Guid Beta = Guid.Parse("b2b2b2b2-0000-0000-0000-0000000000b2");

    private readonly SqlServerCentralDatabase _db;
    private readonly CredentialCheckProbe _probe = new();
    private readonly List<IAsyncDisposable> _hosts = [];
    private TenantSessionStorage? _storage;
    private int _nextNetwork;

    public AccountAuthenticationBackoffSqlServerTests(SqlServerCentralDatabase db) => _db = db;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        // Every test starts with empty tables; the database is this class's own.
        await using var db = _db.Open("Setup");
        await db.AuthenticationFailureCounters.ExecuteDeleteAsync(Ct);
        await db.AuthenticationKnownNetworks.ExecuteDeleteAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        for (var i = _hosts.Count - 1; i >= 0; i--)
            await _hosts[i].DisposeAsync();
        _storage?.Dispose();
    }

    // --- Several processes and restarts over HTTP ---------------------------------------------------

    [Fact]
    public async Task TwoWebInstancesAndTheApi_ShareOneAccountBudget()
    {
        var (web1, web2, api) = await StartInstancesAsync();
        var owner = web1.SeedUser(_storage!.AlphaId, "owner@alpha.test", UserRole.Owner);
        using var first = web1.Client(TenantSessionWebHost.AlphaHost);
        using var second = web2.Client(TenantSessionWebHost.AlphaHost);
        using var apiClient = api.Client(TenantSessionWebHost.AlphaHost);

        // Five failures, spread over the three processes and five networks.
        Assert.Equal(HttpStatusCode.OK, (await AccountLoginBackoffTests.PostLoginAsync(first, "/auth/login", owner.Email, WrongPassword, forwardedFor: NewNetwork())).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AccountLoginBackoffTests.PostLoginAsync(second, "/auth/login", owner.Email, WrongPassword, forwardedFor: NewNetwork())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await AccountLoginBackoffTests.ValidateAsync(apiClient, owner.Email, WrongPassword, NewNetwork())).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AccountLoginBackoffTests.PostLoginAsync(first, "/auth/login", owner.Email, WrongPassword, forwardedFor: NewNetwork())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await AccountLoginBackoffTests.ValidateAsync(apiClient, owner.Email, WrongPassword, NewNetwork())).StatusCode);

        // Every process now refuses the right password from a network none of them saw.
        Assert.InRange(RateLimitTestConfig.RetryAfterSeconds(await AccountLoginBackoffTests.PostLoginAsync(first, "/auth/login", owner.Email, TenantSessionWebHost.Password, forwardedFor: NewNetwork())), 540, 600);
        Assert.InRange(RateLimitTestConfig.RetryAfterSeconds(await AccountLoginBackoffTests.PostLoginAsync(second, "/auth/login", owner.Email, TenantSessionWebHost.Password, forwardedFor: NewNetwork())), 540, 600);
        Assert.InRange(RateLimitTestConfig.RetryAfterSeconds(await AccountLoginBackoffTests.ValidateAsync(apiClient, owner.Email, TenantSessionWebHost.Password, NewNetwork())), 540, 600);
        Assert.Equal(5, _probe.TenantChecks);

        // Tenant beta's account with the same email, and the Central Admin account, are untouched.
        var betaOwner = web1.SeedUser(_storage.BetaId, owner.Email, UserRole.Owner);
        using var beta = web2.Client(TenantSessionWebHost.BetaHost);
        Assert.Equal(HttpStatusCode.Redirect, (await AccountLoginBackoffTests.PostLoginAsync(beta, "/auth/login", betaOwner.Email, TenantSessionWebHost.Password, forwardedFor: NewNetwork())).StatusCode);
        using var admin = web1.Client(CentralHost);
        Assert.Equal(HttpStatusCode.OK, (await AccountLoginBackoffTests.PostLoginAsync(admin, "/admin/login", owner.Email, WrongPassword, forwardedFor: NewNetwork())).StatusCode);
    }

    [Fact]
    public async Task TheBudgetAndTheKnownNetwork_SurviveARestart()
    {
        const string restaurant = "198.51.100.10";
        _storage = new TenantSessionStorage();
        var web = await StartWebAsync("Web-before-restart");
        var owner = web.SeedUser(_storage.AlphaId, "owner@alpha.test", UserRole.Owner);
        using (var terminal = web.Client(TenantSessionWebHost.AlphaHost))
            Assert.Equal(HttpStatusCode.Redirect, (await AccountLoginBackoffTests.PostLoginAsync(terminal, "/auth/login", owner.Email, TenantSessionWebHost.Password, forwardedFor: restaurant)).StatusCode);
        using (var attacker = web.Client(TenantSessionWebHost.AlphaHost))
        {
            for (var i = 0; i < 5; i++)
                await AccountLoginBackoffTests.PostLoginAsync(attacker, "/auth/login", owner.Email, WrongPassword, forwardedFor: NewNetwork());
        }

        await web.DisposeAsync();
        _hosts.Remove(web);
        var restarted = await StartWebAsync("Web-after-restart");

        using var phone = restarted.Client(TenantSessionWebHost.AlphaHost);
        var refused = await AccountLoginBackoffTests.PostLoginAsync(phone, "/auth/login", owner.Email, TenantSessionWebHost.Password, forwardedFor: "192.0.2.50");
        Assert.InRange(RateLimitTestConfig.RetryAfterSeconds(refused), 1, 600);
        using var shift = restarted.Client(TenantSessionWebHost.AlphaHost);
        Assert.Equal(HttpStatusCode.Redirect, (await AccountLoginBackoffTests.PostLoginAsync(shift, "/auth/login", owner.Email, TenantSessionWebHost.Password, forwardedFor: restaurant)).StatusCode);
        Assert.Equal(7, _probe.TenantChecks);
    }

    [Fact]
    public async Task ConcurrentAttemptsOnThreeProcesses_NeverGetMoreThanTheFreeFailures()
    {
        // The locks across processes are tested here, not the time limits: with the production limits a machine slow
        // enough that a check's start takes over 2 seconds lets that check run under the network limit only.
        const int attempts = 30;
        var (web1, web2, api) = await StartInstancesAsync(RaceTimeouts);
        var owner = web1.SeedUser(_storage!.AlphaId, "owner@alpha.test", UserRole.Owner);

        // Every attempt from its own client and network, prepared first, then sent at once.
        var prepared = new List<Func<Task<HttpResponseMessage>>>();
        var clients = new List<TenantSessionClient>();
        try
        {
            for (var i = 0; i < attempts; i++)
            {
                var network = NewNetwork();
                switch (i % 3)
                {
                    case 0:
                    case 1:
                        var host = i % 3 == 0 ? web1 : web2;
                        var client = host.Client(TenantSessionWebHost.AlphaHost);
                        clients.Add(client);
                        var token = await client.AntiforgeryTokenAsync("/auth/login");
                        prepared.Add(() => client.SendAsync(HttpMethod.Post, "/auth/login", new FormUrlEncodedContent(
                        [
                            new("Email", owner.Email),
                            new("Password", WrongPassword),
                            new("__RequestVerificationToken", token)
                        ]), [RateLimitTestConfig.ForwardedFor(network)]));
                        break;
                    default:
                        var apiClient = api.Client(TenantSessionWebHost.AlphaHost);
                        clients.Add(apiClient);
                        prepared.Add(() => AccountLoginBackoffTests.ValidateAsync(apiClient, owner.Email, WrongPassword, network));
                        break;
                }
            }

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requests = prepared.Select(send => Task.Run(async () =>
            {
                await start.Task;
                return await send();
            })).ToList();
            start.SetResult();
            var responses = await Task.WhenAll(requests);

            Assert.Equal(5, _probe.TenantChecks);
            Assert.Equal(5, responses.Count(r => r.StatusCode is HttpStatusCode.OK or HttpStatusCode.Unauthorized));
            Assert.Equal(attempts - 5, responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests));
            await using var db = _db.Open("Inspector");
            Assert.Equal(new[] { 1, 5 }, (await db.AuthenticationFailureCounters.AsNoTracking().Select(c => c.Failures).ToListAsync(Ct)).Distinct().Order());
        }
        finally
        {
            clients.ForEach(client => client.Dispose());
        }
    }

    // --- When the records cannot be used in time: the network limit and the password check stay -----

    [Fact]
    public async Task WhenCentralDbCannotBeReached_LoginsAreCheckedAsUsual_UnderTheNetworkLimit()
    {
        _storage = new TenantSessionStorage();
        var unreachable = _db.MissingDatabaseOptions();
        var web = await TenantSessionWebHost.StartAsync(_storage.Keys, FailureLimit3(), services => UseBackoff(services, unreachable), storage: _storage);
        _hosts.Add(web);
        var api = await TenantSessionApiHost.StartAsync(web, _storage.Keys, FailureLimit3(), services => UseBackoff(services, unreachable));
        _hosts.Add(api);
        var owner = web.SeedUser(_storage.AlphaId, "owner@alpha.test", UserRole.Owner);

        await AssertCheckedUnderTheNetworkLimitAsync(() => web.Client(TenantSessionWebHost.AlphaHost), owner.Email, web: true);
        await AssertCheckedUnderTheNetworkLimitAsync(() => api.Client(TenantSessionWebHost.AlphaHost), owner.Email, web: false);
        using (var admin = web.Client(CentralHost))
            Assert.Equal(HttpStatusCode.OK, (await AccountLoginBackoffTests.PostLoginAsync(admin, "/admin/login", "ops@wasla.test", WrongPassword)).StatusCode);

        Assert.Equal(8, _probe.TenantChecks);
        Assert.Equal(1, _probe.AdminChecks);
        Assert.Contains(web.Logs.Entries, entry => entry.Contains("Account authentication backoff is unavailable; the password check runs under the network limit only.", StringComparison.Ordinal));
        Assert.All(web.Logs.Entries, entry => Assert.DoesNotContain(owner.Email, entry, StringComparison.OrdinalIgnoreCase));
        Assert.All(api.Logs.Entries, entry => Assert.DoesNotContain(owner.Email, entry, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WhenOtherChecksHoldTheAccountLock_TheLoginIsRefusedForOneSecond_WithoutAPasswordCheck()
    {
        // Only checks of the same account hold its lock, so a lock that stays busy means many checks of that account at
        // once, as in an attack on it. Such a check never runs unrecorded: it gets the cooldown's answer for 1 second.
        var (web, api) = await StartWebAndApiAsync(FailureLimit3());
        var owner = web.SeedUser(_storage!.AlphaId, "owner@alpha.test", UserRole.Owner);
        var network = NewNetwork();

        await using (var holder = await HoldAccountLockAsync(AuthenticationAccount.Tenant(_storage.AlphaId, owner.Email)))
        {
            // Five times with a failure limit of 3: a busy refusal uses none of the network's failures.
            for (var i = 0; i < 5; i++)
            {
                using var terminal = web.Client(TenantSessionWebHost.AlphaHost);
                var (refused, elapsed) = await PostLoginTimedAsync(terminal, owner.Email, TenantSessionWebHost.Password, network);
                Assert.Equal(1, RateLimitTestConfig.RetryAfterSeconds(refused));
                Assert.DoesNotContain(terminal.LastSetCookies, cookie => cookie.StartsWith(TenantAuthCookieNames.Active + "=", StringComparison.Ordinal));
                Assert.InRange(elapsed, CentralDbAccountAuthenticationBackoff.LockTimeout - TimeSpan.FromMilliseconds(200), HttpWaitLimit);
            }

            using var device = api.Client(TenantSessionWebHost.AlphaHost);
            var apiRefused = await AccountLoginBackoffTests.ValidateAsync(device, owner.Email, TenantSessionWebHost.Password, network);
            Assert.Equal(1, RateLimitTestConfig.RetryAfterSeconds(apiRefused));
            Assert.Equal("{\"error\":\"too_many_requests\"}", await apiRefused.Content.ReadAsStringAsync(Ct));
        }

        Assert.Equal(0, _probe.TenantChecks);
        Assert.DoesNotContain(web.Logs.Entries, entry => entry.Contains("Account authentication backoff is unavailable", StringComparison.Ordinal));

        // Once the lock is free the same network signs in: the refusals used none of its failures.
        await AssertCheckedUnderTheNetworkLimitAsync(() => web.Client(TenantSessionWebHost.AlphaHost), owner.Email, web: true, onNetwork: network);
        Assert.Equal(4, _probe.TenantChecks);
    }

    [Fact]
    public async Task WhenTheCounterQueryTimesOut_LoginsAreCheckedUnderTheNetworkLimit_AfterAtMostTheStoreTimeout()
    {
        var (web, api) = await StartWebAndApiAsync(FailureLimit3());
        var owner = web.SeedUser(_storage!.AlphaId, "owner@alpha.test", UserRole.Owner);

        // Another transaction holds the whole counter table: the account lock is granted, the counter query waits.
        await using (var blocker = _db.Open("Blocker"))
        {
            await using var transaction = await blocker.Database.BeginTransactionAsync(Ct);
            await blocker.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM AuthenticationFailureCounters WITH (TABLOCKX, HOLDLOCK)").ToListAsync(Ct);

            await AssertCheckedUnderTheNetworkLimitAsync(() => web.Client(TenantSessionWebHost.AlphaHost), owner.Email, web: true, expectWait: true);
            await AssertCheckedUnderTheNetworkLimitAsync(() => api.Client(TenantSessionWebHost.AlphaHost), owner.Email, web: false, expectWait: true);
            await transaction.RollbackAsync(Ct);
        }

        Assert.Equal(8, _probe.TenantChecks);
        var unavailable = web.Logs.Entries.Where(entry => entry.Contains("Account authentication backoff is unavailable; the password check runs under the network limit only.", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(unavailable);
        Assert.All(unavailable, entry => Assert.DoesNotContain("Reason=AccountLockNotGranted", entry, StringComparison.Ordinal));
    }

    /// <summary>
    /// One network, a failure limit of 3: the right password signs in, three wrong ones are checked, and the next attempt
    /// is refused by the network limit before any check, all with the normal answers. With <paramref name="expectWait"/>
    /// each checked attempt waits for the backoff's step timeout first, and never much longer.
    /// </summary>
    private async Task AssertCheckedUnderTheNetworkLimitAsync(Func<TenantSessionClient> newClient, string email, bool web, bool expectWait = false, string? onNetwork = null)
    {
        var network = onNetwork ?? NewNetwork();
        TenantSessionClient? client = null;
        async Task<HttpResponseMessage> AttemptAsync(string password)
        {
            // A new browser or device for every attempt, all on the same network.
            client?.Dispose();
            client = newClient();
            var (response, elapsed) = web
                ? await PostLoginTimedAsync(client, email, password, network)
                : await TimedAsync(() => AccountLoginBackoffTests.ValidateAsync(client, email, password, network));
            if (expectWait && response.StatusCode != HttpStatusCode.TooManyRequests)
                Assert.InRange(elapsed, CentralDbAccountAuthenticationBackoff.LockTimeout - TimeSpan.FromMilliseconds(200), HttpWaitLimit);
            return response;
        }

        var signedIn = await AttemptAsync(TenantSessionWebHost.Password);
        Assert.Equal(web ? HttpStatusCode.Redirect : HttpStatusCode.OK, signedIn.StatusCode);
        if (web)
            Assert.Contains(client!.LastSetCookies, cookie => cookie.StartsWith(TenantAuthCookieNames.Active + "=", StringComparison.Ordinal));

        for (var i = 0; i < 3; i++)
            Assert.Equal(web ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, (await AttemptAsync(WrongPassword)).StatusCode);

        Assert.InRange(RateLimitTestConfig.RetryAfterSeconds(await AttemptAsync(TenantSessionWebHost.Password)), 1, 300);
        client?.Dispose();
    }

    /// <summary>
    /// The most an attempt over HTTP may take when it waits for the backoff: the step's limit plus room for a machine
    /// busy with the whole test suite. It still fails an attempt that hangs until a command timeout.
    /// </summary>
    private static readonly TimeSpan HttpWaitLimit = CentralDbAccountAuthenticationBackoff.StoreTimeout + TimeSpan.FromSeconds(10);

    /// <summary>A Web login POST, timed alone: the login page that supplies its antiforgery token is fetched first.</summary>
    private static async Task<(HttpResponseMessage Response, TimeSpan Elapsed)> PostLoginTimedAsync(TenantSessionClient client, string email, string password, string network)
    {
        var token = await client.AntiforgeryTokenAsync("/auth/login");
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Email"] = email,
            ["Password"] = password,
            ["RememberMe"] = "false",
            ["__RequestVerificationToken"] = token
        });
        return await TimedAsync(() => client.SendAsync(HttpMethod.Post, "/auth/login", form, [RateLimitTestConfig.ForwardedFor(network)]));
    }

    private static async Task<(HttpResponseMessage Response, TimeSpan Elapsed)> TimedAsync(Func<Task<HttpResponseMessage>> send)
    {
        var watch = Stopwatch.StartNew();
        var response = await send();
        return (response, watch.Elapsed);
    }

    /// <summary>Holds the account's backoff lock in another connection, as concurrent checks of the account would.</summary>
    private async Task<IAsyncDisposable> HoldAccountLockAsync(AuthenticationAccount account)
    {
        var resource = CentralDbAccountAuthenticationBackoff.AccountLockPrefix
                       + Convert.ToHexString(new AccountAuthenticationBackoffKeys(BackoffTestKey.Key.Value).Account(account));
        var holder = _db.Open("Holder");
        var transaction = await holder.Database.BeginTransactionAsync(Ct);
        var granted = await holder.Database
            .SqlQueryRaw<int>("DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = {0}, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 0; SELECT @r AS [Value];", resource)
            .ToListAsync(Ct);
        Assert.True(Assert.Single(granted) >= 0);
        return new HeldLock(holder, transaction);
    }

    private sealed class HeldLock(CentralDbContext holder, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await transaction.RollbackAsync();
            await transaction.DisposeAsync();
            await holder.DisposeAsync();
        }
    }

    private static Dictionary<string, string?> FailureLimit3() => Configuration()
        .With("AuthenticationRateLimiting:TenantLogin:FailureLimit", "3")
        .With("AuthenticationRateLimiting:ApiCredentialValidation:FailureLimit", "3")
        .With("AuthenticationRateLimiting:CentralAdminLogin:FailureLimit", "3");

    private async Task<(TenantSessionWebHost Web, TenantSessionApiHost Api)> StartWebAndApiAsync(Dictionary<string, string?> configuration)
    {
        _storage = new TenantSessionStorage();
        var web = await TenantSessionWebHost.StartAsync(_storage.Keys, configuration, services => UseBackoff(services, _db.Options("Web")), storage: _storage);
        _hosts.Add(web);
        var api = await TenantSessionApiHost.StartAsync(web, _storage.Keys, configuration, services => UseBackoff(services, _db.Options("Api")));
        _hosts.Add(api);
        return (web, api);
    }

    // --- The store, raced on eight pools ------------------------------------------------------------

    [Fact]
    public async Task ConcurrentChecksOnEightPools_NeverGetMoreThanTheFreeFailures()
    {
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");

        var decisions = await RaceAsync(200, i => WithStoreAsync($"Race{i % 8}", null, store => store.FailAsync(account, $"203.0.113.{i % 100}", Ct)));

        Assert.Equal(5, decisions.Count(d => d.Outcome == AccountBackoffOutcome.Allowed));
        Assert.Equal(195, decisions.Count(d => d.Outcome == AccountBackoffOutcome.CoolingDown));
    }

    [Fact]
    public async Task TenantsAndCentralAdmin_KeepSeparateAccounts()
    {
        await using var store = Store("Separate");
        const string email = "owner@shared.test";
        for (var i = 0; i < 5; i++)
            Assert.True((await store.FailAsync(AuthenticationAccount.Tenant(Alpha, email), $"203.0.113.{i}", Ct)).Allowed);

        Assert.Equal(AccountBackoffOutcome.CoolingDown, (await store.FailAsync(AuthenticationAccount.Tenant(Alpha, email), "203.0.113.50", Ct)).Outcome);
        Assert.True((await store.FailAsync(AuthenticationAccount.Tenant(Beta, email), "203.0.113.50", Ct)).Allowed);
        Assert.True((await store.FailAsync(AuthenticationAccount.CentralAdmin(email), "203.0.113.50", Ct)).Allowed);
    }

    [Fact]
    public async Task ConcurrentInserts_NeverExceedTheFailureRecordLimit()
    {
        var (decisions, peak) = await WhileSamplingAsync("AuthenticationFailureCounters", () => RaceAsync(320, i =>
            WithStoreAsync($"Insert{i % 8}", o => o.MaxFailureRecords = 100,
                store => store.FailAsync(AuthenticationAccount.Tenant(Alpha, $"user{i}@random.test"), $"203.0.113.{i % 200}", Ct))));

        Assert.All(decisions, d => Assert.Equal(AccountBackoffOutcome.Allowed, d.Outcome));
        Assert.InRange(peak, 0, 100);
        Assert.Equal(100, await CountAsync("AuthenticationFailureCounters"));
    }

    [Fact]
    public async Task ConcurrentSignIns_NeverExceedTheKnownNetworkLimit()
    {
        var (decisions, peak) = await WhileSamplingAsync("AuthenticationKnownNetworks", () => RaceAsync(200, i =>
            WithStoreAsync($"Known{i % 8}", o => o.MaxKnownNetworkRecords = 100, async store =>
            {
                var account = AuthenticationAccount.Tenant(Alpha, $"user{i}@alpha.test");
                return await store.SucceedAsync(account, "198.51.100.10", Ct);
            })));

        Assert.All(decisions, d => Assert.Equal(AccountBackoffOutcome.Allowed, d.Outcome));
        Assert.InRange(peak, 0, 100);
        Assert.Equal(100, await CountAsync("AuthenticationKnownNetworks"));
        // No success counted a failure, and every check ended.
        await using var db = _db.Open("Inspector");
        Assert.False(await db.AuthenticationFailureCounters.AnyAsync(c => c.Failures != 0 || c.Pending != 0, Ct));
    }

    [Fact]
    public async Task AnAccountLockHeldByOtherChecks_RefusesTheCheckForOneSecond_NeverUnrecorded()
    {
        await using var store = Store("Waiting");
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        var resource = CentralDbAccountAuthenticationBackoff.AccountLockPrefix
                       + Convert.ToHexString(new AccountAuthenticationBackoffKeys(BackoffTestKey.Key.Value).Account(account));

        await using (var holder = _db.Open("Holder"))
        {
            await using var transaction = await holder.Database.BeginTransactionAsync(Ct);
            var granted = await holder.Database
                .SqlQueryRaw<int>("DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = {0}, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 0; SELECT @r AS [Value];", resource)
                .ToListAsync(Ct);
            Assert.True(Assert.Single(granted) >= 0);

            var watch = Stopwatch.StartNew();
            await using var check = await store.BeginAsync(account, "203.0.113.1", Ct);
            var decision = check.Decision;
            watch.Stop();

            Assert.Equal(AccountBackoffOutcome.CoolingDown, decision.Outcome);
            Assert.True(decision.Refused);
            Assert.Equal(CentralDbAccountAuthenticationBackoff.PendingRetryAfter, decision.RetryAfter);
            Assert.InRange(watch.Elapsed, CentralDbAccountAuthenticationBackoff.LockTimeout - TimeSpan.FromMilliseconds(200), CentralDbAccountAuthenticationBackoff.StoreTimeout + TimeSpan.FromSeconds(3));
            Assert.Equal(0, await CountAsync("AuthenticationFailureCounters"));
            await transaction.RollbackAsync(Ct);
        }

        Assert.True((await store.FailAsync(account, "203.0.113.1", Ct)).Allowed);
        Assert.Equal(2, await CountAsync("AuthenticationFailureCounters"));
    }

    // --- How a wait for the account lock ends: busy, the step's time limit, a cancelled request, a store failure ---

    [Fact]
    public async Task TheStepTimeLimitEndingWhileTheAccountLockIsBusy_RefusesTheCheckAsBusy()
    {
        // The step's time limit (1 s) ends long before the lock's own wait limit (30 s), while other checks hold it.
        var logs = new ListLogger<CentralDbAccountAuthenticationBackoff>();
        var timeouts = StoreTimeouts.Default with { Begin = TimeSpan.FromSeconds(1), BeginLock = TimeSpan.FromSeconds(30) };
        await using var store = Store("Deadline", timeouts: timeouts, logger: logs);
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");

        await using (await HoldAccountLockAsync(account))
        {
            var watch = Stopwatch.StartNew();
            await using var check = await store.BeginAsync(account, "203.0.113.1", Ct);
            watch.Stop();

            Assert.Equal(AccountBackoffOutcome.CoolingDown, check.Decision.Outcome);
            Assert.Equal(CentralDbAccountAuthenticationBackoff.PendingRetryAfter, check.Decision.RetryAfter);
            Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(800), TimeSpan.FromSeconds(15));
        }

        Assert.Equal(0, await CountAsync("AuthenticationFailureCounters"));
        Assert.DoesNotContain(logs.Entries, entry => entry.StartsWith("Error", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARequestCancelledWhileWaitingForTheAccountLock_IsCancelled_NeitherRefusedNorLetThrough()
    {
        var logs = new ListLogger<CentralDbAccountAuthenticationBackoff>();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");

        await using (await HoldAccountLockAsync(account))
        {
            await using var store = Store("Cancelled", timeouts: StoreTimeouts.Default with { BeginLock = TimeSpan.FromSeconds(30), Begin = TimeSpan.FromSeconds(40) }, logger: logs);
            using var leave = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            leave.CancelAfter(TimeSpan.FromMilliseconds(300));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.BeginAsync(account, "203.0.113.1", leave.Token));
        }

        Assert.Equal(0, await CountAsync("AuthenticationFailureCounters"));
        Assert.DoesNotContain(logs.Entries, entry => entry.StartsWith("Error", StringComparison.Ordinal) || entry.StartsWith("Warning", StringComparison.Ordinal));
        await using var next = Store("AfterCancel");
        Assert.True((await next.FailAsync(account, "203.0.113.1", Ct)).Allowed);
    }

    [Fact]
    public async Task AStoreFailureWhileWaitingForTheAccountLock_LetsTheCheckRunUnderTheNetworkLimit()
    {
        // The waiting connection is killed: a failure of the store, not a busy account and not a cancelled request.
        var logs = new ListLogger<CentralDbAccountAuthenticationBackoff>();
        var account = AuthenticationAccount.Tenant(Alpha, "owner@alpha.test");
        await using var store = Store("Killed", timeouts: StoreTimeouts.Default with { BeginLock = TimeSpan.FromSeconds(30), Begin = TimeSpan.FromSeconds(40) }, logger: logs);

        await using (await HoldAccountLockAsync(account))
        {
            var begin = store.BeginAsync(account, "203.0.113.1", Ct);
            await KillSessionWaitingForALockAsync("Wasla.BillingTests.Killed");
            await using var check = await begin;

            Assert.Equal(AccountBackoffOutcome.Unavailable, check.Decision.Outcome);
            Assert.False(check.Decision.Refused);
        }

        Assert.Contains(logs.Entries, entry => entry.StartsWith("Error Account authentication backoff is unavailable", StringComparison.Ordinal));
        Assert.Equal(0, await CountAsync("AuthenticationFailureCounters"));
    }

    /// <summary>Waits until a session of <paramref name="programName"/> waits for a lock, then kills it.</summary>
    private async Task KillSessionWaitingForALockAsync(string programName)
    {
        await using var admin = _db.Open("Admin");
        var connection = admin.Database.GetDbConnection();
        await connection.OpenAsync(Ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            await using var find = connection.CreateCommand();
            find.CommandText =
                "SELECT TOP (1) r.session_id FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id " +
                "WHERE s.program_name = @program AND r.wait_type LIKE N'LCK[_]M[_]%'";
            var program = find.CreateParameter();
            program.ParameterName = "@program";
            program.Value = programName;
            find.Parameters.Add(program);
            if (await find.ExecuteScalarAsync(timeout.Token) is short sessionId)
            {
                await using var kill = connection.CreateCommand();
                kill.CommandText = "KILL " + sessionId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                await kill.ExecuteNonQueryAsync(timeout.Token);
                return;
            }

            await Task.Delay(20, timeout.Token);
        }
    }

    [Fact]
    public async Task Cleanup_RunsBesideInserts_WithoutDeadlocks_AndLeavesOnlyLiveRows()
    {
        var now = DateTime.UtcNow;
        await using (var seed = _db.Open("Seed"))
        {
            for (var i = 0; i < 1_500; i++)
            {
                seed.AuthenticationFailureCounters.Add(new AuthenticationFailureCounter
                {
                    KeyHash = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),
                    Failures = 2,
                    LastFailureUtc = now - TimeSpan.FromHours(3),
                    ExpiresAtUtc = now - TimeSpan.FromHours(2)
                });
            }

            await seed.SaveChangesAsync(Ct);
        }

        var cleanup = Task.Run(async () =>
        {
            await using var db = _db.Open("Cleanup");
            var deleted = 0;
            for (var round = 0; round < 5; round++)
                deleted += (await new AuthenticationBackoffCleanup(db, TimeProvider.System, NullLogger<AuthenticationBackoffCleanup>.Instance).RunOnceAsync(Ct)).Failures;
            return deleted;
        }, Ct);
        var decisions = await RaceAsync(160, i => WithStoreAsync($"Beside{i % 8}", o => o.MaxFailureRecords = 10_000,
            store => store.FailAsync(AuthenticationAccount.Tenant(Alpha, $"beside{i}@random.test"), $"203.0.113.{i % 200}", Ct)));
        var deletedBeside = await cleanup;

        // A deadlock would surface as an unavailable check. Cleanup beside the inserts deleted only expired rows; a round
        // that found the insert lock busy for its whole wait ended early by design, so one more round, now alone,
        // finishes the job. Every live row the inserts wrote is still there.
        Assert.All(decisions, d => Assert.Equal(AccountBackoffOutcome.Allowed, d.Outcome));
        await using (var last = _db.Open("CleanupAfter"))
            deletedBeside += (await new AuthenticationBackoffCleanup(last, TimeProvider.System, NullLogger<AuthenticationBackoffCleanup>.Instance).RunOnceAsync(Ct)).Failures;
        Assert.Equal(1_500, deletedBeside);
        await using var inspector = _db.Open("Inspector");
        Assert.False(await inspector.AuthenticationFailureCounters.AnyAsync(c => c.ExpiresAtUtc <= now, Ct));
        Assert.InRange(await inspector.AuthenticationFailureCounters.CountAsync(Ct), 1, 320);
    }

    // --- Helpers ------------------------------------------------------------------------------------

    private async Task<(TenantSessionWebHost Web1, TenantSessionWebHost Web2, TenantSessionApiHost Api)> StartInstancesAsync(StoreTimeouts? timeouts = null)
    {
        _storage = new TenantSessionStorage();
        var web1 = await StartWebAsync("Web1", timeouts);
        var web2 = await StartWebAsync("Web2", timeouts);
        var api = await TenantSessionApiHost.StartAsync(web1, _storage.Keys, Configuration(), services => UseBackoff(services, _db.Options("Api"), timeouts));
        _hosts.Add(api);
        return (web1, web2, api);
    }

    private async Task<TenantSessionWebHost> StartWebAsync(string instance, StoreTimeouts? timeouts = null)
    {
        var web = await TenantSessionWebHost.StartAsync(_storage!.Keys, Configuration(), services => UseBackoff(services, _db.Options(instance), timeouts), storage: _storage);
        _hosts.Add(web);
        return web;
    }

    /// <summary>A first cooldown of ten minutes, so the real time a host start takes never ends one during a test.</summary>
    private static Dictionary<string, string?> Configuration() =>
        RateLimitTestConfig.Limits(60).TrustingLoopbackProxy().With("AuthenticationBackoff:FirstCooldown", "00:10:00");

    /// <summary>The probe, and the backoff on the given CentralDb, as this host's own process would have them.</summary>
    private void UseBackoff(IServiceCollection services, DbContextOptions<CentralDbContext> central, StoreTimeouts? timeouts = null)
    {
        _probe.Register(services);
        services.RemoveAll<IAccountAuthenticationBackoff>();
        services.AddScoped<IAccountAuthenticationBackoff>(provider => new CentralDbAccountAuthenticationBackoff(
            central,
            provider.GetRequiredService<AccountAuthenticationBackoffKey>(),
            provider.GetRequiredService<IOptions<AccountAuthenticationBackoffOptions>>(),
            TimeProvider.System,
            provider.GetRequiredService<ILogger<CentralDbAccountAuthenticationBackoff>>())
        {
            Timeouts = timeouts ?? StoreTimeouts.Default
        });
    }

    private CentralDbAccountAuthenticationBackoff Store(
        string instance,
        Action<AccountAuthenticationBackoffOptions>? configure = null,
        StoreTimeouts? timeouts = null,
        ILogger<CentralDbAccountAuthenticationBackoff>? logger = null)
    {
        var options = new AccountAuthenticationBackoffOptions();
        configure?.Invoke(options);
        return new CentralDbAccountAuthenticationBackoff(
            _db.Options(instance),
            BackoffTestKey.Key,
            Options.Create(options),
            TimeProvider.System,
            logger ?? NullLogger<CentralDbAccountAuthenticationBackoff>.Instance)
        {
            Timeouts = timeouts ?? StoreTimeouts.Default
        };
    }

    /// <summary>
    /// One call on a store of its own, as one request has, on the connection pool of <paramref name="instance"/>. The races
    /// test the locks and the limits, not the time limits (the held-lock and blocked-query tests do), so their stores wait
    /// as long as a slow CI runner needs instead of refusing a busy account or skipping a busy insert lock.
    /// </summary>
    private async Task<T> WithStoreAsync<T>(string instance, Action<AccountAuthenticationBackoffOptions>? configure, Func<CentralDbAccountAuthenticationBackoff, Task<T>> call)
    {
        await using var store = Store(instance, configure, RaceTimeouts);
        return await call(store);
    }

    private static readonly StoreTimeouts RaceTimeouts = new(
        TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(30));

    private string NewNetwork() => $"198.51.100.{Interlocked.Increment(ref _nextNetwork) + 100}";

    /// <summary>Runs <paramref name="callers"/> calls released together at one gate.</summary>
    private static async Task<T[]> RaceAsync<T>(int callers, Func<int, Task<T>> call)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, callers).Select(i => Task.Run(async () =>
        {
            await start.Task;
            return await call(i);
        })).ToArray();
        start.SetResult();
        return await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromMinutes(2), Ct);
    }

    /// <summary>Runs <paramref name="work"/> while another session counts <paramref name="table"/>, uncommitted rows included.</summary>
    private async Task<(T Result, long Peak)> WhileSamplingAsync<T>(string table, Func<Task<T>> work)
    {
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            await using var db = _db.Open("Sampler");
            long peak = 0;
            while (!stop.IsCancellationRequested)
            {
                var count = await db.Database
                    .SqlQueryRaw<long>(CountSql(table, uncommitted: true))
                    .SingleAsync(CancellationToken.None);
                peak = Math.Max(peak, count);
            }

            return peak;
        }, CancellationToken.None);

        var result = await work();
        await stop.CancelAsync();
        return (result, await sampler);
    }

    private async Task<int> CountAsync(string table)
    {
        await using var db = _db.Open("Inspector");
        return (int)await db.Database.SqlQueryRaw<long>(CountSql(table, uncommitted: false)).SingleAsync(Ct);
    }

    /// <summary>A fixed count statement for one of the two backoff tables.</summary>
    private static string CountSql(string table, bool uncommitted) => (table, uncommitted) switch
    {
        ("AuthenticationFailureCounters", false) => "SELECT COUNT_BIG(*) AS [Value] FROM [AuthenticationFailureCounters]",
        ("AuthenticationFailureCounters", true) => "SELECT COUNT_BIG(*) AS [Value] FROM [AuthenticationFailureCounters] WITH (READUNCOMMITTED)",
        ("AuthenticationKnownNetworks", false) => "SELECT COUNT_BIG(*) AS [Value] FROM [AuthenticationKnownNetworks]",
        ("AuthenticationKnownNetworks", true) => "SELECT COUNT_BIG(*) AS [Value] FROM [AuthenticationKnownNetworks] WITH (READUNCOMMITTED)",
        _ => throw new ArgumentOutOfRangeException(nameof(table), table, "Not a backoff table.")
    };
}

/// <summary>
/// The <c>AddAuthenticationBackoff</c> CentralDb migration (WAS-99) on SQL Server: its tables, key and index types, and
/// that it reverts and applies again.
/// </summary>
public sealed class AuthenticationBackoffMigrationSqlServerTests : IClassFixture<SqlServerCentralDatabase>
{
    private readonly SqlServerCentralDatabase _db;

    public AuthenticationBackoffMigrationSqlServerTests(SqlServerCentralDatabase db) => _db = db;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheMigration_CreatesBothTables_AndRevertsAndAppliesAgain()
    {
        await using var db = _db.Open("Setup");
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));

        Assert.Equal(
            new[] { "KeyHash binary 32 NOT NULL", "Failures int 4 NOT NULL", "LastFailureUtc datetime2 8 NULL", "ExpiresAtUtc datetime2 8 NOT NULL", "Pending int 4 NOT NULL", "PendingExpiresAtUtc datetime2 8 NULL", "RunningChecks varbinary 512 NULL" },
            await ColumnsAsync(db, "AuthenticationFailureCounters"));
        Assert.Equal(
            new[] { "KeyHash binary 32 NOT NULL", "LastSignInUtc datetime2 8 NOT NULL", "ExpiresAtUtc datetime2 8 NOT NULL" },
            await ColumnsAsync(db, "AuthenticationKnownNetworks"));
        Assert.Equal(
            new[] { "IX_AuthenticationFailureCounters_ExpiresAtUtc ExpiresAtUtc nonunique", "PK_AuthenticationFailureCounters KeyHash primary" },
            await IndexesAsync(db, "AuthenticationFailureCounters"));
        Assert.Equal(
            new[] { "IX_AuthenticationKnownNetworks_ExpiresAtUtc ExpiresAtUtc nonunique", "PK_AuthenticationKnownNetworks KeyHash primary" },
            await IndexesAsync(db, "AuthenticationKnownNetworks"));

        var migrations = db.Database.GetMigrations().ToList();
        var backoff = migrations.Single(m => m.EndsWith("_AddAuthenticationBackoff", StringComparison.Ordinal));
        var previous = migrations[migrations.IndexOf(backoff) - 1];
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync(previous, Ct);
        Assert.DoesNotContain(backoff, await db.Database.GetAppliedMigrationsAsync(Ct));
        Assert.Empty(await ColumnsAsync(db, "AuthenticationFailureCounters"));
        Assert.Empty(await ColumnsAsync(db, "AuthenticationKnownNetworks"));

        await migrator.MigrateAsync(null, Ct);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
        Assert.Equal(7, (await ColumnsAsync(db, "AuthenticationFailureCounters")).Count);
    }

    private static async Task<List<string>> ColumnsAsync(CentralDbContext db, string table) =>
        await ReadAsync(db,
            "SELECT c.name + ' ' + t.name + ' ' + CAST(c.max_length AS nvarchar(10)) + CASE WHEN c.is_nullable = 1 THEN ' NULL' ELSE ' NOT NULL' END " +
            "FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id " +
            "WHERE c.object_id = OBJECT_ID(@table) ORDER BY c.column_id",
            table);

    private static async Task<List<string>> IndexesAsync(CentralDbContext db, string table) =>
        await ReadAsync(db,
            "SELECT i.name + ' ' + c.name + CASE WHEN i.is_primary_key = 1 THEN ' primary' WHEN i.is_unique = 1 THEN ' unique' ELSE ' nonunique' END " +
            "FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id " +
            "JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id " +
            "WHERE i.object_id = OBJECT_ID(@table) ORDER BY i.name, ic.key_ordinal",
            table);

    private static async Task<List<string>> ReadAsync(CentralDbContext db, string sql, string table)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@table";
        parameter.Value = table;
        command.Parameters.Add(parameter);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
            rows.Add(reader.GetString(0));
        return rows;
    }
}
