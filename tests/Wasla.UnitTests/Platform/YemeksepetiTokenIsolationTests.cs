using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Diagnostics;
using Wasla.Integrations.Diagnostics;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Integrations.Platform.Yemeksepeti;
using Wasla.UnitTests.Diagnostics;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// WAS-88: one Yemeksepeti client instance serves every tenant in a process, so a cached middleware token must never be
/// handed to another platform connection or to other credentials. These tests drive the public
/// <see cref="YemeksepetiFoodPlatformClient.AcceptOrderAsync(Wasla.Integrations.Platform.ProviderConnectionContext, Wasla.Integrations.Platform.ProviderOrderReference, int, CancellationToken)"/>
/// boundary (WAS-306) against a fake middleware that issues one token per accepted username and password and records,
/// for every status update, the order it changed and the principal its bearer token was issued to. Each connection
/// accepts its own order, so a reused token shows up as another tenant's principal changing that order. Every
/// credential is fake and nothing leaves the process.
/// </summary>
public sealed class YemeksepetiTokenIsolationTests
{
    private const string SharedUsername = "shared-username";

    private static readonly Uri BaseAddress = new("https://yemeksepeti.example/");

    [Fact]
    public async Task SameUsername_WrongPassword_IsRejected_AndNeverReceivesAnotherConnectionsToken()
    {
        var provider = new FakeProvider();
        provider.Register(SharedUsername, "password-of-tenant-a", "tenant-a");
        var client = Create(provider);

        await Accept(client, Connection(SharedUsername, "password-of-tenant-a"), "tenant-a-order", CancellationToken.None);
        Assert.Equal(["tenant-a-order by tenant-a"], provider.Updates.ToArray());

        // Tenant B knows the username but not the password. The middleware must be asked, and must refuse.
        var ex = await Assert.ThrowsAsync<ProviderRequestException>(() =>
            Accept(client, Connection(SharedUsername, "guessed-password-of-tenant-b"), "tenant-b-order", CancellationToken.None));

        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.Equal("Token", ex.Operation);
        Assert.Equal(2, provider.TokenRequests);
        Assert.Equal(["tenant-a-order by tenant-a"], provider.Updates.ToArray());
    }

    [Fact]
    public async Task SameUsername_DifferentPasswords_EachConnectionChangesItsOrderOnlyWithItsOwnToken()
    {
        var provider = new FakeProvider();
        provider.Register(SharedUsername, "password-of-tenant-a", "tenant-a");
        provider.Register(SharedUsername, "password-of-tenant-b", "tenant-b");
        var client = Create(provider);

        await Accept(client, Connection(SharedUsername, "password-of-tenant-a"), "tenant-a-order", CancellationToken.None);
        await Accept(client, Connection(SharedUsername, "password-of-tenant-b"), "tenant-b-order", CancellationToken.None);

        Assert.Equal(["tenant-a-order by tenant-a", "tenant-b-order by tenant-b"], provider.Updates.ToArray());
        Assert.Equal(2, provider.TokenRequests);
    }

    [Fact]
    public async Task IdenticalCredentials_OnTwoConnections_DoNotShareACachedToken()
    {
        var provider = new FakeProvider();
        provider.Register(SharedUsername, "same-password", "shared-principal");
        var client = Create(provider);
        var first = Connection(SharedUsername, "same-password");
        var second = Connection(SharedUsername, "same-password");

        await Accept(client, first, CancellationToken.None);
        await Accept(client, second, CancellationToken.None);
        await Accept(client, first, CancellationToken.None);
        await Accept(client, second, CancellationToken.None);

        // One token per connection, each reused only by the connection that acquired it.
        Assert.Equal(2, provider.TokenRequests);
        var bearers = provider.StatusBearers.ToArray();
        Assert.Equal(4, bearers.Length);
        Assert.NotEqual(bearers[0], bearers[1]);
        Assert.Equal(bearers[0], bearers[2]);
        Assert.Equal(bearers[1], bearers[3]);
    }

