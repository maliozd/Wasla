using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// Wasla's own check of its public Yemeksepeti webhook address (WAS-344), registered as Wasla.Web registers it, over real
/// HTTP against a local server: what one check sends, which answers count, what is logged, and that nothing is requested in
/// Mock mode or without an address.
/// </summary>
public sealed class YemeksepetiWebhookMonitorTests : IAsyncLifetime
{
    private LoopbackProviderOrigin _server = null!;
    private readonly CapturingLoggerProvider _logs = new();
    private readonly SteppedTime _time = new(new DateTimeOffset(2026, 12, 26, 11, 0, 0, TimeSpan.Zero));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _server = await LoopbackProviderOrigin.StartAsync();
        _server.Fail = _ => (204, string.Empty);
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    [Fact]
    public async Task ACheck_IsOneBareGet_OfTheReadyPath()
    {
        await using var services = Services();

        var check = await CheckAsync(services);

        Assert.Equal(new YemeksepetiWebhookCheck(_time.GetUtcNow().UtcDateTime, 0), check);
        Assert.Same(check, services.GetRequiredService<YemeksepetiWebhookCheckState>().Latest);
        var request = Assert.Single(_server.Requests);
        Assert.Equal("GET", request.Method);
        Assert.Equal("/webhooks/yemeksepeti/ready", request.Path);
        Assert.Empty(request.Body);
        // No secret, no cookie and nothing about a restaurant or the user: only what HTTP needs and a plain client name.
        Assert.Equal(["Host", "User-Agent"], request.Headers.Keys.Where(k => k != "traceparent").Order(StringComparer.Ordinal));
        Assert.Equal("Wasla-Webhook-Check", request.Headers["User-Agent"]);
        // A check that works leaves no line in the log.
        Assert.Empty(_logs.Entries);
    }

