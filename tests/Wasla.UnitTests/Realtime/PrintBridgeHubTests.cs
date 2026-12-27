using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Security;
using Wasla.UnitTests.Auth;
using Wasla.Web.Middleware;
using Wasla.Web.Realtime;

namespace Wasla.UnitTests.Realtime;

/// <summary>
/// WAS-364 against the real Web pipeline (<see cref="TenantSessionWebHost"/>: host resolution, the Print Bridge token
/// check, <c>AddWaslaRealtime</c>/<c>MapWaslaRealtime</c> as in Program.cs, the real device API) and a real SignalR client
/// over WebSockets: who is admitted, who hears about a receipt, what the message says, and when an open connection ends.
/// <para>
/// What this does not prove: the databases are SQLite, which serializes writers, so nothing here shows SQL Server's
/// locking or a race between a revocation and a check. Server and client share one process and one machine: no Nginx, TLS,
/// proxy timeout or lost network is involved. The client is a test client, not Print Bridge, and nothing is printed.
/// </para>
/// </summary>
public sealed class PrintBridgeHubTests
{
    private const string Secret = "test-only-device-hub-secret-0123456789abcdef";
    private const string Record = "\u001e";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- Who hears about a receipt -------------------------------------------------------------------------------------

    [Fact]
    public async Task ANewReceipt_IsAnnouncedToEveryDeviceOfItsRestaurant_AndToNoOther()
    {
        await using var host = await StartAsync();
        await using var kitchen = await DeviceClient.ConnectAsync(host, AddDevice(host, host.AlphaId));
        await using var bar = await DeviceClient.ConnectAsync(host, AddDevice(host, host.AlphaId));
        await using var beta = await DeviceClient.ConnectAsync(host, AddDevice(host, host.BetaId), TenantSessionWebHost.BetaHost);
        var print = Print(host);

        Assert.True(await print.Receipts.TryCreateReceiptJobAsync(host.AlphaId, PrintServices.SeedOrder(host.Tenants, host.AlphaId), 1, "Alpha", Ct));
        await kitchen.WaitForNoticesAsync(1);
        await bar.WaitForNoticesAsync(1);

        // Beta's own receipt comes second. Messages arrive in order, so one notice in all means alpha's never reached it.
        Assert.True(await print.Receipts.TryCreateReceiptJobAsync(host.BetaId, PrintServices.SeedOrder(host.Tenants, host.BetaId), 1, "Beta", Ct));
        await beta.WaitForNoticesAsync(1);
        await SettleAsync(host, host.AlphaId, kitchen, bar);
        Assert.Equal((1, 1, 1), (kitchen.Notices, bar.Notices, beta.Notices));
    }

    /// <summary>The group comes from the token alone: neither the host nor anything in the URL can point it elsewhere.</summary>
    [Fact]
    public async Task ADeviceOnAnotherRestaurantsHost_StillHearsOnlyItsOwnRestaurant()
    {
        await using var host = await StartAsync();
        await using var device = await DeviceClient.ConnectAsync(
            host, AddDevice(host, host.AlphaId), TenantSessionWebHost.BetaHost, query: $"?tenantId={host.BetaId}&group={PrintBridgeHub.Group(host.BetaId)}");
        var print = Print(host);

        await print.Receipts.TryCreateReceiptJobAsync(host.BetaId, PrintServices.SeedOrder(host.Tenants, host.BetaId), 1, "Beta", Ct);
        await print.Receipts.TryCreateReceiptJobAsync(host.AlphaId, PrintServices.SeedOrder(host.Tenants, host.AlphaId), 1, "Alpha", Ct);

        await device.WaitForNoticesAsync(1);
        await SettleAsync(host, host.AlphaId, device);
        Assert.Equal(1, device.Notices);
    }

    [Fact]
    public async Task AReprint_IsAnnounced_AndStatusReportsAreNot()
    {
        await using var host = await StartAsync();
        await using var device = await DeviceClient.ConnectAsync(host, AddDevice(host, host.AlphaId));
        var print = Print(host);
        var orderId = PrintServices.SeedOrder(host.Tenants, host.AlphaId);

        await print.Receipts.TryCreateReceiptJobAsync(host.AlphaId, orderId, 1, "Alpha", Ct);
        var first = Assert.Single(await print.ReadJobsAsync(host.AlphaId, orderId)).Id;
        await print.Bridge.TryMarkPrintingAsync(host.AlphaId, first, "Kitchen", null, Ct);
        await print.Bridge.TryMarkPrintedAsync(host.AlphaId, first, Ct);
        await SettleAsync(host, host.AlphaId, device);
        Assert.Equal(1, device.Notices);

        Assert.True((await print.History.CreateReprintAsync(host.AlphaId, first, "Alpha", Ct)).Success);
        await device.WaitForNoticesAsync(2);
    }