    [Fact]
    public async Task SameConnection_SameCredentials_ReusesTheUnexpiredToken()
    {
        var provider = new FakeProvider();
        provider.Register(SharedUsername, "password-of-tenant-a", "tenant-a");
        var client = Create(provider);
        var connection = Connection(SharedUsername, "password-of-tenant-a");

        await Accept(client, connection, CancellationToken.None);
        await Accept(client, connection, CancellationToken.None);
        await Accept(client, connection, CancellationToken.None);

        Assert.Equal(1, provider.TokenRequests);
        Assert.Single(provider.StatusBearers.Distinct());
    }

    [Fact]
    public async Task Token_IsReusedUntilFiveMinutesBeforeExpiry_ThenRefreshed()
    {
        var clock = new LimiterClock();
        var provider = new FakeProvider();
        provider.Register(SharedUsername, "password-of-tenant-a", "tenant-a");
        var client = Create(provider, time: clock);
        var connection = Connection(SharedUsername, "password-of-tenant-a");

        await Accept(client, connection, CancellationToken.None);
        // expires_in is 1800 seconds; the token is still reused just before the 5-minute refresh margin.
        clock.Now += TimeSpan.FromMinutes(24);
        await Accept(client, connection, CancellationToken.None);
        Assert.Equal(1, provider.TokenRequests);

        clock.Now += TimeSpan.FromMinutes(2);
        await Accept(client, connection, CancellationToken.None);
        await Accept(client, connection, CancellationToken.None);

        Assert.Equal(2, provider.TokenRequests);
        var bearers = provider.StatusBearers.ToArray();
        Assert.Equal(bearers[0], bearers[1]);
        Assert.NotEqual(bearers[1], bearers[2]);
        Assert.Equal(bearers[2], bearers[3]);
    }

    [Fact]
    public async Task ExpiredEntries_ArePruned_WhenANewTokenIsAcquired()
    {
        var clock = new LimiterClock();
        var provider = new FakeProvider();
        var client = Create(provider, time: clock);
        for (var i = 0; i < 3; i++)
        {
            provider.Register($"user-{i}", $"password-{i}", $"tenant-{i}");
            await Accept(client, Connection($"user-{i}", $"password-{i}"), CancellationToken.None);
        }

        Assert.Equal(3, client.CachedTokenCount);

        // Rotated credentials and removed connections leave entries behind only until their token expires.
        clock.Now += TimeSpan.FromHours(3);
        provider.Register("user-new", "password-new", "tenant-new");
        await Accept(client, Connection("user-new", "password-new"), CancellationToken.None);

        Assert.Equal(1, client.CachedTokenCount);
    }

    [Fact]
    public async Task TokenCache_NeverGrowsPastItsBound()
    {
        var provider = new FakeProvider();
        provider.Register(SharedUsername, "same-password", "shared-principal");
        var client = Create(provider);

        for (var i = 0; i <= YemeksepetiFoodPlatformClient.MaxCachedTokens; i++)
            await Accept(client, Connection(SharedUsername, "same-password"), CancellationToken.None);

        Assert.Equal(YemeksepetiFoodPlatformClient.MaxCachedTokens, client.CachedTokenCount);
        Assert.Equal(YemeksepetiFoodPlatformClient.MaxCachedTokens + 1, provider.TokenRequests);
    }

    [Fact]
    public async Task RotatedPassword_AcquiresANewToken_AndNeverSendsTheOldOne()
    {
        var provider = new FakeProvider();
        provider.Register(SharedUsername, "old-password", "tenant-a");
        var client = Create(provider);
        var connection = Connection(SharedUsername, "old-password");

        await Accept(client, connection, CancellationToken.None);
        var oldToken = Assert.Single(provider.StatusBearers);

        provider.Register(SharedUsername, "new-password", "tenant-a");
        connection.EncryptedApiSecret = "new-password";
        await Accept(client, connection, CancellationToken.None);

        Assert.Equal(2, provider.TokenRequests);
        Assert.NotEqual(oldToken, provider.StatusBearers.Last());
    }