    /// <summary>
    /// Only the receiver's own 204 counts. Nginx answers the base address with 200 and unknown paths with 404, and 502
    /// while Wasla.Api is stopped; a receiver that is off answers 404.
    /// </summary>
    [Theory]
    [InlineData(200)]
    [InlineData(401)]
    [InlineData(404)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    public async Task AnyOtherAnswer_IsAFailedCheck(int status)
    {
        _server.Fail = _ => (status, "OK");
        await using var services = Services();

        Assert.Equal(new YemeksepetiWebhookCheck(null, 1), await CheckAsync(services));
    }

    [Fact]
    public async Task ARedirect_IsAFailedCheck_AndIsNotFollowed()
    {
        await using var elsewhere = await LoopbackProviderOrigin.StartAsync();
        elsewhere.Fail = _ => (204, string.Empty);
        _server.Redirect = _ => (302, new Uri(elsewhere.BaseAddress, "/webhooks/yemeksepeti/ready"));
        await using var services = Services();

        Assert.Equal(1, (await CheckAsync(services)).ConsecutiveFailures);

        Assert.Single(_server.Requests);
        Assert.Empty(elsewhere.Requests);
    }

    [Fact]
    public async Task ARefusedConnection_AndAnAnswerThatNeverComes_AreFailedChecks()
    {
        await using (var closed = Services(baseUrl: $"http://127.0.0.1:{ClosedPort()}/webhooks/yemeksepeti"))
            Assert.Equal(1, (await CheckAsync(closed)).ConsecutiveFailures);

        Assert.Equal(TimeSpan.FromSeconds(5), YemeksepetiOrderIntakeRules.CheckTimeout);
        _server.HoldUntil(2);
        await using var silent = Services(services => services
            .AddHttpClient(YemeksepetiWebhookMonitor.HttpClientName, client =>
            {
                Assert.Equal(YemeksepetiOrderIntakeRules.CheckTimeout, client.Timeout);
                client.Timeout = TimeSpan.FromMilliseconds(300);
            }));
        Assert.Equal(1, (await CheckAsync(silent)).ConsecutiveFailures);
    }

    /// <summary>
    /// The address stops working and works again, as the Live Screen sees it: one failed check changes nothing, the second
    /// is an issue, the first good one clears it. The log says so once each way, without any response content.
    /// </summary>
    [Fact]
    public async Task TheAddressStopsAndWorksAgain_ChangingTheStateAtTheSecondFailure_WithOneLogLineEachWay()
    {
        await using var services = Services();
        var works = new List<bool>();
        async Task StepAsync(int status)
        {
            _server.Fail = _ => (status, "synthetic-response-content");
            _time.Advance(YemeksepetiOrderIntakeRules.CheckInterval);
            works.Add(YemeksepetiOrderIntakeRules.AddressWorks(await CheckAsync(services), _time.GetUtcNow().UtcDateTime));
        }

        foreach (var status in new[] { 204, 502, 204, 502, 502, 502, 502, 204, 204 })
            await StepAsync(status);

        Assert.Equal([true, true, true, true, false, false, false, true, true], works);
        Assert.Collection(
            _logs.Entries,
            line => Assert.Matches("^Error .*does not answer as expected.*Failure=status 502", line),
            line => Assert.Matches("^Information .*answers again.*FailedChecks=4", line));
        Assert.DoesNotContain(_logs.Entries, line => line.Contains("synthetic-response-content", StringComparison.Ordinal));
    }

    /// <summary>After a start the first good answer must not be a minute away, but a long outage is not hammered.</summary>
    [Fact]
    public void TheNextCheck_IsAMinuteAway_AndSoonerOnlyRightAfterAStart()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), YemeksepetiOrderIntakeRules.CheckInterval);
        Assert.Equal(TimeSpan.FromSeconds(10), YemeksepetiWebhookMonitor.DelayAfter(new YemeksepetiWebhookCheck(null, 1)));
        Assert.Equal(TimeSpan.FromSeconds(10), YemeksepetiWebhookMonitor.DelayAfter(new YemeksepetiWebhookCheck(null, 11)));
        Assert.Equal(TimeSpan.FromMinutes(1), YemeksepetiWebhookMonitor.DelayAfter(new YemeksepetiWebhookCheck(null, 12)));
        Assert.Equal(TimeSpan.FromMinutes(1), YemeksepetiWebhookMonitor.DelayAfter(new YemeksepetiWebhookCheck(DateTime.UtcNow, 0)));
        Assert.Equal(TimeSpan.FromMinutes(1), YemeksepetiWebhookMonitor.DelayAfter(new YemeksepetiWebhookCheck(DateTime.UtcNow, 3)));
    }

    /// <summary>The hosted service checks as soon as Web starts and stops with it.</summary>
    [Fact]
    public async Task TheService_ChecksAtTheStart_AndStopsWithTheHost()
    {
        await using var services = Services();
        var monitor = Assert.Single(services.GetServices<IHostedService>().OfType<YemeksepetiWebhookMonitor>());

        await monitor.StartAsync(Ct);
        await WaitForAsync(() => services.GetRequiredService<YemeksepetiWebhookCheckState>().Latest is not null);
        await monitor.StopAsync(Ct);

        Assert.Single(_server.Requests);
        Assert.True(monitor.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData("Mock", true, false)]
    [InlineData("Real", false, true)]
    public async Task InMockModeOrWithoutAnAddress_NothingIsRequested_AndThereIsNoResult(string mode, bool withAddress, bool warns)
    {
        await using var services = Services(mode: mode, baseUrl: withAddress ? null : string.Empty);
        var monitor = Assert.Single(services.GetServices<IHostedService>().OfType<YemeksepetiWebhookMonitor>());

        await monitor.StartAsync(Ct);
        await monitor.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Empty(_server.Requests);
        Assert.Null(services.GetRequiredService<YemeksepetiWebhookCheckState>().Latest);
        if (warns)
            Assert.Contains("YemeksepetiDirect:PublicBaseUrl is not set", Assert.Single(_logs.Entries), StringComparison.Ordinal);
        else
            Assert.Empty(_logs.Entries);
    }

    [Theory]
    [InlineData("https://api.wasla.tr/webhooks/yemeksepeti", "https://api.wasla.tr/webhooks/yemeksepeti/ready")]
    [InlineData(" https://api.wasla.tr/webhooks/yemeksepeti/ ", "https://api.wasla.tr/webhooks/yemeksepeti/ready")]
    [InlineData("http://127.0.0.1:5201/webhooks/yemeksepeti", "http://127.0.0.1:5201/webhooks/yemeksepeti/ready")]
    [InlineData("http://api.wasla.tr/webhooks/yemeksepeti", null)]
    [InlineData("https://user:password@api.wasla.tr/webhooks/yemeksepeti", null)]
    [InlineData("https://api.wasla.tr/webhooks/yemeksepeti?key=value", null)]
    [InlineData("https://api.wasla.tr/webhooks/yemeksepeti#part", null)]
    [InlineData("api.wasla.tr/webhooks/yemeksepeti", null)]
    public async Task OnlyAPlainHttpsAddressIsAccepted(string configured, string? checkAddress)
    {
        await using var services = Services(baseUrl: configured);
        var options = services.GetRequiredService<IOptions<YemeksepetiWebhookCheckOptions>>();

        if (checkAddress is null)
        {
            var failure = Assert.Throws<OptionsValidationException>(() => options.Value);
            Assert.Contains("YemeksepetiDirect:PublicBaseUrl must be an https address", failure.Message, StringComparison.Ordinal);
            // The value is not repeated: a mistyped one may hold a password.
            Assert.DoesNotContain("password", failure.Message, StringComparison.Ordinal);
            return;
        }

        Assert.True(options.Value.TryGetCheckAddress(out var address));
        Assert.Equal(checkAddress, address.AbsoluteUri);
    }

    /// <summary>Production checks Wasla's own address, and only Wasla.Web does.</summary>
    [Fact]
    public void ProductionSettings_NameWaslasOwnAddress()
    {
        var production = new ConfigurationBuilder()
            .AddJsonFile(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "appsettings.Production.json"))
            .Build();
        Assert.Equal("https://api.wasla.tr/webhooks/yemeksepeti", production["YemeksepetiDirect:PublicBaseUrl"]);

        var registration = $".{nameof(YemeksepetiWebhookCheckServiceCollectionExtensions.AddYemeksepetiWebhookCheck)}(";
        Assert.Contains(registration, File.ReadAllText(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Program.cs")), StringComparison.Ordinal);
        foreach (var other in new[] { "Wasla.Api", "Wasla.Worker" })
            Assert.DoesNotContain(registration, File.ReadAllText(TenantOperationsRulesTests.RepoFile("src", other, "Program.cs")), StringComparison.Ordinal);
    }

    // Helpers --------------------------------------------------------------------------------------------------------

    /// <param name="baseUrl">The configured address; null for the local server's.</param>
    private ServiceProvider Services(Action<IServiceCollection>? configure = null, string mode = "Real", string? baseUrl = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Platforms:ProviderMode"] = mode,
                ["YemeksepetiDirect:PublicBaseUrl"] = baseUrl ?? new Uri(_server.BaseAddress, "/webhooks/yemeksepeti").AbsoluteUri
            })
            .Build();
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<TimeProvider>(_time)
            .AddSingleton<YemeksepetiWebhookCheckState>()
            .AddLogging(logging => logging.AddProvider(_logs).SetMinimumLevel(LogLevel.Information));
        services.AddYemeksepetiWebhookCheck(configuration);
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static async Task<YemeksepetiWebhookCheck> CheckAsync(ServiceProvider services)
    {
        Assert.True(services.GetRequiredService<IOptions<YemeksepetiWebhookCheckOptions>>().Value.TryGetCheckAddress(out var address));
        return await services.GetServices<IHostedService>().OfType<YemeksepetiWebhookMonitor>().Single().CheckAsync(address, Ct);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met within 20 seconds.");
            await Task.Delay(20, Ct);
        }
    }

    /// <summary>A port nothing listens on: bound once to learn a free one, then released.</summary>
    private static int ClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>A clock the test moves; timers run on real time.</summary>
    private sealed class SteppedTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
