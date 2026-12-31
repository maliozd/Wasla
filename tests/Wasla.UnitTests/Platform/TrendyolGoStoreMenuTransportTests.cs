using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Security;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.Integrations.Platform.TrendyolGo;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The Trendyol GO store and menu request path (WAS-266): classification of every answer, write timeouts and dropped
/// connections as Unknown, a plain-text 404 as NotSupported without reading it as JSON, one attempt per call, and a
/// limiter per endpoint family that a 429 defers without touching package polling. Fake handlers and a loopback socket
/// only; no request leaves the machine, and these tests prove nothing about the real provider.
/// </summary>
public sealed class TrendyolGoStoreMenuTransportTests
{
    private const string StoreListPath = "/integrator/store/meal/suppliers/supplier-1/stores?page=0&size=50";
    private const string StoreStatusPath = "/integrator/store/meal/suppliers/supplier-1/stores/store-1/status";
    private const string MenuPath = "/integrator/product/meal/suppliers/supplier-1/stores/store-1/products";
    private const string ProductStatusPath = "/integrator/product/meal/suppliers/supplier-1/stores/store-1/products/p-1/status";

    private static readonly object ClosedBody = new { status = "CLOSED" };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(200, null, PlatformCallOutcome.Succeeded)]
    [InlineData(204, null, PlatformCallOutcome.Succeeded)]
    [InlineData(400, "application/json", PlatformCallOutcome.Rejected)]
    [InlineData(401, null, PlatformCallOutcome.AuthFailed)]
    [InlineData(403, "application/json", PlatformCallOutcome.AuthFailed)]
    [InlineData(404, "text/plain", PlatformCallOutcome.NotSupported)]
    [InlineData(404, "TEXT/PLAIN", PlatformCallOutcome.NotSupported)]
    [InlineData(404, "text/html", PlatformCallOutcome.Rejected)]
    [InlineData(404, null, PlatformCallOutcome.Rejected)]
    [InlineData(404, "application/json", PlatformCallOutcome.Rejected)]
    [InlineData(404, "application/problem+json", PlatformCallOutcome.Rejected)]
    // The refund answers alone read it as unknown (TrendyolGoRefundClient).
    [InlineData(408, "application/json", PlatformCallOutcome.Rejected)]
    [InlineData(409, "application/json", PlatformCallOutcome.Conflict)]
    [InlineData(422, "application/json", PlatformCallOutcome.Rejected)]
    [InlineData(429, null, PlatformCallOutcome.Throttled)]
    [InlineData(500, null, PlatformCallOutcome.Unknown)]
    [InlineData(502, "text/html", PlatformCallOutcome.Unknown)]
    [InlineData(503, null, PlatformCallOutcome.Unknown)]
    [InlineData(504, null, PlatformCallOutcome.Unknown)]
    [InlineData(302, null, PlatformCallOutcome.Unknown)]
    public void Classify_MapsEachStatusToItsOutcome(int status, string? mediaType, PlatformCallOutcome expected)
    {
        var result = TrendyolGoStoreMenuTransport.Classify(
            (HttpStatusCode)status,
            mediaType is null ? null : new MediaTypeHeaderValue(mediaType));

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(status, result.StatusCode);
        Assert.Equal(expected == PlatformCallOutcome.Succeeded ? PlatformCallFailure.None : PlatformCallFailure.Status, result.Failure);
    }

    [Theory]
    [InlineData(StoreListPath, "Store")]
    [InlineData(StoreStatusPath, "Store")]
    [InlineData(MenuPath, "Product")]
    [InlineData(ProductStatusPath, "Product")]
    [InlineData("/integrator/product/meal/suppliers/supplier-1/stores/store-1/products/p%201/status", "Product")]
    [InlineData("/integrator/claim/meal/suppliers/supplier-1/claims?storeId=store-1&itemStatuses=WaitingInAction&page=0&size=50", "Claim")]
    [InlineData("/integrator/store/meal/suppliers/supplier-1/stores?page=0&size=50&note=../..", "Store")]
    public void FamilyOf_TakesTheFamilyFromThePath(string path, string family) =>
        Assert.Equal(family, TrendyolGoStoreMenuTransport.FamilyOf(path).ToString());

    /// <summary>
    /// A path that starts in a family but has a segment URI resolution would remove or turn into a separator. Without the
    /// guard, the dot-segment and backslash forms resolve to the order endpoint through both a routed API and the client's
    /// base address, with the connection's credentials and a store-family permit.
    /// </summary>
    [Theory]
    [InlineData("/integrator/store/meal/../../order/meal/suppliers/supplier-1/packages/unsupplied")]
    [InlineData("/integrator/store/meal/suppliers/supplier-1/./stores")]
    [InlineData("/integrator/store/meal/%2e%2e/%2e%2e/order/meal/suppliers/supplier-1/packages/unsupplied")]
    [InlineData("/integrator/store/meal/%2E%2E/%2E%2E/order/meal/suppliers/supplier-1/packages/unsupplied")]
    [InlineData("/integrator/store/meal/.%2e/%2E./order/meal/suppliers/supplier-1/packages/unsupplied")]
    [InlineData("/integrator/store/meal/..\\..\\order/meal/suppliers/supplier-1/packages/unsupplied")]
    [InlineData("/integrator/store/meal/..%5c..%5corder/meal/suppliers/supplier-1/packages/unsupplied")]
    [InlineData("/integrator/store/meal/..%2f..%2forder/meal/suppliers/supplier-1/packages/unsupplied")]
    [InlineData("/integrator/product/meal/../../order/meal/suppliers/supplier-1/packages?page=0")]
    [InlineData("/integrator/product/meal/suppliers/supplier-1/stores/store-1/products/..")]
    public async Task APathWithASegmentThatLeavesItsFamily_IsRefused_SendsNothing_AndTakesNoPermit(string path)
    {
        ITrendyolGoApiRouter[] routers =
        [
            new TrendyolGoDeploymentApiRouter(),
            new FixedRouter(new Uri("https://routed-api.example.invalid/base/"))
        ];

        foreach (var router in routers)
        {
            var clock = new LimiterClock();
            var sent = new List<Uri>();
            var handler = new AsyncHandler((request, _) =>
            {
                sent.Add(request.RequestUri!);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            });
            var credentials = new CountingCredentials();
            var transport = Create(handler, clock, router: router, storeLimit: 1, productLimit: 1);

            await Assert.ThrowsAsync<ArgumentException>(() => transport.WriteAsync(Connection(credentials), "Probe", HttpMethod.Put, path, ClosedBody, Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => transport.ReadAsync<Probe>(Connection(credentials), "Probe", path, Ct));

            Assert.Equal(0, handler.Requests);
            Assert.Equal(0, credentials.Calls);

            // Each family has one permit and both are still there: a refused path took none.
            await transport.WriteAsync(Connection(), "SetBranchStatus", HttpMethod.Put, StoreStatusPath, ClosedBody, Ct);
            await transport.WriteAsync(Connection(), "SetProductSaleStatus", HttpMethod.Put, ProductStatusPath, ClosedBody, Ct);
            Assert.Empty(clock.Waits);
            Assert.Equal(2, handler.Requests);
            Assert.All(sent, uri => Assert.DoesNotContain("/order/", uri.AbsoluteUri, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("/integrator/order/meal/suppliers/supplier-1/packages?page=0")]
    [InlineData("/integrator/order/meal/suppliers/supplier-1/packages/picked")]
    [InlineData("integrator/store/meal/suppliers/supplier-1/stores")]
    [InlineData("/integrator/stores/meal/")]
    public async Task APathOutsideTheStoreAndProductFamilies_IsRefusedBeforeAnything(string path)
    {
        var handler = new AsyncHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var credentials = new CountingCredentials();
        var transport = Create(handler, new LimiterClock());

        await Assert.ThrowsAsync<ArgumentException>(() => transport.WriteAsync(Connection(credentials), "Probe", HttpMethod.Put, path, ClosedBody, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => transport.ReadAsync<Probe>(Connection(credentials), "Probe", path, Ct));

        Assert.Equal(0, handler.Requests);
        Assert.Equal(0, credentials.Calls);
    }

    [Fact]
    public async Task Write_SendsOneRequest_ThroughTheOrderCallsRoutingAndHeaders()
    {
        HttpRequestMessage? sent = null;
        string? sentBody = null;
        var handler = new AsyncHandler(async (request, ct) =>
        {
            sent = request;
            sentBody = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json at all") };
        });
        var credentials = new CountingCredentials();
        var transport = Create(handler, new LimiterClock(), router: new FixedRouter(new Uri("https://stage.trendyol.example/")));

        var result = await transport.WriteAsync(Connection(credentials), "SetBranchStatus", HttpMethod.Put, StoreStatusPath, ClosedBody, Ct);

        Assert.Equal(PlatformCallOutcome.Succeeded, result.Outcome);
        Assert.Equal(200, result.StatusCode);
        Assert.Equal(1, handler.Requests);
        Assert.Equal(1, credentials.Calls);
        Assert.NotNull(sent);
        Assert.Equal(HttpMethod.Put, sent.Method);
        Assert.Equal("https://stage.trendyol.example" + StoreStatusPath, sent.RequestUri!.AbsoluteUri);
        Assert.Equal("Basic", sent.Headers.Authorization!.Scheme);
        Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("key-1:secret-1")), sent.Headers.Authorization.Parameter);
        Assert.Equal("Wasla", Assert.Single(sent.Headers.GetValues("x-agentname")));
        Assert.Equal("executor@example.invalid", Assert.Single(sent.Headers.GetValues("x-executor-user")));
        Assert.Equal("supplier-1 - Wasla", string.Join(' ', sent.Headers.GetValues("User-Agent")));
        Assert.Equal("""{"status":"CLOSED"}""", sentBody);
    }

    [Fact]
    public async Task ARouterThatRefusesTheConnection_SendsNothingAndReadsNoCredential()
    {
        var handler = new AsyncHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var credentials = new CountingCredentials();
        var transport = Create(handler, new LimiterClock(), router: new RefusingRouter());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            transport.WriteAsync(Connection(credentials), "SetBranchStatus", HttpMethod.Put, StoreStatusPath, ClosedBody, Ct));

        Assert.Equal(0, handler.Requests);
        Assert.Equal(0, credentials.Calls);
    }

    [Fact]
    public async Task Write_Timeout_IsUnknown_AndIsNotRepeated()
    {
        var handler = new AsyncHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        var transport = Create(handler, new LimiterClock(), timeout: TimeSpan.FromMilliseconds(200));

        var result = await transport.WriteAsync(Connection(), "SetBranchStatus", HttpMethod.Put, StoreStatusPath, ClosedBody, Ct);

        Assert.Equal(PlatformCallOutcome.Unknown, result.Outcome);
        Assert.Equal(PlatformCallFailure.Timeout, result.Failure);
        Assert.Null(result.StatusCode);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task Write_DroppedConnection_IsUnknown()
    {
        var handler = new AsyncHandler((_, _) =>
            throw new HttpRequestException("The response ended prematurely.", new IOException("connection reset")));
        var transport = Create(handler, new LimiterClock());

        var result = await transport.WriteAsync(Connection(), "SetProductSaleStatus", HttpMethod.Put, ProductStatusPath, new { status = "PASSIVE" }, Ct);

        Assert.Equal(PlatformCallOutcome.Unknown, result.Outcome);
        Assert.Equal(PlatformCallFailure.ConnectionFailed, result.Failure);
        Assert.Null(result.StatusCode);
        Assert.Equal(1, handler.Requests);
    }

    /// <summary>
    /// A real socket: the server receives the request and closes the connection without answering. The write may have
    /// been applied, so it is Unknown, and it is sent once.
    /// </summary>
    [Fact]
    public async Task Write_ConnectionDroppedAfterTheRequestArrived_IsUnknown_AndSentOnce()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accepted = 0;
        var received = 0;
        PlatformCallResult result;
        using var serverStop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var server = Task.Run(async () =>
            {
                while (true)
                {
                    using var socket = await listener.AcceptSocketAsync(serverStop.Token);
                    Interlocked.Increment(ref accepted);
                    var buffer = new byte[8192];
                    Interlocked.Add(ref received, await socket.ReceiveAsync(buffer, SocketFlags.None, serverStop.Token));
                    socket.Close();
                }
            }, serverStop.Token);

            using var primary = new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false };
            var transport = new TrendyolGoStoreMenuTransport(
                () => new HttpClient(primary, disposeHandler: false) { BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromSeconds(10) },
                Options.Create(new TrendyolGoOptions { AgentName = "Wasla" }),
                new TrendyolGoDeploymentApiRouter(),
                NullLogger<TrendyolGoStoreMenuTransport>.Instance,
                TimeProvider.System,
                new TrendyolRequestRateLimiter(TimeProvider.System),
                new TrendyolRequestRateLimiter(TimeProvider.System));

            result = await transport.WriteAsync(Connection(), "SetBranchStatus", HttpMethod.Put, StoreStatusPath, ClosedBody, Ct);

            await serverStop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server);
        }
        finally
        {
            listener.Stop();
        }

        Assert.Equal(PlatformCallOutcome.Unknown, result.Outcome);
        Assert.Equal(PlatformCallFailure.ConnectionFailed, result.Failure);
        Assert.Equal(1, Volatile.Read(ref accepted));
        Assert.True(Volatile.Read(ref received) > 0, "The server received no request bytes.");
    }

    [Theory]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task Write_ServerError_IsUnknown_AndIsNotRepeated(int status)
    {
        var handler = new AsyncHandler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent("""{"error":"internal"}""", Encoding.UTF8, "application/json")
        }));
        var transport = Create(handler, new LimiterClock());

        var result = await transport.WriteAsync(Connection(), "SetBranchStatus", HttpMethod.Put, StoreStatusPath, ClosedBody, Ct);

        Assert.Equal(PlatformCallOutcome.Unknown, result.Outcome);
        Assert.Equal(PlatformCallFailure.Status, result.Failure);
        Assert.Equal(status, result.StatusCode);
        Assert.Equal(1, handler.Requests);
    }

    [Theory]
    [InlineData(400, PlatformCallOutcome.Rejected)]
    [InlineData(401, PlatformCallOutcome.AuthFailed)]
    [InlineData(403, PlatformCallOutcome.AuthFailed)]
    [InlineData(409, PlatformCallOutcome.Conflict)]
    [InlineData(429, PlatformCallOutcome.Throttled)]
    public async Task Write_ProviderRefusal_IsClassified_AndIsNotRepeated(int status, PlatformCallOutcome expected)
    {
        var handler = new AsyncHandler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent("""{"errors":[{"message":"refused"}]}""", Encoding.UTF8, "application/json")
        }));
        var transport = Create(handler, new LimiterClock());

        var result = await transport.WriteAsync(Connection(), "SetProductSaleStatus", HttpMethod.Put, ProductStatusPath, new { status = "ACTIVE" }, Ct);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(status, result.StatusCode);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task Write_PlainText404_IsNotSupported()
    {
        var handler = new AsyncHandler((_, _) => Task.FromResult(PlainText404()));
        var transport = Create(handler, new LimiterClock());

        var result = await transport.WriteAsync(Connection(), "SetBranchStatus", HttpMethod.Put, StoreStatusPath, ClosedBody, Ct);

        Assert.Equal(PlatformCallOutcome.NotSupported, result.Outcome);
        Assert.Equal(404, result.StatusCode);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task Read_PlainText404_IsNotSupported_AndIsNeverParsedAsJson()
    {
        var handler = new AsyncHandler((_, _) => Task.FromResult(PlainText404()));
        var transport = Create(handler, new LimiterClock());

        var result = await transport.ReadAsync<Probe>(Connection(), "ReadStores", StoreListPath, Ct);

        Assert.Equal(PlatformCallOutcome.NotSupported, result.Outcome);
        Assert.Equal(PlatformCallFailure.Status, result.Failure);
        Assert.Equal(404, result.StatusCode);
        Assert.Null(result.Value);
    }

    /// <summary>Only a plain-text 404 is NotSupported (the decision record); an HTML page or a bare 404 is a refusal.</summary>
    [Theory]
    [InlineData("text/html")]
    [InlineData(null)]
    public async Task A404NotDeclaredAsPlainText_IsRejected_AndIsNeverParsed(string? mediaType)
    {
        var handler = new AsyncHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = mediaType is null
                ? new ByteArrayContent(Encoding.UTF8.GetBytes("""{"name":"not read"}"""))
                : new StringContent("<html>not found</html>", Encoding.UTF8, mediaType)
        }));
        var transport = Create(handler, new LimiterClock());

        var read = await transport.ReadAsync<Probe>(Connection(), "ReadStores", StoreListPath, Ct);
        var write = await transport.WriteAsync(Connection(), "SetBranchStatus", HttpMethod.Put, StoreStatusPath, ClosedBody, Ct);

        Assert.Equal(PlatformCallOutcome.Rejected, read.Outcome);
        Assert.Equal(PlatformCallFailure.Status, read.Failure);
        Assert.Equal(404, read.StatusCode);
        Assert.Null(read.Value);
        Assert.Equal(PlatformCallOutcome.Rejected, write.Outcome);
        Assert.Equal(404, write.StatusCode);
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task Read_Success_ReadsTheBody()
    {
        var handler = new AsyncHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"name":"Şube 1"}""", Encoding.UTF8, "application/json")
        }));
        var transport = Create(handler, new LimiterClock());

        var result = await transport.ReadAsync<Probe>(Connection(), "ReadMenu", MenuPath, Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal("Şube 1", result.Value.Name);
        Assert.Equal(200, result.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("<html>gateway</html>")]
    [InlineData("""{"name":""")]
    public async Task Read_SuccessThatCannotBeRead_IsUnknown(string body)
    {
        var handler = new AsyncHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }));
        var transport = Create(handler, new LimiterClock());

        var result = await transport.ReadAsync<Probe>(Connection(), "ReadMenu", MenuPath, Ct);

        Assert.Equal(PlatformCallOutcome.Unknown, result.Outcome);
        Assert.Equal(PlatformCallFailure.UnreadableResponse, result.Failure);
        Assert.Null(result.Value);
    }

    [Fact]
    public async Task Read_Timeout_IsUnknown()
    {
        var handler = new AsyncHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        var transport = Create(handler, new LimiterClock(), timeout: TimeSpan.FromMilliseconds(200));

        var result = await transport.ReadAsync<Probe>(Connection(), "ReadStores", StoreListPath, Ct);

        Assert.Equal(PlatformCallOutcome.Unknown, result.Outcome);
        Assert.Equal(PlatformCallFailure.Timeout, result.Failure);
    }

    [Fact]
    public async Task Read_CancelledByTheCaller_Throws()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncHandler(async (_, ct) =>
        {
            arrived.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        var transport = Create(handler, new LimiterClock());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var read = transport.ReadAsync<Probe>(Connection(), "ReadMenu", MenuPath, cts.Token);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
    }

    [Fact]
    public async Task Write_CallerCancelledAfterSending_DoesNotCutTheRequestOff()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncHandler(async (_, ct) =>
        {
            arrived.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var transport = Create(handler, new LimiterClock());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var write = transport.WriteAsync(Connection(), "SetBranchStatus", HttpMethod.Put, StoreStatusPath, ClosedBody, cts.Token);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await cts.CancelAsync();
        release.SetResult();

        var result = await write.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(PlatformCallOutcome.Succeeded, result.Outcome);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task Write_CallerCancelledBeforeSending_SendsNothing()
    {
        var handler = new AsyncHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var credentials = new CountingCredentials();
        var transport = Create(handler, new LimiterClock());
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            transport.WriteAsync(Connection(credentials), "SetBranchStatus", HttpMethod.Put, StoreStatusPath, ClosedBody, cts.Token));

        Assert.Equal(0, handler.Requests);
        Assert.Equal(0, credentials.Calls);
    }

    [Fact]
    public async Task EveryCall_TakesOnePermitFromItsFamily()
    {
        var clock = new LimiterClock();
        var handler = new AsyncHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var transport = Create(handler, clock, storeLimit: 2, productLimit: 2);

        await transport.WriteAsync(Connection(), "SetBranchStatus", HttpMethod.Put, StoreStatusPath, ClosedBody, Ct);
        await transport.WriteAsync(Connection(), "SetBranchStatus", HttpMethod.Put, StoreStatusPath, ClosedBody, Ct);
        await transport.WriteAsync(Connection(), "SetProductSaleStatus", HttpMethod.Put, ProductStatusPath, ClosedBody, Ct);
        await transport.WriteAsync(Connection(), "SetProductSaleStatus", HttpMethod.Put, ProductStatusPath, ClosedBody, Ct);
        Assert.Empty(clock.Waits);

        // A third store call waits for the store window; the product family has its own budget.
        await transport.WriteAsync(Connection(), "SetBranchStatus", HttpMethod.Put, StoreStatusPath, ClosedBody, Ct);
        Assert.Equal([TrendyolRequestRateLimiter.DefaultWindow], clock.Waits);
    }

    [Fact]
    public async Task ThrottledStoreCall_DefersOnlyTheStoreFamily_NeverPackagePolling()
    {
        var clock = new LimiterClock();
        var packageLimiter = clock.Limiter();
        var handler = new AsyncHandler((_, _) => Task.FromResult(Throttled(TimeSpan.FromSeconds(7))));
        var transport = Create(handler, clock);

        var result = await transport.WriteAsync(Connection(), "SetBranchStatus", HttpMethod.Put, StoreStatusPath, ClosedBody, Ct);

        Assert.Equal(PlatformCallOutcome.Throttled, result.Outcome);
        Assert.Equal(1, handler.Requests);
        await packageLimiter.AcquireAsync(Ct);
        await transport.ProductLimiter.AcquireAsync(Ct);
        Assert.Empty(clock.Waits);

        await transport.StoreLimiter.AcquireAsync(Ct);
        Assert.Equal([TimeSpan.FromSeconds(7)], clock.Waits);
    }

    [Fact]
    public async Task ThrottledMenuRead_DefersOnlyTheProductFamily_WithTheBoundedFallback()
    {
        var clock = new LimiterClock();
        var packageLimiter = clock.Limiter();
        var handler = new AsyncHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)));
        var transport = Create(handler, clock);

        var result = await transport.ReadAsync<Probe>(Connection(), "ReadMenu", MenuPath, Ct);

        Assert.Equal(PlatformCallOutcome.Throttled, result.Outcome);
        Assert.Equal(1, handler.Requests);
        await packageLimiter.AcquireAsync(Ct);
        await transport.StoreLimiter.AcquireAsync(Ct);
        Assert.Empty(clock.Waits);

        await transport.ProductLimiter.AcquireAsync(Ct);
        Assert.Equal([TrendyolGoFoodPlatformClient.DefaultThrottleDelay], clock.Waits);
    }

    [Fact]
    public void EachFamily_NeedsALimiterOfItsOwn()
    {
        var clock = new LimiterClock();
        var shared = clock.Limiter();

        Assert.Throws<ArgumentException>(() => new TrendyolGoStoreMenuTransport(
            () => new HttpClient(),
            Options.Create(new TrendyolGoOptions()),
            new TrendyolGoDeploymentApiRouter(),
            NullLogger<TrendyolGoStoreMenuTransport>.Instance,
            clock,
            shared,
            shared));
    }

    /// <summary>
    /// The production Real-mode registration: one transport for the process, its two family limiters apart from the
    /// package limiter, and a 429 on a store call leaves package polling running at once while the store family waits.
    /// </summary>
    [Fact]
    public async Task RealMode_A429OnAStoreCall_DoesNotDeferPackagePolling()
    {
        var requests = new List<string>();
        await using var provider = RealModeServices(request =>
        {
            lock (requests)
                requests.Add(request.RequestUri!.AbsolutePath);
            return request.RequestUri!.AbsolutePath.StartsWith(TrendyolGoStoreMenuTransport.StorePathPrefix, StringComparison.Ordinal)
                ? Throttled(TimeSpan.FromSeconds(30))
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"page":0,"size":50,"totalPages":1,"totalCount":0,"content":[]}""",
                        Encoding.UTF8,
                        "application/json")
                };
        });

        var transport = provider.GetRequiredService<TrendyolGoStoreMenuTransport>();
        var packageLimiter = provider.GetRequiredService<TrendyolRequestRateLimiter>();
        Assert.Same(transport, provider.GetRequiredService<TrendyolGoStoreMenuTransport>());
        Assert.NotSame(packageLimiter, transport.StoreLimiter);
        Assert.NotSame(packageLimiter, transport.ProductLimiter);
        Assert.NotSame(transport.StoreLimiter, transport.ProductLimiter);

        var result = await transport.WriteAsync(Connection(), "SetBranchStatus", HttpMethod.Put, StoreStatusPath, ClosedBody, Ct);
        Assert.Equal(PlatformCallOutcome.Throttled, result.Outcome);

        // Package polling goes on at once: a deferral would hold it for 30 seconds.
        await using var scope = provider.CreateAsyncScope();
        var orders = scope.ServiceProvider.GetServices<IFoodPlatformClient>().OfType<TrendyolGoFoodPlatformClient>().Single();
        var window = new OrderFetchWindow(DateTime.UtcNow.AddMinutes(-30), DateTime.UtcNow);
        await orders.FetchOrdersAsync(Connection(), window, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.True(packageLimiter.AcquireAsync(Ct).IsCompletedSuccessfully);
        Assert.True(transport.ProductLimiter.AcquireAsync(Ct).IsCompletedSuccessfully);

        // The store family waits for the provider's retry time.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var storeWait = transport.StoreLimiter.AcquireAsync(cts.Token);
        Assert.False(storeWait.IsCompleted);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => storeWait);

        Assert.Equal(
            [StoreStatusPath, "/integrator/order/meal/suppliers/supplier-1/packages"],
            requests);
    }

    [Fact]
    public async Task MockMode_RegistersNoStoreMenuTransportOrLimiter()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Platforms:ProviderMode"] = "Mock",
                ["ConnectionStrings:CentralDb"] = "Server=unused;Database=unused"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWaslaInfrastructure(configuration);
        services.AddSingleton<ISecretManager, PassthroughSecrets>();

        Assert.DoesNotContain(services, d => d.ServiceType == typeof(TrendyolGoStoreMenuTransport));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(TrendyolRequestRateLimiter));
        await using var provider = services.BuildServiceProvider();
        Assert.Null(provider.GetService<TrendyolGoStoreMenuTransport>());
        Assert.Equal(
            [typeof(Wasla.Integrations.Platform.Mock.MockYemeksepetiStoreClient), typeof(Wasla.Integrations.Platform.Mock.MockTrendyolYemekStoreClient)],
            provider.GetServices<IPlatformStoreClient>().Select(c => c.GetType()));
        Assert.IsType<Wasla.Integrations.Platform.Mock.MockTrendyolYemekMenuClient>(Assert.Single(provider.GetServices<IPlatformMenuClient>()));
        Assert.IsType<Wasla.Integrations.Platform.Mock.MockTrendyolYemekRefundClient>(Assert.Single(provider.GetServices<Wasla.Integrations.Platform.Refunds.IPlatformRefundClient>()));
    }

    private static ServiceProvider RealModeServices(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Platforms:ProviderMode"] = "Real",
                ["ConnectionStrings:CentralDb"] = "Server=unused;Database=unused",
                ["Platform:TrendyolGo:BaseUrl"] = "https://trendyol.example/",
                ["Platform:Yemeksepeti:BaseUrl"] = "https://yemeksepeti.example/"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWaslaInfrastructure(configuration);
        services.AddSingleton<ISecretManager, PassthroughSecrets>();
        services.AddHttpClient(TrendyolGoFoodPlatformClient.TrendyolGoHttpClientName)
            .AddHttpMessageHandler(() => new StubHandler(responder));
        return services.BuildServiceProvider();
    }

    private static TrendyolGoStoreMenuTransport Create(
        HttpMessageHandler handler,
        LimiterClock clock,
        TimeSpan? timeout = null,
        ITrendyolGoApiRouter? router = null,
        int storeLimit = TrendyolRequestRateLimiter.DefaultPermitLimit,
        int productLimit = TrendyolRequestRateLimiter.DefaultPermitLimit) =>
        new(
            () => new HttpClient(handler, disposeHandler: false)
            {
                BaseAddress = new Uri("https://trendyol.example/"),
                Timeout = timeout ?? TimeSpan.FromSeconds(15)
            },
            Options.Create(new TrendyolGoOptions { AgentName = "Wasla", BaseUrl = "https://trendyol.example/" }),
            router ?? new TrendyolGoDeploymentApiRouter(),
            NullLogger<TrendyolGoStoreMenuTransport>.Instance,
            clock,
            clock.Limiter(storeLimit),
            clock.Limiter(productLimit));

    private static ProviderConnectionContext Connection(IProviderCredentialSource? credentials = null) =>
        new(
            Guid.NewGuid(),
            ProviderPlatform.TrendyolYemek,
            "store-1",
            "supplier-1",
            "executor@example.invalid",
            isActive: true,
            credentials ?? new CountingCredentials());

    private static HttpResponseMessage PlainText404() =>
        new(HttpStatusCode.NotFound) { Content = new StringContent("404 page not found {", Encoding.UTF8, "text/plain") };

    private static HttpResponseMessage Throttled(TimeSpan retryAfter)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter);
        return response;
    }

    private sealed class Probe
    {
        public string? Name { get; set; }
    }

    private sealed class CountingCredentials : IProviderCredentialSource
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<ProviderCredentials> GetCredentialsAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new ProviderCredentials("key-1", "secret-1"));
        }
    }

    private sealed class FixedRouter(Uri api) : ITrendyolGoApiRouter
    {
        public Uri? ApiFor(ProviderConnectionContext connection) => api;
    }

    private sealed class RefusingRouter : ITrendyolGoApiRouter
    {
        public Uri? ApiFor(ProviderConnectionContext connection) =>
            throw new InvalidOperationException("This connection may not call the API.");
    }

    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return responder(request, cancellationToken);
        }
    }

    /// <summary>Answers every request itself, so nothing reaches the primary handler or the network.</summary>
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
