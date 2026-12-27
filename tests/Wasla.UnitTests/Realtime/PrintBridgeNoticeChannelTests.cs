using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Domain.Entities.Central;
using Wasla.Infrastructure.Security;
using Wasla.PrintBridge.Services;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.Realtime;

/// <summary>
/// WAS-364: Print Bridge's own connection code against the real device hub of Wasla.Web, over a real WebSocket. What the
/// engine does with the notices is tested in Wasla.PrintBridge.Tests. Client and server share one machine: no Nginx, TLS or
/// lost network is involved, and nothing is printed.
/// </summary>
public sealed class PrintBridgeNoticeChannelTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheApp_IsReady_HearsOfANewReceipt_AndClosesWhenCancelled()
    {
        await using var host = await StartAsync();
        var target = AddDevice(host);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var ready = new SemaphoreSlim(0);
        using var waiting = new SemaphoreSlim(0);
        var run = Channel().RunAsync(target, () => ready.Release(), () => waiting.Release(), stop.Token);
        Assert.True(await ready.WaitAsync(Wait, Ct));
        Assert.Equal(0, waiting.CurrentCount);

        var print = new PrintServices(host.Tenants, host.Services.GetRequiredService<ITenantChangeNotifier>());
        Assert.True(await print.Receipts.TryCreateReceiptJobAsync(
            host.AlphaId, PrintServices.SeedOrder(host.Tenants, host.AlphaId), 1, "Alpha", Ct));
        Assert.True(await waiting.WaitAsync(Wait, Ct));

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Wait, Ct));
    }

    /// <summary>The server closes the connection of a device it would refuse; the call returns, so the app can look again.</summary>
    [Fact]
    public async Task ADeviceDisabledLater_EndsTheCall()
    {
        await using var host = await StartAsync(revalidationSeconds: "1");
        var target = AddDevice(host);
        using var ready = new SemaphoreSlim(0);
        var run = Channel().RunAsync(target, () => ready.Release(), () => { }, Ct);
        Assert.True(await ready.WaitAsync(Wait, Ct));

        using (var scope = host.Services.CreateScope())
        using (var central = host.Central.CreateContext())
        {
            var devices = scope.ServiceProvider.GetRequiredService<IPrintBridgeDeviceManagementService>();
            Assert.True(await devices.SetDeviceActiveAsync(host.AlphaId, central.PrintBridgeDevices.Single().Id, false, Ct));
        }

        await run.WaitAsync(Wait, Ct);
    }

    /// <summary>The listener chooses its next wait by the status, so it must arrive with the failure.</summary>
    [Theory]
    [InlineData("wrong token", HttpStatusCode.Unauthorized)]
    [InlineData("no hub", HttpStatusCode.NotFound)]
    public async Task ARefusedConnection_FailsWithTheServersStatus(string reason, HttpStatusCode expected)
    {
        await using var host = reason == "no hub" ? await TenantSessionWebHost.StartAsync(configureServices: OnAlphasHost) : await StartAsync();
        var target = AddDevice(host);
        if (reason == "wrong token")
            target = target with { AgentToken = PrintBridgeTokenHasher.GenerateRawToken() };

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => Channel().RunAsync(target, () => { }, () => { }, Ct).WaitAsync(Wait, Ct));

        Assert.Equal(expected, failure.StatusCode);
    }

    /// <summary>WAS-191: the device token is never carried to the address a redirect names.</summary>
    [Fact]
    public async Task ARedirect_IsNotFollowed()
    {
        using var elsewhere = new TcpListener(IPAddress.Loopback, 0);
        elsewhere.Start();
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var answering = Task.Run(async () =>
        {
            using var client = await server.AcceptTcpClientAsync(Ct);
            var buffer = new byte[8192];
            var request = Encoding.ASCII.GetString(buffer, 0, await client.GetStream().ReadAsync(buffer, Ct));
            await client.GetStream().WriteAsync(
                Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 307 Temporary Redirect\r\nLocation: http://{elsewhere.LocalEndpoint}/hubs/print-bridge/negotiate\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"),
                Ct);
            return request;
        }, Ct);
        var target = new PrintBridgeNoticeTarget($"http://{server.LocalEndpoint}/", "redirect-token-not-real", Guid.NewGuid());

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => Channel().RunAsync(target, () => { }, () => { }, Ct).WaitAsync(Wait, Ct));

        Assert.Equal(HttpStatusCode.TemporaryRedirect, failure.StatusCode);
        Assert.False(elsewhere.Pending());
        var sent = await answering;
        Assert.StartsWith("POST /hubs/print-bridge/negotiate", sent, StringComparison.Ordinal);
        Assert.Contains($"X-PrintBridge-Token: {target.AgentToken}", sent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(target.AgentToken, sent.Split("\r\n")[0], StringComparison.Ordinal);
        Assert.DoesNotContain("\r\nOrigin:", sent, StringComparison.OrdinalIgnoreCase);
    }

    private static SignalRPrintBridgeNoticeChannel Channel() => new("1.2.3");

    private static Task<TenantSessionWebHost> StartAsync(string revalidationSeconds = "60") =>
        TenantSessionWebHost.StartAsync(configuration: new Dictionary<string, string?>
        {
            ["Realtime:Internal:Port"] = InternalTenantChangeChannelTests.FreeLoopbackPort().ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Realtime:Internal:Secret"] = "test-only-notice-channel-secret-0123456789",
            ["Realtime:SessionRevalidationSeconds"] = revalidationSeconds
        }, configureServices: OnAlphasHost);

    /// <summary>
    /// The app connects to its server's address, and here that is a loopback one, which a production host refuses. So every
    /// request is given the restaurant's host name before the pipeline sees it.
    /// </summary>
    private static void OnAlphasHost(IServiceCollection services) => services.AddTransient<IStartupFilter, AlphasHost>();

    private sealed class AlphasHost : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, following) =>
            {
                context.Request.Host = new HostString(TenantSessionWebHost.AlphaHost);
                return following(context);
            });
            next(app);
        };
    }

    private static PrintBridgeNoticeTarget AddDevice(TenantSessionWebHost host)
    {
        var token = PrintBridgeTokenHasher.GenerateRawToken();
        var installationId = Guid.NewGuid();
        using var central = host.Central.CreateContext();
        central.PrintBridgeDevices.Add(new PrintBridgeDevice
        {
            Id = Guid.NewGuid(),
            TenantId = host.AlphaId,
            Name = "Kitchen",
            TokenHash = PrintBridgeTokenHasher.HashToken(token),
            IsActive = true,
            InstallationId = installationId
        });
        central.SaveChanges();
        return new PrintBridgeNoticeTarget($"http://127.0.0.1:{host.BaseAddress.Port}", token, installationId);
    }
}
