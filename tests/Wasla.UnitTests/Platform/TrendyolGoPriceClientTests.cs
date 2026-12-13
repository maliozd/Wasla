using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Security;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Mock;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.Integrations.Platform.TrendyolGo;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The Trendyol GO price client (WAS-295): the single-item price write scoped to the connection's own store, its
/// refusals before sending, the request id of an accepted write, and the batch request read. Fake handlers and a
/// loopback origin only: no request leaves the machine, and these tests prove nothing about the real provider contract.
/// The request shape follows what Stage S-P1 sent on 2026-12-13.
/// </summary>
public sealed class TrendyolGoPriceClientTests
{
    private const string PricePath = "/integrator/product/meal/suppliers/5631085/products/price";
    private const string BatchPath = "/integrator/product/meal/suppliers/5631085/batch-requests/";
    private const string RequestId = "06ef6ec6-ca4f-4db1-81f5-407e6567d651-1797161143";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- The write: one item, the connection's own store ----

    [Fact]
    public async Task Submit_SendsOneItem_WithTheConnectionsStoreAsRestaurantId_OverLoopback()
    {
        await using var origin = await LoopbackProviderOrigin.StartAsync();
        origin.Fail = request => request.Method == "POST" ? (200, $$"""{"batchRequestId":"{{RequestId}}"}""") : null;
        await using var services = RealModeServices(origin.BaseAddress);
        var client = Assert.IsType<TrendyolGoPriceClient>(Assert.Single(services.GetServices<IPlatformProductPriceClient>()));

        var result = await client.SubmitProductPriceAsync(Connection(), "16990", 261m, Ct);

        Assert.True(result.Call.IsSuccess);
        Assert.Equal(RequestId, result.RequestId);
        var request = Assert.Single(origin.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal(PricePath, request.Path);
        Assert.Equal("""{"items":[{"restaurantId":244893,"productId":16990,"sellingPrice":261.00}]}""", request.Body);
        Assert.Equal("application/json; charset=utf-8", request.Header("Content-Type"));
    }

    [Theory]
    [InlineData("260", "260.00")]
    [InlineData("260.5", "260.50")]
    [InlineData("154.90", "154.90")]
    [InlineData("0.01", "0.01")]
    public void Body_WritesThePriceWithTwoDecimals(string price, string expected)
    {
        var body = JsonSerializer.Serialize(TrendyolGoPriceClient.BuildBody(Connection(), "16990", decimal.Parse(price, System.Globalization.CultureInfo.InvariantCulture)));

        Assert.Equal($$"""{"items":[{"restaurantId":244893,"productId":16990,"sellingPrice":{{expected}}}]}""", body);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("STORE-1")]
    [InlineData("244893a")]
    [InlineData("-244893")]
    [InlineData("1234567890123456789")]
    public async Task Submit_WithoutAWholeNumberStoreId_SendsNothing(string storeId)
    {
        var handler = new CountingHandler(_ => Json(HttpStatusCode.OK, "{}"));
        var client = Create(handler);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => client.SubmitProductPriceAsync(Connection(storeId), "16990", 261m, Ct));

        Assert.Equal(0, handler.Requests);
    }

    [Fact]
    public async Task Submit_WithoutASupplierId_SendsNothing_AndDoesNotFallBackToTheStore()
    {
        var handler = new CountingHandler(_ => Json(HttpStatusCode.OK, "{}"));
        var client = Create(handler);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitProductPriceAsync(Connection(supplier: " "), "16990", 261m, Ct));