    [Fact]
    public async Task PasswordRotatedToAnInvalidValue_FailsInsteadOfUsingTheCachedToken()
    {
        var provider = new FakeProvider();
        provider.Register(SharedUsername, "old-password", "tenant-a");
        var client = Create(provider);
        var connection = Connection(SharedUsername, "old-password");

        await Accept(client, connection, CancellationToken.None);
        connection.EncryptedApiSecret = "mistyped-password";

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(() =>
            Accept(client, connection, CancellationToken.None));

        Assert.Equal("Token", ex.Operation);
        Assert.Single(provider.StatusBearers);
    }

    [Fact]
    public async Task ConcurrentAccepts_ForOneConnection_ShareOneTokenRequest()
    {
        var provider = new FakeProvider { HoldTokenResponses = true };
        provider.Register(SharedUsername, "password-of-tenant-a", "tenant-a");
        var client = Create(provider);
        var connection = Connection(SharedUsername, "password-of-tenant-a");

        var accepts = Enumerable.Range(0, 8)
            .Select(_ => Accept(client, connection, "tenant-a-order", CancellationToken.None))
            .ToArray();
        await provider.FirstTokenRequestStarted.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        provider.ReleaseTokenResponses();
        await Task.WhenAll(accepts).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(1, provider.TokenRequests);
        Assert.Equal(Enumerable.Repeat("tenant-a-order by tenant-a", 8), provider.Updates.ToArray());
    }

    [Fact]
    public async Task ConcurrentAccepts_ForManyConnections_NeverSwapTokens()
    {
        var provider = new FakeProvider { HoldTokenResponses = true };
        var connections = Enumerable.Range(0, 12)
            .Select(i =>
            {
                // Half of the tenants share one username with different passwords.
                var username = i % 2 == 0 ? SharedUsername : $"user-{i}";
                provider.Register(username, $"password-{i}", $"tenant-{i}");
                return (Principal: $"tenant-{i}", Connection: Connection(username, $"password-{i}"));
            })
            .ToArray();
        var client = Create(provider);

        var accepts = connections
            .SelectMany(c => Enumerable.Range(0, 3).Select(_ => Accept(client, c.Connection, $"{c.Principal}-order", CancellationToken.None)))
            .ToArray();
        await provider.FirstTokenRequestStarted.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        provider.ReleaseTokenResponses();
        await Task.WhenAll(accepts).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // Every order was changed three times, each time with a token issued to its own tenant.
        Assert.Equal(
            connections.SelectMany(c => Enumerable.Repeat($"{c.Principal}-order by {c.Principal}", 3)).Order(),
            provider.Updates.Order());
        Assert.Equal(connections.Length, provider.TokenRequests);
    }