    [Fact]
    public async Task AReceiptThatWasNotCreated_IsNotAnnounced()
    {
        await using var host = await StartAsync();
        await using var device = await DeviceClient.ConnectAsync(host, AddDevice(host, host.AlphaId));
        var print = Print(host);
        var orderId = PrintServices.SeedOrder(host.Tenants, host.AlphaId);
        await print.Receipts.TryCreateReceiptJobAsync(host.AlphaId, orderId, 1, "Alpha", Ct);
        await device.WaitForNoticesAsync(1);

        // Duplicates of a waiting receipt, a reprint of it, and an order that does not exist.
        Assert.False(await print.Receipts.TryCreateReceiptJobAsync(host.AlphaId, orderId, 1, "Alpha", Ct));
        Assert.False(await print.Receipts.TryCreateAutomaticFirstReceiptJobAsync(host.AlphaId, orderId, 1, "Alpha", Ct));
        Assert.False(await print.Receipts.TryCreateReceiptJobAsync(host.AlphaId, Guid.NewGuid(), 1, "Alpha", Ct));
        var waiting = Assert.Single(await print.ReadJobsAsync(host.AlphaId, orderId));
        Assert.False((await print.History.CreateReprintAsync(host.AlphaId, waiting.Id, "Alpha", Ct)).Success);

        // Rolled back after the job row was inserted: settling the order's pending first receipt fails in the same transaction.
        var rolledBack = PrintServices.SeedOrder(host.Tenants, host.AlphaId, "ORDER-2");
        host.Tenants.Execute(host.AlphaId, "UPDATE \"Orders\" SET \"FirstReceiptDue\" = 1 WHERE \"ExternalOrderId\" = 'ORDER-2'");
        host.Tenants.Execute(host.AlphaId, "CREATE TRIGGER fail_settle BEFORE UPDATE ON \"Orders\" BEGIN SELECT RAISE(ABORT, 'test'); END");
        await Assert.ThrowsAnyAsync<Exception>(() => print.Receipts.TryCreateAutomaticFirstReceiptJobAsync(host.AlphaId, rolledBack, 1, "Alpha", Ct));
        Assert.Empty(await print.ReadJobsAsync(host.AlphaId, rolledBack));

        await SettleAsync(host, host.AlphaId, device);
        Assert.Equal(1, device.Notices);
    }

    [Fact]
    public async Task AReceiptCreatedByTheWorker_ReachesTheDevices_ThroughTheLoopbackListener()
    {
        var channel = Channel();
        await using var host = await TenantSessionWebHost.StartAsync(configuration: channel);
        await using var device = await DeviceClient.ConnectAsync(host, AddDevice(host, host.AlphaId));
        await using var worker = new ServiceCollection().AddLogging().AddSingleton(TimeProvider.System)
            .AddWaslaWebTenantChangeNotifier(new ConfigurationBuilder().AddInMemoryCollection(channel).Build(), InternalTenantChangeChannelTests.ProductionEnvironment)
            .BuildServiceProvider();
        var print = new PrintServices(host.Tenants, worker.GetRequiredService<ITenantChangeNotifier>());

        Assert.True(await print.Receipts.TryCreateAutomaticFirstReceiptJobAsync(
            host.AlphaId, PrintServices.SeedOrder(host.Tenants, host.AlphaId), 1, "Alpha", Ct));

        await device.WaitForNoticesAsync(1);
    }