        Assert.Equal(0, handler.Requests);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("260.001")]
    public async Task Submit_AnInvalidPrice_SendsNothing(string price)
    {
        var handler = new CountingHandler(_ => Json(HttpStatusCode.OK, "{}"));
        var client = Create(handler);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.SubmitProductPriceAsync(Connection(), "16990", decimal.Parse(price, System.Globalization.CultureInfo.InvariantCulture), Ct));

        Assert.Equal(0, handler.Requests);
    }

    [Theory]
    [InlineData("mock-product-1")]
    [InlineData("16990/../1")]
    [InlineData("")]
    public async Task Submit_AProductIdThatIsNotAWholeNumber_SendsNothing(string productId)
    {
        var handler = new CountingHandler(_ => Json(HttpStatusCode.OK, "{}"));
        var client = Create(handler);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => client.SubmitProductPriceAsync(Connection(), productId, 261m, Ct));

        Assert.Equal(0, handler.Requests);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"batchRequestId":""}""")]
    [InlineData("""{"batchRequestId":"has/slash"}""")]
    [InlineData("not json")]
    public async Task Submit_AcceptedWithoutAUsableRequestId_IsASuccessWithoutReference(string answer)
    {
        var client = Create(new CountingHandler(_ => Json(HttpStatusCode.OK, answer)));

        var result = await client.SubmitProductPriceAsync(Connection(), "16990", 261m, Ct);

        Assert.True(result.Call.IsSuccess);
        Assert.Null(result.RequestId);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, PlatformCallOutcome.Rejected)]
    [InlineData(HttpStatusCode.Unauthorized, PlatformCallOutcome.AuthFailed)]
    [InlineData(HttpStatusCode.TooManyRequests, PlatformCallOutcome.Throttled)]
    [InlineData(HttpStatusCode.Conflict, PlatformCallOutcome.Conflict)]
    [InlineData(HttpStatusCode.ServiceUnavailable, PlatformCallOutcome.Unknown)]
    public async Task Submit_PassesTheClassificationOn_AndKeepsNoRequestId(HttpStatusCode status, PlatformCallOutcome expected)
    {
        var handler = new CountingHandler(_ => Json(status, $$"""{"batchRequestId":"{{RequestId}}"}"""));
        var client = Create(handler);

        var result = await client.SubmitProductPriceAsync(Connection(), "16990", 261m, Ct);

        Assert.Equal(expected, result.Call.Outcome);
        Assert.Null(result.RequestId);
        Assert.Equal(1, handler.Requests);
    }

    // ---- The batch request read ----

    [Theory]
    [InlineData("""{"status":"COMPLETED","itemCount":1,"failedItemCount":0,"items":[{"requestItem":{"restaurantId":244893,"productId":16990,"sellingPrice":261.0},"status":"SUCCESS","failureReasons":[]}]}""",
        PlatformPriceRequestProgress.Completed, PlatformPriceItemOutcome.Succeeded, 0)]
    [InlineData("""{"status":"COMPLETED","items":[{"requestItem":{"request":{"restaurantId":"244893","productId":"16990"}},"status":"SUCCESS"}]}""",
        PlatformPriceRequestProgress.Completed, PlatformPriceItemOutcome.Succeeded, 0)]
    [InlineData("""{"status":"COMPLETED","items":[{"requestItem":{"restaurantId":244893,"productId":16990},"status":"FAILED","failureReasons":["Ürün bulunamadı",{"code":"X"}]}]}""",
        PlatformPriceRequestProgress.Completed, PlatformPriceItemOutcome.Failed, 2)]
    [InlineData("""{"status":"IN_PROGRESS","items":[]}""",
        PlatformPriceRequestProgress.InProgress, PlatformPriceItemOutcome.Missing, 0)]
    [InlineData("""{"status":"COMPLETED","items":[{"requestItem":{"restaurantId":999999,"productId":16990},"status":"SUCCESS"}]}""",
        PlatformPriceRequestProgress.Completed, PlatformPriceItemOutcome.Missing, 0)]
    [InlineData("""{"status":"COMPLETED","items":[{"requestItem":{"restaurantId":244893,"productId":1},"status":"SUCCESS"}]}""",
        PlatformPriceRequestProgress.Completed, PlatformPriceItemOutcome.Missing, 0)]
    [InlineData("""{"status":"SOMETHING_NEW","items":[{"requestItem":{"productId":16990},"status":"WAITING"}]}""",
        PlatformPriceRequestProgress.Unknown, PlatformPriceItemOutcome.Unknown, 0)]
    public async Task ReadRequest_MapsTheProductsItemOnTheConnectionsStore(
        string answer,
        PlatformPriceRequestProgress progress,
        PlatformPriceItemOutcome item,
        int failures)
    {
        var sent = new ConcurrentQueue<HttpRequestMessage>();
        var client = Create(new CountingHandler(request =>
        {
            sent.Enqueue(request);
            return Json(HttpStatusCode.OK, answer);
        }));

        var result = await client.ReadPriceRequestAsync(Connection(), RequestId, "16990", Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(new PlatformPriceRequestState(progress, item, failures), result.Value);
        var request = Assert.Single(sent);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(BatchPath + RequestId, request.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task ReadRequest_PassesAFailedReadOn()
    {
        var client = Create(new CountingHandler(_ => Json(HttpStatusCode.NotFound, """{"error":"not found"}""")));

        var result = await client.ReadPriceRequestAsync(Connection(), RequestId, "16990", Ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(PlatformCallOutcome.Rejected, result.Outcome);
    }

    [Fact]
    public async Task ReadRequest_RefusesAnUnusableRequestId_BeforeSending()
    {
        var handler = new CountingHandler(_ => Json(HttpStatusCode.OK, "{}"));
        var client = Create(handler);

        await Assert.ThrowsAsync<ArgumentException>(() => client.ReadPriceRequestAsync(Connection(), "../stores", "16990", Ct));

        Assert.Equal(0, handler.Requests);
    }

    // ---- Composition ----

    [Fact]
    public async Task MockMode_OneInstanceIsTheMenuAndThePriceClient_AndTheMenuShowsTheWrittenPrice()
    {
        await using var services = Services("Mock", new Uri("https://trendyol.example/"));
        var price = Assert.Single(services.GetServices<IPlatformProductPriceClient>());
        var menu = Assert.Single(services.GetServices<IPlatformMenuClient>());
        Assert.Same(menu, price);
        var connection = Connection("mock-store");
        var before = await menu.ReadMenuAsync(connection, Ct);
        var product = before.Value!.Products[0];

        var submission = await price.SubmitProductPriceAsync(connection, product.Id, 123.45m, Ct);
        var report = await price.ReadPriceRequestAsync(connection, submission.RequestId!, product.Id, Ct);
        var after = await menu.ReadMenuAsync(connection, Ct);

        Assert.IsType<MockTrendyolYemekMenuClient>(price);
        Assert.Equal(PlatformPriceItemOutcome.Succeeded, report.Value!.Item);
        Assert.Equal(123.45m, after.Value!.Products.Single(p => p.Id == product.Id).Price);
        Assert.Equal(before.Value.Products[1].Price, after.Value.Products[1].Price);
    }

    // ---- Helpers ----

    private static ServiceProvider RealModeServices(Uri baseAddress) => Services("Real", baseAddress);

    private static ServiceProvider Services(string mode, Uri baseAddress)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Platforms:ProviderMode"] = mode,
                ["ConnectionStrings:CentralDb"] = "Server=unused;Database=unused",
                ["Platform:TrendyolGo:BaseUrl"] = baseAddress.AbsoluteUri,
                ["Platform:Yemeksepeti:BaseUrl"] = baseAddress.AbsoluteUri
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWaslaInfrastructure(configuration);
        services.AddSingleton<ISecretManager, PassthroughSecrets>();
        return services.BuildServiceProvider();
    }

    private static TrendyolGoPriceClient Create(HttpMessageHandler handler)
    {
        var clock = new LimiterClock();
        var transport = new TrendyolGoStoreMenuTransport(
            () => new HttpClient(handler, disposeHandler: false)
            {
                BaseAddress = new Uri("https://trendyol.example/"),
                Timeout = TimeSpan.FromSeconds(15)
            },
            Options.Create(new TrendyolGoOptions { AgentName = "Wasla", BaseUrl = "https://trendyol.example/" }),
            new TrendyolGoDeploymentApiRouter(),
            NullLogger<TrendyolGoStoreMenuTransport>.Instance,
            clock,
            clock.Limiter(TrendyolRequestRateLimiter.DefaultPermitLimit),
            clock.Limiter(TrendyolRequestRateLimiter.DefaultPermitLimit));
        return new TrendyolGoPriceClient(transport, NullLogger<TrendyolGoPriceClient>.Instance);
    }

    private static ProviderConnectionContext Connection(string store = "244893", string supplier = "5631085") =>
        new(
            Guid.NewGuid(),
            ProviderPlatform.TrendyolYemek,
            store,
            supplier,
            "executor@example.invalid",
            isActive: true,
            new FixedCredentials());

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class FixedCredentials : IProviderCredentialSource
    {
        public Task<ProviderCredentials> GetCredentialsAsync(CancellationToken ct) => Task.FromResult(new ProviderCredentials("key-1", "secret-1"));
    }

    private sealed class CountingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return Task.FromResult(responder(request));
        }
    }
}