    [Fact]
    public async Task FailedTokenRequest_ForOneConnection_DoesNotAffectAnother()
    {
        var provider = new FakeProvider();
        provider.Register(SharedUsername, "password-of-tenant-a", "tenant-a");
        var client = Create(provider);
        var tenantA = Connection(SharedUsername, "password-of-tenant-a");
        var tenantB = Connection(SharedUsername, "wrong-password");

        await Assert.ThrowsAsync<ProviderRequestException>(() =>
            Accept(client, tenantB, "tenant-b-order", CancellationToken.None));
        await Accept(client, tenantA, "tenant-a-order", CancellationToken.None);
        await Assert.ThrowsAsync<ProviderRequestException>(() =>
            Accept(client, tenantB, "tenant-b-order", CancellationToken.None));
        await Accept(client, tenantA, "tenant-a-order", CancellationToken.None);

        Assert.Equal(["tenant-a-order by tenant-a", "tenant-a-order by tenant-a"], provider.Updates.ToArray());
        // B asked the middleware both times; A's single token was reused only by A.
        Assert.Equal(3, provider.TokenRequests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task RejectedToken_OnTheStatusEndpoint_IsEvicted_SoTheNextAcceptAcquiresANewOne(HttpStatusCode rejection)
    {
        var provider = new FakeProvider();
        provider.Register(SharedUsername, "password-of-tenant-a", "tenant-a");
        var client = Create(provider);
        var connection = Connection(SharedUsername, "password-of-tenant-a");

        await Accept(client, connection, "tenant-a-order", CancellationToken.None);
        provider.RevokeIssuedTokens(rejection);

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(() =>
            Accept(client, connection, "tenant-a-order", CancellationToken.None));
        Assert.Equal(rejection, ex.StatusCode);
        Assert.Equal("AcceptOrder", ex.Operation);

        await Accept(client, connection, "tenant-a-order", CancellationToken.None);

        Assert.Equal(["tenant-a-order by tenant-a", "tenant-a-order by tenant-a"], provider.Updates.ToArray());
        Assert.Equal(2, provider.TokenRequests);
    }

    [Fact]
    public async Task OtherStatusFailures_KeepTheCachedToken()
    {
        var provider = new FakeProvider();
        provider.Register(SharedUsername, "password-of-tenant-a", "tenant-a");
        var client = Create(provider);
        var connection = Connection(SharedUsername, "password-of-tenant-a");

        await Accept(client, connection, CancellationToken.None);
        provider.NextStatusUpdateStatus = HttpStatusCode.InternalServerError;
        await Assert.ThrowsAsync<ProviderRequestException>(() =>
            Accept(client, connection, CancellationToken.None));
        await Accept(client, connection, CancellationToken.None);

        Assert.Equal(1, provider.TokenRequests);
    }

    [Fact]
    public async Task LogsAndExceptions_NeverContainSecretsOrTokens()
    {
        var logger = new CollectingLogger<YemeksepetiFoodPlatformClient>();
        var provider = new FakeProvider();
        provider.Register(SharedUsername, "password-of-tenant-a", "tenant-a");
        var client = Create(provider, logger);
        var tenantA = Connection(SharedUsername, "password-of-tenant-a");
        var exceptions = new List<Exception>();

        await Accept(client, tenantA, CancellationToken.None);
        exceptions.Add(await Assert.ThrowsAsync<ProviderRequestException>(() =>
            Accept(client, Connection(SharedUsername, "wrong-password"), CancellationToken.None)));
        provider.RevokeIssuedTokens(HttpStatusCode.Unauthorized);
        exceptions.Add(await Assert.ThrowsAsync<ProviderRequestException>(() =>
            Accept(client, tenantA, CancellationToken.None)));
        await Accept(client, tenantA, CancellationToken.None);

        var forbidden = new[] { "password-of-tenant-a", "wrong-password", SharedUsername }
            .Concat(provider.IssuedTokens)
            .ToArray();
        Assert.NotEmpty(logger.Entries);
        foreach (var value in forbidden)
        {
            Assert.All(logger.Entries, entry => Assert.DoesNotContain(value, entry.Message, StringComparison.Ordinal));
            Assert.All(exceptions, ex => Assert.DoesNotContain(value, ex.ToString(), StringComparison.Ordinal));
        }
    }

    // ── Failed and cancelled acquisitions (WAS-88 review) ───────────────────────────────────────────────────────
    // A token acquisition registers a cache entry before it asks the middleware. These tests prove that a failed or
    // cancelled acquisition does not leave that entry behind, so callers cannot grow the cache without bound.

    [Fact]
    public async Task ThousandsOfFailingCredentials_LeaveNoCacheEntries()
    {
        var provider = new FakeProvider();
        var client = Create(provider);
        const int attempts = YemeksepetiFoodPlatformClient.MaxCachedTokens + 1000;

        for (var i = 0; i < attempts; i++)
        {
            var ex = await Assert.ThrowsAsync<ProviderRequestException>(() =>
                Accept(client, Connection($"user-{i}", $"wrong-password-{i}"), CancellationToken.None));
            Assert.Equal("Token", ex.Operation);
        }

        Assert.Equal(attempts, provider.TokenRequests);
        Assert.Equal(0, client.CachedTokenCount);
    }

    [Fact]
    public async Task PreCancelledAccept_LeavesNoCacheEntry_AndMakesNoRequest()
    {
        var provider = new FakeProvider();
        provider.Register(SharedUsername, "password-of-tenant-a", "tenant-a");
        var client = Create(provider);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Accept(client, Connection(SharedUsername, "password-of-tenant-a"), cts.Token));

        Assert.Equal(0, provider.TokenRequests);
        Assert.Empty(provider.StatusBearers);
        Assert.Equal(0, client.CachedTokenCount);
    }

    [Fact]
    public async Task WaiterCancelledBehindAnInFlightRequest_DoesNotDisturbTheOwnersToken()
    {
        var provider = new FakeProvider { HoldTokenResponses = true };
        provider.Register(SharedUsername, "password-of-tenant-a", "tenant-a");
        var client = Create(provider);
        var connection = Connection(SharedUsername, "password-of-tenant-a");
        using var waiterCts = new CancellationTokenSource();

        var owner = Accept(client, connection, "tenant-a-order", CancellationToken.None);
        await provider.FirstTokenRequestStarted.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var waiter = Accept(client, connection, "tenant-a-order", waiterCts.Token);
        waiterCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);

        provider.ReleaseTokenResponses();
        await owner.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await Accept(client, connection, "tenant-a-order", CancellationToken.None);

        Assert.Equal(["tenant-a-order by tenant-a", "tenant-a-order by tenant-a"], provider.Updates.ToArray());
        Assert.Equal(1, provider.TokenRequests);
        Assert.Single(provider.StatusBearers.Distinct());
        Assert.Equal(1, client.CachedTokenCount);
    }

