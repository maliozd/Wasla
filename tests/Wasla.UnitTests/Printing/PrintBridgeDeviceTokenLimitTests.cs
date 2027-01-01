using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Entities.Central;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Security;
using Wasla.Infrastructure.Security.RateLimiting;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Auth;
using Wasla.Web.Realtime;

namespace Wasla.UnitTests.Printing;

/// <summary>
/// WAS-299: failed Print Bridge device tokens are limited per client network, in Wasla.Web and Wasla.Api alike, and a
/// registered device on the same network is never refused for them. Both hosts run their real pipeline over one SQLite
/// CentralDb whose commands are counted; the client is a trusted proxy, so a test chooses the client network. Tokens are
/// generated per test and the addresses are documentation ranges.
/// </summary>
public sealed class PrintBridgeDeviceTokenLimitTests : IAsyncLifetime
{
    private const int FailureLimit = 3;
    private const string Restaurant = "198.51.100.10";
    private const string OtherNetwork = "198.51.100.11";
    private const string JobsPath = "/api/print-bridge/jobs/pending";

    private readonly TenantSessionStorage _storage = new();
    private readonly SqlCommandCounter _commands = new();
    private TenantSessionWebHost _web = null!;
    private TenantSessionApiHost? _api;
    private Uri _address = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_api is not null)
            await _api.DisposeAsync();
        if (_web is not null)
            await _web.DisposeAsync();
        _storage.Dispose();
    }

    private async Task StartAsync(string host)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["AuthenticationRateLimiting:PrintBridgeDevice:FailureLimit"] = "3"
        }.TrustingLoopbackProxy();
        _web = await TenantSessionWebHost.StartAsync(_storage.Keys, configuration, CountCommands, storage: _storage);
        if (host == "api")
            _api = await TenantSessionApiHost.StartAsync(_web, _storage.Keys, configuration, CountCommands);
        _address = _api?.BaseAddress ?? _web.BaseAddress;
    }

    private IReadOnlyList<string> Logs => _api?.Logs.Entries ?? _web.Logs.Entries;

    // --- The issue's list, on both hosts ------------------------------------------------------------------------------

    [Theory]
    [InlineData("web")]
    [InlineData("api")]
    public async Task WrongTokens_ReachTheLimitOfTheirNetwork_AndOnlyTheyAreRefused(string host)
    {
        await StartAsync(host);
        // Never seen by this process: as after a restart, which clears everything a process remembers.
        var kitchen = AddDevice();
        var bar = AddDevice();
        var wrong = PrintBridgeTokenHasher.GenerateRawToken();

        for (var i = 0; i < FailureLimit; i++)
            await AssertRefusedAsync(await SendAsync(wrong, Restaurant), HttpStatusCode.Unauthorized, "device_auth_invalid");

        _commands.Reset();
        for (var i = 0; i < 4; i++)
        {
            var limited = await SendAsync(i % 2 == 0 ? wrong : PrintBridgeTokenHasher.GenerateRawToken(), Restaurant);
            Assert.InRange(RateLimitTestConfig.RetryAfterSeconds(limited), 1, 300);
            Assert.Equal("""{"error":"too_many_requests"}""", await limited.Content.ReadAsStringAsync(Ct));
        }

        Assert.Empty(_commands.Commands);

        // The restaurant's own devices share the address and go on, again and again.
        for (var i = 0; i < 2 * FailureLimit; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(kitchen.Token, Restaurant)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(bar.Token, Restaurant)).StatusCode);
        }

        // Another network has its own allowance.
        await AssertRefusedAsync(await SendAsync(wrong, OtherNetwork), HttpStatusCode.Unauthorized, "device_auth_invalid");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(kitchen.Token, OtherNetwork)).StatusCode);
    }

    [Theory]
    [InlineData("web")]
    [InlineData("api")]
    public async Task RequestsWithoutAToken_CountToo_AndReadNothing(string host)
    {
        await StartAsync(host);
        _commands.Reset();

        for (var i = 0; i < FailureLimit; i++)
            await AssertRefusedAsync(await SendAsync(null, Restaurant), HttpStatusCode.Unauthorized, "print_bridge_token_required");

        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(null, Restaurant)).StatusCode);
        Assert.Empty(_commands.Commands);
    }

    [Theory]
    [InlineData("web")]
    [InlineData("api")]
    public async Task ARemovedDevice_IsRefusedAtItsNextRequest_AndDoesNotLockOutTheOthers(string host)
    {
        await StartAsync(host);
        var removed = AddDevice();
        var kitchen = AddDevice();
        await UseUpTheLimitAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(removed.Token, Restaurant)).StatusCode);

        await ManageAsync(devices => devices.RemoveDeviceAsync(_storage.AlphaId, removed.Id, Ct));

        await AssertRefusedAsync(await SendAsync(removed.Token, Restaurant), HttpStatusCode.Unauthorized, "device_auth_invalid");
        // It keeps polling: from now on its token is an unknown one.
        for (var i = 0; i < 2 * FailureLimit; i++)
            Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(removed.Token, Restaurant)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(kitchen.Token, Restaurant)).StatusCode);
    }

    [Theory]
    [InlineData("web")]
    [InlineData("api")]
    public async Task ADisabledDevice_KeepsItsAnswer_UsesNoFailure_AndWorksAgainAtOnce(string host)
    {
        await StartAsync(host);
        var device = AddDevice();
        await ManageAsync(devices => devices.SetDeviceActiveAsync(_storage.AlphaId, device.Id, false, Ct));

        for (var i = 0; i < 2 * FailureLimit; i++)
            await AssertRefusedAsync(await SendAsync(device.Token, Restaurant), HttpStatusCode.Forbidden, "device_disabled");
        await UseUpTheLimitAsync();
        await AssertRefusedAsync(await SendAsync(device.Token, Restaurant), HttpStatusCode.Forbidden, "device_disabled");

        await ManageAsync(devices => devices.SetDeviceActiveAsync(_storage.AlphaId, device.Id, true, Ct));

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(device.Token, Restaurant)).StatusCode);
    }

    [Theory]
    [InlineData("web")]
    [InlineData("api")]
    public async Task AFlood_LeavesOneWarningForTheWrongTokenAndOneForTheLimit_WithoutTheToken(string host)
    {
        await StartAsync(host);
        var device = AddDevice();
        var wrong = PrintBridgeTokenHasher.GenerateRawToken();

        for (var i = 0; i < FailureLimit + 10; i++)
            await SendAsync(wrong, Restaurant);
        await SendAsync(device.Token, Restaurant);

        var warnings = Logs.Where(entry => entry.StartsWith("Warning ", StringComparison.Ordinal)).ToList();
        var refused = Assert.Single(warnings, entry => entry.Contains("Print Bridge", StringComparison.Ordinal));
        Assert.Contains("FailureCode=InvalidToken", refused, StringComparison.Ordinal);
        var limit = Assert.Single(warnings, entry => entry.StartsWith($"Warning {AuthenticationRateLimiting.LoggerCategory}:", StringComparison.Ordinal));
        Assert.Contains($"Policy={AuthenticationRateLimitPolicies.PrintBridgeDevice}", limit, StringComparison.Ordinal);
        Assert.Equal(9, Logs.Count(entry => entry.StartsWith($"Debug {AuthenticationRateLimiting.LoggerCategory}:", StringComparison.Ordinal)));
        foreach (var secret in new[] { wrong, PrintBridgeTokenHasher.HashToken(wrong), device.Token, PrintBridgeTokenHasher.HashToken(device.Token) })
            Assert.DoesNotContain(Logs, entry => entry.Contains(secret, StringComparison.Ordinal) || entry.Contains(secret[..10], StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, entry => entry.Contains(Restaurant, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheDeviceHub_SharesTheLimitOfTheDeviceApi()
    {
        await StartAsync("web");
        await UseUpTheLimitAsync();
        const string negotiate = $"{PrintBridgeHub.Path}/negotiate?negotiateVersion=1";

        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(PrintBridgeTokenHasher.GenerateRawToken(), Restaurant, HttpMethod.Post, negotiate)).StatusCode);
        // A registered device passes the check; without the internal listener this host offers no hub behind it.
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(AddDevice().Token, OtherNetwork, HttpMethod.Post, negotiate)).StatusCode);
    }

    // --- Time, restarts and failures, on the shared check itself ------------------------------------------------------

    [Fact]
    public async Task WhenTheWindowEnds_ANewDeviceIsFound_EvenIfAFloodUsesUpTheNextWindowFirst()
    {
        using var check = new Check(_storage.Central);
        for (var i = 0; i < FailureLimit; i++)
            Assert.Equal(PrintBridgeAuthFailureCode.InvalidToken, (await check.SendAsync("wrong"))?.FailureCode);

        // Set up after the devices were read: unknown to this process until the window ends.
        var device = AddDevice();
        Assert.Null(await check.SendAsync(device.Token));

        check.Clock.Advance(TimeSpan.FromMinutes(5));
        for (var i = 0; i < FailureLimit; i++)
            Assert.NotNull(await check.SendAsync("wrong"));
        Assert.Null(await check.SendAsync("wrong"));

        Assert.True((await check.SendAsync(device.Token))!.Succeeded);
    }

    [Fact]
    public async Task TheRegisteredDevices_AreReadAtMostTwicePerWindow_ForAllNetworksTogether()
    {
        using var check = new Check(_storage.Central);

        for (var i = 1; i <= 20; i++)
            await check.SendAsync("wrong", $"203.0.113.{i}");
        Assert.Equal(1, check.DeviceListReads);

        check.Clock.Advance(TimeSpan.FromMinutes(2.5));
        for (var i = 21; i <= 40; i++)
            await check.SendAsync("wrong", $"203.0.113.{i}");
        Assert.Equal(2, check.DeviceListReads);
    }

    [Fact]
    public async Task AnUnavailableCentralDb_UsesNoFailures()
    {
        using var check = new Check(_storage.Central);
        var device = AddDevice();
        check.Failing = true;
        for (var i = 0; i < 3 * FailureLimit; i++)
            await Assert.ThrowsAsync<InvalidOperationException>(() => check.SendAsync(device.Token));

        check.Failing = false;

        Assert.True((await check.SendAsync(device.Token))!.Succeeded);
    }

    [Fact]
    public async Task AnotherMachineWithACopiedToken_DoesNotMakeTheRealDeviceUnknown()
    {
        using var check = new Check(_storage.Central);
        var device = AddDevice();
        Assert.True((await check.SendAsync(device.Token, installationId: device.InstallationId))!.Succeeded);
        for (var i = 0; i < FailureLimit; i++)
            await check.SendAsync("wrong");

        for (var i = 0; i < 2 * FailureLimit; i++)
            Assert.Equal(PrintBridgeAuthFailureCode.InstallationIdMismatch, (await check.SendAsync(device.Token, installationId: Guid.NewGuid()))?.FailureCode);

        Assert.True((await check.SendAsync(device.Token, installationId: device.InstallationId))!.Succeeded);
    }

    [Fact]
    public async Task ConcurrentWrongTokens_GetNoMoreChecksThanTheLimit()
    {
        using var check = new Check(_storage.Central);

        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() => check.SendAsync($"wrong-{i}"), Ct)));

        Assert.Equal(FailureLimit, results.Count(result => result is not null));
        Assert.Equal(FailureLimit, check.Checks);
    }

    // --- Helpers ------------------------------------------------------------------------------------------------------

    private void CountCommands(IServiceCollection services)
    {
        services.RemoveAll<DbContextOptions<CentralDbContext>>();
        services.RemoveAll<CentralDbContext>();
        services.AddDbContext<CentralDbContext>(options => options.UseSqlite(_storage.Central.ConnectionString).AddInterceptors(_commands));
        // Debug too, so that the log tests see everything a process could write.
        services.Configure<LoggerFilterOptions>(options => options.MinLevel = LogLevel.Debug);
    }

    private async Task UseUpTheLimitAsync()
    {
        for (var i = 0; i < FailureLimit; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(PrintBridgeTokenHasher.GenerateRawToken(), Restaurant)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(PrintBridgeTokenHasher.GenerateRawToken(), Restaurant)).StatusCode);
    }

    private (Guid Id, string Token, Guid InstallationId) AddDevice()
    {
        var token = PrintBridgeTokenHasher.GenerateRawToken();
        var device = new PrintBridgeDevice
        {
            TenantId = _storage.AlphaId,
            Name = "Kitchen printer",
            TokenHash = PrintBridgeTokenHasher.HashToken(token),
            IsActive = true,
            InstallationId = Guid.NewGuid()
        };
        using var central = _storage.Central.CreateContext();
        central.PrintBridgeDevices.Add(device);
        central.SaveChanges();
        return (device.Id, token, device.InstallationId.Value);
    }

    /// <summary>What an operator does in the panel, through the same service.</summary>
    private async Task ManageAsync(Func<IPrintBridgeDeviceManagementService, Task> change)
    {
        using var scope = _web.Services.CreateScope();
        await change(scope.ServiceProvider.GetRequiredService<IPrintBridgeDeviceManagementService>());
    }

    private async Task<HttpResponseMessage> SendAsync(string? token, string network, HttpMethod? method = null, string path = JobsPath)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, new Uri(_address, path));
        request.Headers.Host = TenantSessionWebHost.AlphaHost;
        request.Headers.Add("X-Forwarded-For", network);
        if (token is not null)
            request.Headers.Add("X-PrintBridge-Token", token);
        return await http.SendAsync(request, Ct);
    }

    private static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, Assert.Single(response.Headers.GetValues("X-PrintBridge-Error-Code")));
        Assert.Contains($"\"error\":\"{code}\"", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    /// <summary>One process's <see cref="PrintBridgeDeviceAttempts"/> with a manual clock over the real authentication service.</summary>
    private sealed class Check : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly SqlCommandCounter _commands = new();
        private readonly PrintBridgeDeviceAttempts _attempts;
        private int _checks;

        public Check(CentralTestDatabase central)
        {
            var options = Options.Create(new AuthenticationRateLimitOptions
            {
                PrintBridgeDevice = new CredentialAttemptRule { PermitLimit = 600, FailureLimit = FailureLimit, Window = TimeSpan.FromMinutes(5) }
            });
            _services = new ServiceCollection()
                .AddLogging()
                .AddMemoryCache()
                .AddDbContext<CentralDbContext>(builder => builder.UseSqlite(central.ConnectionString).AddInterceptors(_commands))
                .BuildServiceProvider();
            _attempts = new PrintBridgeDeviceAttempts(
                new CredentialAttemptLimiter(options, Clock),
                _services.GetRequiredService<IMemoryCache>(),
                Clock,
                _services.GetRequiredService<ILogger<PrintBridgeDeviceAttempts>>());
        }

        public ManualClock Clock { get; } = new(new DateTimeOffset(2027, 1, 1, 8, 0, 0, TimeSpan.Zero));

        public bool Failing { get; set; }

        /// <summary>Tokens looked up in CentralDb.</summary>
        public int Checks => Volatile.Read(ref _checks);

        /// <summary>Reads of every device's token hash: the only device query without a filter.</summary>
        public int DeviceListReads => _commands.Commands.Count(sql =>
            sql.Contains("PrintBridgeDevices", StringComparison.Ordinal) && !sql.Contains("WHERE", StringComparison.Ordinal));

        public async Task<PrintBridgeAuthResult?> SendAsync(string token, string network = Restaurant, Guid? installationId = null)
        {
            await using var scope = _services.CreateAsyncScope();
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            context.Connection.RemoteIpAddress = IPAddress.Parse(network);
            var auth = new PrintBridgeAuthService(
                scope.ServiceProvider.GetRequiredService<CentralDbContext>(),
                scope.ServiceProvider.GetRequiredService<ILogger<PrintBridgeAuthService>>());
            return await _attempts.AuthenticateAsync(
                context, token, new PrintBridgeClientInfo(null, null, null, network, installationId), new Counted(auth, this));
        }

        public void Dispose() => _services.Dispose();

        private sealed class Counted(IPrintBridgeAuthService inner, Check check) : IPrintBridgeAuthService
        {
            public Task<PrintBridgeAuthContext?> AuthenticateAsync(string rawToken, PrintBridgeClientInfo clientInfo, CancellationToken ct) =>
                throw new NotSupportedException();

            public Task<PrintBridgeAuthResult> AuthenticateDetailedAsync(string rawToken, PrintBridgeClientInfo clientInfo, CancellationToken ct)
            {
                Interlocked.Increment(ref check._checks);
                return check.Failing
                    ? throw new InvalidOperationException("CentralDb is unavailable (test).")
                    : inner.AuthenticateDetailedAsync(rawToken, clientInfo, ct);
            }

            public Task<PrintBridgeAuthResult> CheckAsync(string rawToken, Guid? installationId, CancellationToken ct) =>
                throw new NotSupportedException();
        }
    }
}