    [Fact]
    public async Task AFailedDeviceSend_ChangesNeitherTheReceiptNorTheScreensNotification()
    {
        await using var host = await StartAsync(configureServices: services =>
        {
            services.RemoveAll<IHubContext<PrintBridgeHub>>();
            services.AddSingleton<IHubContext<PrintBridgeHub>, BrokenDeviceHub>();
        });
        using var metrics = new RealtimeMetricsRecorder(host.Services);
        var orderId = PrintServices.SeedOrder(host.Tenants, host.AlphaId);

        Assert.True(await Print(host).Receipts.TryCreateReceiptJobAsync(host.AlphaId, orderId, 1, "Alpha", Ct));

        const string notifications = "wasla.realtime.notifications";
        Assert.Equal(1, metrics.Sum(notifications, ("wasla.realtime.stream", "print_status"), ("wasla.realtime.result", "sent")));
        Assert.Equal(1, metrics.Sum(notifications, ("wasla.realtime.stream", "print_bridge"), ("wasla.realtime.result", "failed")));
        Assert.DoesNotContain(host.Logs.Entries, e => e.Contains(BrokenDeviceHub.Message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADeviceSendThatHangs_IsGivenUpAfterTheLimit_WhileTheScreensAreTold()
    {
        await using var host = await StartAsync(configureServices: services =>
        {
            services.RemoveAll<IHubContext<PrintBridgeHub>>();
            services.AddSingleton<IHubContext<PrintBridgeHub>, HangingDeviceHub>();
        });
        using var metrics = new RealtimeMetricsRecorder(host.Services);

        Assert.True(await Print(host).Receipts
            .TryCreateReceiptJobAsync(host.AlphaId, PrintServices.SeedOrder(host.Tenants, host.AlphaId), 1, "Alpha", Ct)
            .WaitAsync(Wait, Ct));

        const string notifications = "wasla.realtime.notifications";
        Assert.Equal(1, metrics.Sum(notifications, ("wasla.realtime.stream", "print_status"), ("wasla.realtime.result", "sent")));
        Assert.Equal(1, metrics.Sum(notifications, ("wasla.realtime.stream", "print_bridge"), ("wasla.realtime.result", "timeout")));
    }

    // ---- The wire contract (docs/architecture/realtime.md) ------------------------------------------------------------

    /// <summary>
    /// The exact frames, read from a plain WebSocket: the two messages have a name and no argument, so they can carry no
    /// order, customer, receipt, job or tenant data.
    /// </summary>
    [Fact]
    public async Task TheMessages_AreTwoNamesWithoutAnyData()
    {
        await using var host = await StartAsync();
        using var socket = Socket(AddDevice(host, host.AlphaId), TenantSessionWebHost.AlphaHost);
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{host.BaseAddress.Port}{PrintBridgeHub.Path}"), Ct);
        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}" + Record), WebSocketMessageType.Text, true, Ct);
        var frames = new FrameReader(socket);

        Assert.Equal("{}", await frames.NextAsync());
        Assert.Equal("{\"type\":1,\"target\":\"printBridgeReady\",\"arguments\":[]}", await frames.NextAsync());
        await Print(host).Receipts.TryCreateReceiptJobAsync(host.AlphaId, PrintServices.SeedOrder(host.Tenants, host.AlphaId), 1, "Alpha", Ct);
        Assert.Equal("{\"type\":1,\"target\":\"receiptsWaiting\",\"arguments\":[]}", await frames.NextAsync());
    }

    [Fact]
    public async Task ADeviceCanCallNothing_AndOnlyWebSocketsAreOffered()
    {
        var callable = typeof(PrintBridgeHub)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(m => m.Name)
            .Order(StringComparer.Ordinal);
        Assert.Equal([nameof(Hub.OnConnectedAsync), nameof(Hub.OnDisconnectedAsync)], callable);

        await using var host = await StartAsync();
        var token = AddDevice(host, host.AlphaId);
        await using var device = await DeviceClient.ConnectAsync(host, token);
        foreach (var method in new[] { "JoinGroup", "OnConnectedAsync", PrintBridgeHub.ReceiptsWaitingMethod })
            await Assert.ThrowsAsync<HubException>(() => device.Connection.InvokeAsync(method, PrintBridgeHub.Group(host.BetaId), Ct));

        // Long polling would be a series of requests, each recorded as contact with the device.
        var negotiated = await (await NegotiateAsync(host, token)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(["WebSockets"], negotiated.GetProperty("availableTransports").EnumerateArray().Select(t => t.GetProperty("transport").GetString()));
    }

    /// <summary>
    /// Without the internal listener Web does not learn of the Worker's receipts, so a connected device that polls less
    /// often would print them later than today. The hub then answers like a server that has none.
    /// </summary>
    [Fact]
    public async Task WithoutTheInternalListener_TheHubIsNotOffered_AndTheDeviceApiWorks()
    {
        await using var host = await TenantSessionWebHost.StartAsync();
        var token = AddDevice(host, host.AlphaId);

        Assert.Equal(HttpStatusCode.NotFound, (await NegotiateAsync(host, token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, HttpMethod.Get, "/api/print-bridge/jobs/pending", token)).StatusCode);
    }

    // ---- Who is admitted ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("no token", HttpStatusCode.Unauthorized, "print_bridge_token_required")]
    [InlineData("wrong token", HttpStatusCode.Unauthorized, "device_auth_invalid")]
    [InlineData("disabled", HttpStatusCode.Forbidden, "device_disabled")]
    [InlineData("removed", HttpStatusCode.Unauthorized, "device_auth_invalid")]
    [InlineData("other installation", HttpStatusCode.Unauthorized, "installation_mismatch")]
    [InlineData("restaurant inactive", HttpStatusCode.Unauthorized, "tenant_inactive")]
    [InlineData("restaurant on POS", HttpStatusCode.Unauthorized, "tenant_inactive")]
    public async Task ARefusedDevice_GetsNoConnection_AndTheSameAnswerAsFromTheDeviceApi(string reason, HttpStatusCode status, string code)
    {
        await using var host = await StartAsync();
        var device = AddDevice(host, host.AlphaId);
        switch (reason)
        {
            case "no token": device = device with { Token = "" }; break;
            case "wrong token": device = device with { Token = PrintBridgeTokenHasher.GenerateRawToken() }; break;
            case "other installation": device = device with { InstallationId = Guid.NewGuid() }; break;
            default: await RevokeAsync(host, device, reason); break;
        }

        foreach (var response in new[]
                 {
                     await NegotiateAsync(host, device),
                     await SendAsync(host, HttpMethod.Get, "/api/print-bridge/jobs/pending", device)
                 })
        {
            Assert.Equal(status, response.StatusCode);
            Assert.Equal(code, Assert.Single(response.Headers.GetValues(PrintBridgeAuthMiddleware.ErrorCodeHeader)));
        }

        // Skipping negotiate does not get past the check.
        using var socket = Socket(device, TenantSessionWebHost.AlphaHost);
        await Assert.ThrowsAsync<WebSocketException>(() =>
            socket.ConnectAsync(new Uri($"ws://127.0.0.1:{host.BaseAddress.Port}{PrintBridgeHub.Path}"), Ct));
        Assert.Equal(status, socket.HttpStatusCode);
    }

    [Fact]
    public async Task ABrowserSession_CannotUseTheDeviceHub_AndADeviceTokenCannotUseTheBrowserHub()
    {
        await using var host = await StartAsync();
        var owner = host.SeedUser(host.AlphaId, "owner@test.local", UserRole.Owner);
        using var browser = host.Client(TenantSessionWebHost.AlphaHost);
        await browser.LoginAsync(owner.Email);

        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await browser.SendAsync(HttpMethod.Post, $"{PrintBridgeHub.Path}/negotiate?negotiateVersion=1", new StringContent(""))).StatusCode);
        Assert.NotEqual(
            HttpStatusCode.OK,
            (await SendAsync(host, HttpMethod.Post, $"{TenantEventsHub.Path}/negotiate?negotiateVersion=1", AddDevice(host, host.AlphaId))).StatusCode);
    }

    // ---- An open connection -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("disabled")]
    [InlineData("removed")]
    [InlineData("token replaced")]
    [InlineData("restaurant inactive")]
    [InlineData("restaurant on POS")]
    public async Task AnOpenConnection_IsClosed_WhenItsDeviceWouldBeRefused(string reason)
    {
        await using var host = await StartAsync(revalidationSeconds: 1);
        using var metrics = new RealtimeMetricsRecorder(host.Services);
        var device = AddDevice(host, host.AlphaId);
        await using var live = await DeviceClient.ConnectAsync(host, device);
        await using var beta = await DeviceClient.ConnectAsync(host, AddDevice(host, host.BetaId), TenantSessionWebHost.BetaHost);

        // Valid checks keep it open.
        Assert.True(await metrics.WaitForAsync(m => m.Sum("wasla.realtime.session_checks", ("wasla.realtime.result", "valid")) >= 4, Wait, Ct));
        Assert.False(live.Closed.IsCompleted);

        await RevokeAsync(host, device, reason);

        await live.Closed.WaitAsync(Wait, Ct);
        Assert.NotEqual(HttpStatusCode.OK, (await NegotiateAsync(host, device)).StatusCode);
        Assert.Equal(1, metrics.Sum("wasla.realtime.connection.closures", ("wasla.realtime.reason", "device_refused")));
        Assert.False(beta.Closed.IsCompleted);
        RealtimeMetricsTests.AssertBoundedTags(metrics, device.Token, host.AlphaId.ToString("N"));
        Assert.DoesNotContain(host.Logs.Entries, e => e.Contains(device.Token, StringComparison.Ordinal));
    }

    /// <summary>CentralDb cannot be read, for example: the server does not know, so it does not keep the connection.</summary>
    [Fact]
    public async Task AnOpenConnection_IsClosed_WhenTheCheckFails()
    {
        var checks = new FailingChecks();
        await using var host = await StartAsync(revalidationSeconds: 1, configureServices: services =>
        {
            services.AddSingleton(checks);
            services.AddScoped<Wasla.Infrastructure.Services.PrintBridgeAuthService>();
            services.RemoveAll<IPrintBridgeAuthService>();
            services.AddScoped<IPrintBridgeAuthService, AuthWithFailingChecks>();
        });
        using var metrics = new RealtimeMetricsRecorder(host.Services);
        var device = AddDevice(host, host.AlphaId);
        await using var live = await DeviceClient.ConnectAsync(host, device);
        Assert.True(await metrics.WaitForAsync(m => m.Sum("wasla.realtime.session_checks", ("wasla.realtime.result", "valid")) >= 1, Wait, Ct));

        checks.Fail = true;

        await live.Closed.WaitAsync(Wait, Ct);
        Assert.True(await metrics.WaitForAsync(m => m.ActiveConnections == 0, Wait, Ct), metrics.Describe());
        Assert.Equal(1, metrics.Sum("wasla.realtime.connection.closures", ("wasla.realtime.reason", "check_failed")));
        Assert.DoesNotContain(host.Logs.Entries, e => e.Contains(FailingChecks.Message, StringComparison.Ordinal));
        // The device itself is still accepted, so it can come back.
        checks.Fail = false;
        await using var again = await DeviceClient.ConnectAsync(host, device);
    }

    /// <summary>
    /// A request reads the first of repeated token headers. The checks of its connection read the same one, so a device
    /// that was admitted is not closed at the first check.
    /// </summary>
    [Fact]
    public async Task ARepeatedTokenHeader_IsReadTheSameWay_AtConnectAndInLaterChecks()
    {
        await using var host = await StartAsync(revalidationSeconds: 1);
        using var metrics = new RealtimeMetricsRecorder(host.Services);
        var device = AddDevice(host, host.AlphaId);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, host.BaseAddress.Port, Ct);
        var stream = tcp.GetStream();
        // The client libraries send one line per header name, so the upgrade request is written by hand.
        var request = string.Join("\r\n",
            $"GET {PrintBridgeHub.Path} HTTP/1.1",
            $"Host: {TenantSessionWebHost.AlphaHost}",
            "Connection: Upgrade",
            "Upgrade: websocket",
            "Sec-WebSocket-Version: 13",
            $"Sec-WebSocket-Key: {Convert.ToBase64String(Guid.NewGuid().ToByteArray())}",
            $"{PrintBridgeAuthMiddleware.TokenHeader}: {device.Token}",
            $"{PrintBridgeAuthMiddleware.TokenHeader}: another-value",
            "", "");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), Ct);
        var answer = new StringBuilder();
        var one = new byte[1];
        while (!answer.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one, Ct) == 1)
            answer.Append((char)one[0]);
        Assert.StartsWith("HTTP/1.1 101", answer.ToString(), StringComparison.Ordinal);
        using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = false });
        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}" + Record), WebSocketMessageType.Text, true, Ct);
        var frames = new FrameReader(socket);
        Assert.Equal("{}", await frames.NextAsync());
        Assert.Contains(PrintBridgeHub.ReadyMethod, await frames.NextAsync(), StringComparison.Ordinal);

        Assert.True(
            await metrics.WaitForAsync(m => m.Sum("wasla.realtime.session_checks", ("wasla.realtime.result", "valid")) >= 2, Wait, Ct),
            metrics.Describe());
        Assert.Equal(1, metrics.ActiveConnections);
    }

    /// <summary>
    /// The server ends a refused connection with a close message that forbids an automatic reconnect: the client's
    /// <c>Closed</c> event fires without <c>Reconnecting</c>, even with <c>WithAutomaticReconnect</c>.
    /// </summary>
    [Fact]
    public async Task AClientWithAutomaticReconnect_SeesARefusalAsClosed_NotAsReconnecting()
    {
        await using var host = await StartAsync(revalidationSeconds: 1);
        var device = AddDevice(host, host.AlphaId);
        await using var live = await DeviceClient.ConnectAsync(host, device, automaticReconnect: true);

        await RevokeAsync(host, device, "disabled");

        await live.Closed.WaitAsync(Wait, Ct);
        Assert.Equal(0, live.Reconnects);
    }

    [Fact]
    public async Task AnOpenConnection_IsNotContact_SoItsDeviceDoesNotLookOnline()
    {
        await using var host = await StartAsync(revalidationSeconds: 1);
        using var metrics = new RealtimeMetricsRecorder(host.Services);
        var device = AddDevice(host, host.AlphaId, bindInstallation: false);
        await using var live = await DeviceClient.ConnectAsync(host, device with { InstallationId = null });
        var longAgo = DateTime.UtcNow.AddHours(-1);
        ChangeDevice(host, device, d => d.LastSeenAt = longAgo);

        Assert.True(await metrics.WaitForAsync(m => m.Sum("wasla.realtime.session_checks", ("wasla.realtime.result", "valid")) >= 3, Wait, Ct));
        await Print(host).Receipts.TryCreateReceiptJobAsync(host.AlphaId, PrintServices.SeedOrder(host.Tenants, host.AlphaId), 1, "Alpha", Ct);
        await live.WaitForNoticesAsync(1);
        Assert.Equal(longAgo, ReadDevice(host, device).LastSeenAt);

        // The check applies the installation rules but binds nothing; the next request does both.
        using (var scope = host.Services.CreateScope())
            Assert.True((await scope.ServiceProvider.GetRequiredService<IPrintBridgeAuthService>().CheckAsync(device.Token, device.InstallationId, Ct)).Succeeded);
        Assert.Null(ReadDevice(host, device).InstallationId);
        await SendAsync(host, HttpMethod.Get, "/api/print-bridge/jobs/pending", device);
        Assert.Equal(device.InstallationId, ReadDevice(host, device).InstallationId);
        Assert.True(ReadDevice(host, device).LastSeenAt > longAgo);
    }

    // ---- The HTTP path is unchanged -----------------------------------------------------------------------------------

    [Fact]
    public async Task PollingAndClaiming_WorkTheSame_WithAndWithoutAConnection()
    {
        await using var host = await StartAsync();
        var kitchen = AddDevice(host, host.AlphaId);
        var bar = AddDevice(host, host.AlphaId);
        var print = Print(host);

        foreach (var connected in new[] { false, true })
        {
            var live = connected ? await DeviceClient.ConnectAsync(host, kitchen) : null;
            var orderId = PrintServices.SeedOrder(host.Tenants, host.AlphaId, $"ORDER-{connected}");
            await print.Receipts.TryCreateReceiptJobAsync(host.AlphaId, orderId, 1, "Alpha", Ct);
            if (live is not null)
                await live.WaitForNoticesAsync(1);

            var pending = await JsonAsync(await SendAsync(host, HttpMethod.Get, "/api/print-bridge/jobs/pending", kitchen));
            var job = Assert.Single(pending.GetProperty("jobs").EnumerateArray());
            Assert.Equal(orderId, job.GetProperty("orderId").GetGuid());
            var jobUrl = $"/api/print-bridge/jobs/{job.GetProperty("id").GetGuid()}";

            // One claim wins, so a notice heard by two devices still prints once.
            Assert.True((await JsonAsync(await SendAsync(host, HttpMethod.Post, $"{jobUrl}/mark-printing", kitchen))).GetProperty("success").GetBoolean());
            Assert.True((await JsonAsync(await SendAsync(host, HttpMethod.Post, $"{jobUrl}/mark-printing", bar))).GetProperty("skipped").GetBoolean());
            Assert.True((await JsonAsync(await SendAsync(host, HttpMethod.Post, $"{jobUrl}/mark-printed", kitchen))).GetProperty("success").GetBoolean());
            Assert.Equal(PrintJobStatus.Printed, Assert.Single(await print.ReadJobsAsync(host.AlphaId, orderId)).Status);
            if (live is not null)
                await live.DisposeAsync();
        }
    }

    // ---- Support ------------------------------------------------------------------------------------------------------

    /// <summary>A device's credentials as Print Bridge sends them. The token is generated for the test.</summary>
    private sealed record Device(Guid Id, string Token, Guid? InstallationId);

    private static Dictionary<string, string?> Channel() => new()
    {
        ["Realtime:Internal:Port"] = InternalTenantChangeChannelTests.FreeLoopbackPort().ToString(CultureInfo.InvariantCulture),
        ["Realtime:Internal:Secret"] = Secret
    };

    private static Task<TenantSessionWebHost> StartAsync(int? revalidationSeconds = null, Action<IServiceCollection>? configureServices = null)
    {
        var configuration = Channel();
        if (revalidationSeconds is { } seconds)
            configuration["Realtime:SessionRevalidationSeconds"] = seconds.ToString(CultureInfo.InvariantCulture);
        return TenantSessionWebHost.StartAsync(configuration: configuration, configureServices: configureServices);
    }

    /// <summary>The real print services with this Web host's own notifier, as inside Wasla.Web.</summary>
    private static PrintServices Print(TenantSessionWebHost host) =>
        new(host.Tenants, host.Services.GetRequiredService<ITenantChangeNotifier>());

    private static Device AddDevice(TenantSessionWebHost host, Guid tenantId, bool bindInstallation = true)
    {
        var device = new Device(Guid.NewGuid(), PrintBridgeTokenHasher.GenerateRawToken(), Guid.NewGuid());
        using var central = host.Central.CreateContext();
        central.PrintBridgeDevices.Add(new PrintBridgeDevice
        {
            Id = device.Id,
            TenantId = tenantId,
            Name = $"Device {device.Id:N}",
            TokenHash = PrintBridgeTokenHasher.HashToken(device.Token),
            IsActive = true,
            InstallationId = bindInstallation ? device.InstallationId : null
        });
        central.SaveChanges();
        return device;
    }

    private static void ChangeDevice(TenantSessionWebHost host, Device device, Action<PrintBridgeDevice> change)
    {
        using var central = host.Central.CreateContext();
        change(central.PrintBridgeDevices.Single(d => d.Id == device.Id));
        central.SaveChanges();
    }

    private static PrintBridgeDevice ReadDevice(TenantSessionWebHost host, Device device)
    {
        using var central = host.Central.CreateContext();
        return central.PrintBridgeDevices.AsNoTracking().Single(d => d.Id == device.Id);
    }

    /// <summary>What an operator does in the panel, through the same service; the restaurant's own state directly.</summary>
    private static async Task RevokeAsync(TenantSessionWebHost host, Device device, string reason)
    {
        using var scope = host.Services.CreateScope();
        var devices = scope.ServiceProvider.GetRequiredService<IPrintBridgeDeviceManagementService>();
        switch (reason)
        {
            case "disabled":
                Assert.True(await devices.SetDeviceActiveAsync(host.AlphaId, device.Id, false, Ct));
                break;
            case "removed":
                Assert.True((await devices.RemoveDeviceAsync(host.AlphaId, device.Id, Ct)).Success);
                break;
            case "token replaced":
                Assert.NotEqual(device.Token, (await devices.RegenerateTokenAsync(host.AlphaId, device.Id, Ct)).RawToken);
                break;
            default:
                await using (var central = host.Central.CreateContext())
                {
                    var tenant = await central.Tenants.SingleAsync(t => t.Id == host.AlphaId, Ct);
                    if (reason == "restaurant inactive")
                        tenant.IsActive = false;
                    else
                        tenant.Product = TenantProduct.Pos;
                    await central.SaveChangesAsync(Ct);
                }

                break;
        }
    }

    /// <summary>
    /// Everything sent to these devices so far has arrived: a marker sent to the same group afterwards has, and a
    /// connection delivers in order.
    /// </summary>
    private static async Task SettleAsync(TenantSessionWebHost host, Guid tenantId, params DeviceClient[] devices)
    {
        await host.Services.GetRequiredService<IHubContext<PrintBridgeHub>>()
            .Clients.Group(PrintBridgeHub.Group(tenantId)).SendAsync(DeviceClient.Marker, Ct);
        foreach (var device in devices)
            await device.WaitForMarkerAsync();
    }

    private static void SetDeviceHeaders(Device device, Action<string, string> set)
    {
        if (device.Token.Length > 0)
            set(PrintBridgeAuthMiddleware.TokenHeader, device.Token);
        if (device.InstallationId is { } installationId)
            set(PrintBridgeAuthMiddleware.InstallationIdHeader, installationId.ToString("D"));
    }

    private static Task<HttpResponseMessage> NegotiateAsync(TenantSessionWebHost host, Device device) =>
        SendAsync(host, HttpMethod.Post, $"{PrintBridgeHub.Path}/negotiate?negotiateVersion=1", device);

    private static async Task<HttpResponseMessage> SendAsync(TenantSessionWebHost host, HttpMethod method, string path, Device device)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(method, new Uri(host.BaseAddress, path));
        request.Headers.Host = TenantSessionWebHost.AlphaHost;
        SetDeviceHeaders(device, (name, value) => request.Headers.Add(name, value));
        return await http.SendAsync(request, Ct);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static ClientWebSocket Socket(Device device, string hostName)
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Host", hostName);
        SetDeviceHeaders(device, socket.Options.SetRequestHeader);
        return socket;
    }

    /// <summary>Splits a WebSocket's text into SignalR JSON records; keep-alive pings (type 6) are skipped.</summary>
    private sealed class FrameReader(WebSocket socket)
    {
        private readonly byte[] _buffer = new byte[4096];
        private string _text = "";

        public async Task<string> NextAsync()
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            limit.CancelAfter(Wait);
            while (true)
            {
                var end = _text.IndexOf(Record, StringComparison.Ordinal);
                if (end >= 0)
                {
                    var frame = _text[..end];
                    _text = _text[(end + 1)..];
                    if (frame != "{\"type\":6}")
                        return frame;
                    continue;
                }

                var read = await socket.ReceiveAsync(_buffer, limit.Token);
                Assert.NotEqual(WebSocketMessageType.Close, read.MessageType);
                _text += Encoding.UTF8.GetString(_buffer, 0, read.Count);
            }
        }
    }

    /// <summary>A SignalR client that sends what Print Bridge sends and counts what it hears.</summary>
    private sealed class DeviceClient : IAsyncDisposable
    {
        public const string Marker = "testMarker";

        private readonly SemaphoreSlim _heard = new(0);
        private readonly SemaphoreSlim _markers = new(0);
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _notices;
        private int _reconnects;

        private DeviceClient(HubConnection connection) => Connection = connection;

        public HubConnection Connection { get; }

        public Task Closed => _closed.Task;

        public int Notices => Volatile.Read(ref _notices);

        public int Reconnects => Volatile.Read(ref _reconnects);

        public static async Task<DeviceClient> ConnectAsync(
            TenantSessionWebHost host,
            Device device,
            string hostName = TenantSessionWebHost.AlphaHost,
            string query = "",
            bool automaticReconnect = false)
        {
            var builder = new HubConnectionBuilder().WithUrl(
                new Uri(host.BaseAddress, PrintBridgeHub.Path + query),
                HttpTransportType.WebSockets,
                options =>
                {
                    options.Headers["Host"] = hostName;
                    SetDeviceHeaders(device, (name, value) => options.Headers[name] = value);
                });
            if (automaticReconnect)
                builder.WithAutomaticReconnect();
            var client = new DeviceClient(builder.Build());
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Connection.On(PrintBridgeHub.ReadyMethod, () => ready.TrySetResult());
            client.Connection.On(PrintBridgeHub.ReceiptsWaitingMethod, () =>
            {
                Interlocked.Increment(ref client._notices);
                client._heard.Release();
            });
            client.Connection.On(Marker, () => client._markers.Release());
            client.Connection.Reconnecting += _ =>
            {
                Interlocked.Increment(ref client._reconnects);
                return Task.CompletedTask;
            };
            client.Connection.Closed += _ =>
            {
                client._closed.TrySetResult();
                return Task.CompletedTask;
            };
            try
            {
                await client.Connection.StartAsync(Ct);
                await ready.Task.WaitAsync(Wait, Ct);
            }
            catch
            {
                await client.DisposeAsync();
                throw;
            }

            return client;
        }

        public async Task WaitForNoticesAsync(int total)
        {
            while (Notices < total)
                Assert.True(await _heard.WaitAsync(Wait, Ct), $"Heard {Notices} of {total} notices.");
        }

        public async Task WaitForMarkerAsync() => Assert.True(await _markers.WaitAsync(Wait, Ct), "The marker did not arrive.");

        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }

    private sealed class FailingChecks
    {
        public const string Message = "central database detail";

        public volatile bool Fail;
    }

    /// <summary>The real sign-in service; only the check of an open connection can be made to fail.</summary>
    private sealed class AuthWithFailingChecks(Wasla.Infrastructure.Services.PrintBridgeAuthService inner, FailingChecks checks)
        : IPrintBridgeAuthService
    {
        public Task<PrintBridgeAuthContext?> AuthenticateAsync(string rawToken, PrintBridgeClientInfo clientInfo, CancellationToken ct) =>
            inner.AuthenticateAsync(rawToken, clientInfo, ct);

        public Task<PrintBridgeAuthResult> AuthenticateDetailedAsync(string rawToken, PrintBridgeClientInfo clientInfo, CancellationToken ct) =>
            inner.AuthenticateDetailedAsync(rawToken, clientInfo, ct);

        public Task<PrintBridgeAuthResult> CheckAsync(string rawToken, Guid? installationId, CancellationToken ct) =>
            checks.Fail ? throw new InvalidOperationException(FailingChecks.Message) : inner.CheckAsync(rawToken, installationId, ct);
    }

    /// <summary>A device hub whose sends end only when they are given up, as one stuck client can cause.</summary>
    private sealed class HangingDeviceHub : IHubContext<PrintBridgeHub>, IHubClients, IClientProxy
    {
        public IHubClients Clients => this;

        public IGroupManager Groups => throw new NotSupportedException();

        public IClientProxy All => this;

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) =>
            Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => this;

        public IClientProxy Client(string connectionId) => this;

        IClientProxy IHubClients<IClientProxy>.Clients(IReadOnlyList<string> connectionIds) => this;

        public IClientProxy Group(string groupName) => this;

        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => this;

        IClientProxy IHubClients<IClientProxy>.Groups(IReadOnlyList<string> groupNames) => this;

        public IClientProxy User(string userId) => this;

        public IClientProxy Users(IReadOnlyList<string> userIds) => this;
    }

    /// <summary>A device hub whose sends fail, as a broken transport would.</summary>
    private sealed class BrokenDeviceHub : IHubContext<PrintBridgeHub>
    {
        public const string Message = "device transport detail";

        public IHubClients Clients => throw new InvalidOperationException(Message);

        public IGroupManager Groups => throw new InvalidOperationException(Message);
    }
}