    [Fact]
    public async Task WaiterCancelledWhileTheOwnerFails_LeavesNoCacheEntry()
    {
        var provider = new FakeProvider { HoldTokenResponses = true };
        var client = Create(provider);
        var connection = Connection(SharedUsername, "wrong-password");
        using var waiterCts = new CancellationTokenSource();

        var owner = Accept(client, connection, CancellationToken.None);
        await provider.FirstTokenRequestStarted.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var waiter = Accept(client, connection, waiterCts.Token);
        waiterCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);

        provider.ReleaseTokenResponses();
        await Assert.ThrowsAsync<ProviderRequestException>(() => owner.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.Equal(1, provider.TokenRequests);
        Assert.Equal(0, client.CachedTokenCount);
    }

    [Fact]
    public async Task OwnerCancelledDuringItsTokenRequest_LeavesNoCacheEntry_AndAWaiterStillGetsAToken()
    {
        var provider = new FakeProvider { HoldTokenResponses = true };
        provider.Register(SharedUsername, "password-of-tenant-a", "tenant-a");
        var client = Create(provider);
        var connection = Connection(SharedUsername, "password-of-tenant-a");
        using var ownerCts = new CancellationTokenSource();

        var owner = Accept(client, connection, "tenant-a-order", ownerCts.Token);
        await provider.FirstTokenRequestStarted.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var waiter = Accept(client, connection, "tenant-a-order", CancellationToken.None);
        ownerCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owner);

        provider.ReleaseTokenResponses();
        await waiter.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(["tenant-a-order by tenant-a"], provider.Updates.ToArray());
        Assert.Equal(2, provider.TokenRequests);
        Assert.Equal(1, client.CachedTokenCount);
    }

    [Fact]
    public async Task MixedSuccessesAndFailures_StayWithinTheBound()
    {
        var provider = new FakeProvider();
        provider.Register(SharedUsername, "same-password", "shared-principal");
        var client = Create(provider);
        const int rounds = YemeksepetiFoodPlatformClient.MaxCachedTokens + 50;

        for (var i = 0; i < rounds; i++)
        {
            await Accept(client, Connection(SharedUsername, "same-password"), "shared-principal-order", CancellationToken.None);
            await Assert.ThrowsAsync<ProviderRequestException>(() =>
                Accept(client, Connection($"user-{i}", "wrong-password"), CancellationToken.None));
        }

        Assert.Equal(rounds, provider.Updates.Count);
        Assert.All(provider.Updates, update => Assert.Equal("shared-principal-order by shared-principal", update));
        Assert.Equal(2 * rounds, provider.TokenRequests);
        Assert.Equal(YemeksepetiFoodPlatformClient.MaxCachedTokens, client.CachedTokenCount);
    }

    [Fact]
    public async Task ConcurrentFailingCredentials_LeaveNoCacheEntries()
    {
        var provider = new FakeProvider { HoldTokenResponses = true };
        var client = Create(provider);
        using var cancelled = new CancellationTokenSource();

        var failing = Enumerable.Range(0, 200)
            .Select(i => Accept(client, Connection($"user-{i}", "wrong-password"), CancellationToken.None))
            .ToArray();
        var cancelling = Enumerable.Range(0, 50)
            .Select(i => Accept(client, Connection($"cancel-{i}", "wrong-password"), cancelled.Token))
            .ToArray();
        await provider.FirstTokenRequestStarted.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // Every acquisition is in flight at once: at most one entry each.
        Assert.InRange(client.CachedTokenCount, 1, failing.Length + cancelling.Length);

        cancelled.Cancel();
        provider.ReleaseTokenResponses();
        foreach (var accept in failing)
            await Assert.ThrowsAsync<ProviderRequestException>(() => accept.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        foreach (var accept in cancelling)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => accept.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.Equal(0, client.CachedTokenCount);
    }

    [Fact]
    public async Task ParallelSuccessFailureAndCancellation_OnTheSameKeys_LeaveOneTokenPerValidConnectionOnly()
    {
        const int rounds = 40;
        var provider = new FakeProvider();
        var client = Create(provider);
        var valid = new List<(string Principal, PlatformConnection Connection)>();

        for (var round = 0; round < rounds; round++)
        {
            var connections = Enumerable.Range(0, 4)
                .Select(i =>
                {
                    var principal = $"tenant-{round}-{i}";
                    var isValid = i % 2 == 0;
                    if (isValid)
                        provider.Register(SharedUsername, $"password-{round}-{i}", principal);
                    return (Principal: principal, IsValid: isValid, Connection: Connection(SharedUsername, $"password-{round}-{i}"));
                })
                .ToArray();
            valid.AddRange(connections.Where(c => c.IsValid).Select(c => (c.Principal, c.Connection)));

            var accepts = connections
                .SelectMany(c => Enumerable.Range(0, 9).Select(n => (c.Principal, c.IsValid, Cancel: n % 3 == 0, c.Connection)))
                .Select(f => (f.Principal, f.IsValid, f.Cancel, Task: Task.Run(async () =>
                {
                    using var cts = new CancellationTokenSource();
                    if (f.Cancel)
                        cts.CancelAfter(TimeSpan.FromTicks(Random.Shared.Next(0, 2000)));
                    await Accept(client, f.Connection, $"{f.Principal}-order", cts.Token);
                }, TestContext.Current.CancellationToken)))
                .ToArray();

            foreach (var f in accepts)
            {
                try
                {
                    await f.Task;
                    Assert.True(f.IsValid);
                }
                catch (OperationCanceledException) when (f.Cancel)
                {
                }
                catch (ProviderRequestException ex) when (!f.IsValid)
                {
                    Assert.Equal("Token", ex.Operation);
                }
            }
        }

        // Every status update that went through carried a token issued to the owner of the order.
        Assert.NotEmpty(provider.Updates);
        Assert.All(provider.Updates, update =>
        {
            var principal = update[(update.IndexOf(" by ", StringComparison.Ordinal) + " by ".Length)..];
            Assert.Equal($"{principal}-order by {principal}", update);
        });

        // Only the valid connections keep an entry: no failed or cancelled acquisition left one behind.
        Assert.Equal(valid.Count, client.CachedTokenCount);
        var before = provider.TokenRequests;
        var updatesBefore = provider.Updates.Count;
        foreach (var (principal, connection) in valid)
            await Accept(client, connection, $"{principal}-order", CancellationToken.None);

        Assert.Equal(before, provider.TokenRequests);
        Assert.Equal(
            valid.Select(v => $"{v.Principal}-order by {v.Principal}"),
            provider.Updates.Skip(updatesBefore));
    }

    [Fact]
    public async Task StaleRejection_DoesNotRemoveANewerReplacementToken()
    {
        var clock = new LimiterClock();
        var provider = new FakeProvider();
        provider.Register(SharedUsername, "password-of-tenant-a", "tenant-a");
        var client = Create(provider, time: clock);
        var connection = Connection(SharedUsername, "password-of-tenant-a");

        // Accept 1 sends the first token to the status endpoint and is held there.
        var (statusStarted, releaseStatus) = provider.HoldNextStatusUpdateResponse();
        var stale = Accept(client, connection, CancellationToken.None);
        await statusStarted.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var firstToken = Assert.Single(provider.StatusBearers);

        // Meanwhile the first token reaches its refresh margin and accept 2 replaces it.
        clock.Now += TimeSpan.FromMinutes(26);
        await Accept(client, connection, CancellationToken.None);
        var replacement = provider.StatusBearers.Last();
        Assert.NotEqual(firstToken, replacement);

        // The middleware now rejects the first token; the held accept 1 receives that late 401.
        provider.RevokeToken(firstToken, HttpStatusCode.Unauthorized);
        releaseStatus();
        await Assert.ThrowsAsync<ProviderRequestException>(() => stale.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        await Accept(client, connection, CancellationToken.None);

        Assert.Equal(2, provider.TokenRequests);
        Assert.Equal(replacement, provider.StatusBearers.Last());
        Assert.Equal(1, client.CachedTokenCount);
    }

    [Fact]
    public async Task OneConnectionsFailure_NeverRemovesAnotherConnectionsToken()
    {
        var provider = new FakeProvider();
        provider.Register(SharedUsername, "password-of-tenant-a", "tenant-a");
        var client = Create(provider);
        var tenantA = Connection(SharedUsername, "password-of-tenant-a");

        await Accept(client, tenantA, "tenant-a-order", CancellationToken.None);
        for (var i = 0; i < 20; i++)
        {
            await Assert.ThrowsAsync<ProviderRequestException>(() =>
                Accept(client, Connection(SharedUsername, $"wrong-password-{i}"), CancellationToken.None));
        }

        await Accept(client, tenantA, "tenant-a-order", CancellationToken.None);

        Assert.Equal(["tenant-a-order by tenant-a", "tenant-a-order by tenant-a"], provider.Updates.ToArray());
        Assert.Equal(21, provider.TokenRequests);
        Assert.Single(provider.StatusBearers.Distinct());
        Assert.Equal(1, client.CachedTokenCount);
    }

    private static Task Accept(YemeksepetiFoodPlatformClient client, PlatformConnection connection, CancellationToken ct) =>
        Accept(client, connection, YemeksepetiTestOrders.DefaultOrderToken, ct);

    private static Task Accept(YemeksepetiFoodPlatformClient client, PlatformConnection connection, string orderToken, CancellationToken ct) =>
        client.AcceptOrderAsync(connection.AsProviderContext(), YemeksepetiTestOrders.Order(BaseAddress, orderToken), preparationMinutes: 0, ct);

    private static YemeksepetiFoodPlatformClient Create(
        FakeProvider provider,
        ILogger<YemeksepetiFoodPlatformClient>? logger = null,
        TimeProvider? time = null)
    {
        var http = new HttpClient(provider) { BaseAddress = BaseAddress };
        return new YemeksepetiFoodPlatformClient(
            new SingleClientFactory(http),
            Options.Create(new YemeksepetiOptions
            {
                BaseUrl = BaseAddress.AbsoluteUri,
                TokenPath = YemeksepetiTestOrders.LoginPath
            }),
            logger ?? NullLogger<YemeksepetiFoodPlatformClient>.Instance,
            time);
    }

    // PassthroughSecrets returns the stored value as the decrypted one, so these fields hold the fake credentials.
    private static PlatformConnection Connection(string username, string password) => new()
    {
        Id = Guid.NewGuid(),
        Platform = FoodPlatform.Yemeksepeti,
        StoreId = "remote-1",
        EncryptedApiKey = username,
        EncryptedApiSecret = password,
        IsActive = true,
        SyncIntervalSeconds = 0
    };

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    /// <summary>
    /// Stands in for the middleware: a token is issued only for a registered username + password pair, and a status
    /// update succeeds only with a live token, recorded as "{order token} by {principal the token was issued to}".
    /// </summary>
    private sealed class FakeProvider : HttpMessageHandler
    {
        private const string StatusPathPrefix = "/v2/order/status/";

        private readonly ConcurrentDictionary<(string Username, string Password), string> _principals = new();
        private readonly ConcurrentDictionary<string, string> _tokens = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, HttpStatusCode> _revoked = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource _firstTokenRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseTokens = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _tokenRequests;
        private int _issued;
        private StatusHold? _statusHold;

        public bool HoldTokenResponses { get; init; }

        public HttpStatusCode? NextStatusUpdateStatus { get; set; }

        public int TokenRequests => Volatile.Read(ref _tokenRequests);

        public Task FirstTokenRequestStarted => _firstTokenRequest.Task;

        /// <summary>The bearer token of every status update, in arrival order, accepted or not.</summary>
        public ConcurrentQueue<string> StatusBearers { get; } = new();

        /// <summary>Every status update that succeeded: "{order token} by {principal}".</summary>
        public ConcurrentQueue<string> Updates { get; } = new();

        public IReadOnlyCollection<string> IssuedTokens => _tokens.Keys.ToArray();

        public void Register(string username, string password, string principal) => _principals[(username, password)] = principal;

        public void ReleaseTokenResponses() => _releaseTokens.TrySetResult();

        public void RevokeIssuedTokens(HttpStatusCode status)
        {
            foreach (var token in _tokens.Keys)
                _revoked[token] = status;
        }

        public void RevokeToken(string token, HttpStatusCode status) => _revoked[token] = status;

        /// <summary>
        /// Holds the next status update until released. The response is decided after the release, so a revocation
        /// made while it is held applies to it.
        /// </summary>
        public (Task Started, Action Release) HoldNextStatusUpdateResponse()
        {
            var hold = new StatusHold();
            Volatile.Write(ref _statusHold, hold);
            return (hold.Started.Task, () => hold.Released.TrySetResult());
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (request.Method == HttpMethod.Post && path == YemeksepetiTestOrders.LoginPath)
                return await TokenAsync(request, cancellationToken);

            if (request.Method != HttpMethod.Post || !path.StartsWith(StatusPathPrefix, StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            StatusBearers.Enqueue(request.Headers.Authorization?.Parameter ?? string.Empty);
            if (Interlocked.Exchange(ref _statusHold, null) is { } hold)
            {
                hold.Started.TrySetResult();
                await hold.Released.Task.WaitAsync(cancellationToken);
            }

            return StatusUpdate(request, path[StatusPathPrefix.Length..]);
        }

        private sealed class StatusHold
        {
            public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private async Task<HttpResponseMessage> TokenAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _tokenRequests);
            _firstTokenRequest.TrySetResult();
            if (HoldTokenResponses)
                await _releaseTokens.Task.WaitAsync(ct);

            var form = (await request.Content!.ReadAsStringAsync(ct))
                .Split('&')
                .Select(pair => pair.Split('=', 2))
                .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1]));

            if (form.GetValueOrDefault("grant_type") != "client_credentials"
                || !_principals.TryGetValue((form["username"], form["password"]), out var principal))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("""{"error":"invalid_client"}""")
                };
            }

            var token = $"bearer-{principal}-{Interlocked.Increment(ref _issued)}";
            _tokens[token] = principal;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(YemeksepetiTestOrders.LoginBody(token))
            };
        }

        private HttpResponseMessage StatusUpdate(HttpRequestMessage request, string orderToken)
        {
            var bearer = request.Headers.Authorization?.Scheme == "Bearer"
                ? request.Headers.Authorization.Parameter ?? string.Empty
                : string.Empty;

            if (NextStatusUpdateStatus is { } forced)
            {
                NextStatusUpdateStatus = null;
                return new HttpResponseMessage(forced);
            }

            if (_revoked.TryGetValue(bearer, out var rejection))
                return new HttpResponseMessage(rejection);

            if (!_tokens.TryGetValue(bearer, out var principal))
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);

            Updates.Enqueue($"{orderToken} by {principal}");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(YemeksepetiTestOrders.StatusChangedBody) };
        }
    }
}
