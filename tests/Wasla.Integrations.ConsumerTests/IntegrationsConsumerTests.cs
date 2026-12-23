using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Integrations.DependencyInjection;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Platform.Mock;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.Integrations.Platform.TrendyolGo;
using Wasla.Integrations.Platform.Yemeksepeti;

namespace Wasla.Integrations.ConsumerTests;

/// <summary>
/// A host that is not Orders composes the provider library through <see cref="WaslaIntegrationsServiceCollectionExtensions.AddWaslaIntegrations"/>
/// and uses its clients with its own credential source (WAS-233). Real mode runs against a stub handler: no request
/// leaves the process.
/// </summary>
public sealed class IntegrationsConsumerTests
{
    private static readonly OrderFetchWindow Window = new(
        new DateTime(2026, 11, 25, 9, 0, 0, DateTimeKind.Utc),
        new DateTime(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MockMode_RegistersOnlyTheMockClients_AndTheyServeTheConsumer()
    {
        await using var provider = Compose("Mock");

        var clients = provider.GetServices<IFoodPlatformClient>().ToList();
        Assert.Equal(
            [ProviderPlatform.Yemeksepeti, ProviderPlatform.TrendyolYemek],
            clients.Select(c => c.Platform));
        Assert.All(clients, c => Assert.IsAssignableFrom<IMockFoodPlatformClient>(c));
        Assert.Null(provider.GetService<TrendyolRequestRateLimiter>());
        Assert.Null(provider.GetService<IHttpClientFactory>());

        var credentials = new CountingCredentialSource();
        var connection = Connection(ProviderPlatform.TrendyolYemek, credentials);
        var trendyol = clients.Single(c => c.Platform == ProviderPlatform.TrendyolYemek);

        // The mock fails one fetch in ten on purpose, like a provider; ten failures in a row are not expected.
        IReadOnlyCollection<ExternalOrderDto>? orders = null;
        for (var attempt = 0; attempt < 10 && orders is null; attempt++)
        {
            try
            {
                orders = await trendyol.FetchOrdersAsync(connection, Window, Ct);
            }
            catch (HttpRequestException)
            {
            }
        }

        Assert.NotNull(orders);
        Assert.All(orders, o => Assert.Equal(ProviderPlatform.TrendyolYemek, o.Platform));
        Assert.True(credentials.Calls >= 1);

        await trendyol.AcceptOrderAsync(connection, "consumer-order-1", 15, Ct);
    }

    /// <summary>
    /// WAS-266: in Mock mode the consumer gets the Trendyol GO mock branch and menu clients, which keep their state per
    /// connection and make no HTTP call: no HTTP client factory exists to make one. WAS-334 adds the Yemeksepeti mock
    /// branch client beside them.
    /// </summary>
    [Fact]
    public async Task MockMode_ServesBranchAndMenuMocks_AndAReadAfterAWriteReturnsTheWrittenValue()
    {
        await using var provider = Compose("Mock");

        Assert.Null(provider.GetService<IHttpClientFactory>());
        var stores = provider.GetServices<IPlatformStoreClient>().ToList();
        Assert.Equal([ProviderPlatform.Yemeksepeti, ProviderPlatform.TrendyolYemek], stores.Select(s => s.Platform));
        var store = stores.Single(s => s.Platform == ProviderPlatform.TrendyolYemek);
        var menu = Assert.Single(provider.GetServices<IPlatformMenuClient>());
        Assert.Equal(ProviderPlatform.TrendyolYemek, store.Platform);
        Assert.Equal(ProviderPlatform.TrendyolYemek, menu.Platform);
        Assert.Same(store, provider.GetRequiredService<IPlatformStoreClient>());

        var credentials = new CountingCredentialSource();
        var connection = Connection(ProviderPlatform.TrendyolYemek, credentials);

        Assert.True((await store.SetBranchStatusAsync(connection, PlatformBranchStatus.Closed, Ct)).IsSuccess);
        var branch = await store.ReadBranchAsync(connection, Ct);
        Assert.True(branch.IsSuccess);
        Assert.Equal(PlatformBranchStatus.Closed, branch.Value.Status);

        var product = (await menu.ReadMenuAsync(connection, Ct)).Value!.Products.First(p => p.Status == PlatformSaleStatus.Active);
        Assert.True((await menu.SetProductSaleStatusAsync(connection, product.Id, PlatformSaleStatus.Passive, Ct)).IsSuccess);
        var read = await menu.ReadMenuAsync(connection, Ct);
        Assert.Equal(PlatformSaleStatus.Passive, read.Value!.Products.Single(p => p.Id == product.Id).Status);

        Assert.Equal(0, credentials.Calls);
    }

    /// <summary>
    /// WAS-270: Real mode registers the Trendyol GO branch client, one for the process, which reads the consumer's branch
    /// through the Trendyol GO HTTP client with the consumer's credentials. It is the only branch client in Real mode: the
    /// Yemeksepeti one (WAS-334) waits for Delivery Hero's permission (WAS-333).
    /// </summary>
    [Fact]
    public async Task RealMode_RegistersTheTrendyolGoBranchClient_WhichReadsThroughItsOwnHttpClient()
    {
        var requests = new List<HttpRequestMessage>();
        await using var provider = Compose("Real", services =>
            services.AddHttpClient(TrendyolGoFoodPlatformClient.TrendyolGoHttpClientName)
                .AddHttpMessageHandler(() => new StubHandler(requests, StoreList)));

        var stores = provider.GetServices<IPlatformStoreClient>().ToList();
        Assert.Equal([ProviderPlatform.TrendyolYemek], stores.Select(s => s.Platform));
        var store = stores.Single(s => s.Platform == ProviderPlatform.TrendyolYemek);
        Assert.IsNotType<MockTrendyolYemekStoreClient>(store);
        Assert.Equal(ProviderPlatform.TrendyolYemek, store.Platform);
        Assert.Same(store, provider.GetRequiredService<IPlatformStoreClient>());

        var credentials = new CountingCredentialSource();
        var branch = await store.ReadBranchAsync(Connection(ProviderPlatform.TrendyolYemek, credentials), Ct);

        Assert.True(branch.IsSuccess);
        Assert.Equal("store-1", branch.Value.StoreId);
        Assert.Equal(PlatformBranchStatus.Closed, branch.Value.Status);
        var request = Assert.Single(requests);
        Assert.Equal("https://trendyol.consumer.test/integrator/store/meal/suppliers/supplier-1/stores?page=0&size=50", request.RequestUri!.AbsoluteUri);
        Assert.Equal(1, credentials.Calls);
    }

    private const string StoreList = """
        {"restaurants":[{"id":"store-2","workingStatus":"OPEN"},{"id":"store-1","workingStatus":"CLOSED"}],"totalPages":1,"totalElements":2}
        """;

    /// <summary>
    /// WAS-271: Real mode registers the Trendyol GO menu client, which reads through the Trendyol GO named client with the
    /// consumer's credentials. The answer comes from a stub handler.
    /// </summary>
    [Fact]
    public async Task RealMode_TrendyolGo_ReadsTheMenuThroughItsOwnHttpClient()
    {
        var requests = new List<HttpRequestMessage>();
        await using var provider = Compose("Real", services =>
            services.AddHttpClient(TrendyolGoFoodPlatformClient.TrendyolGoHttpClientName)
                .AddHttpMessageHandler(() => new StubHandler(requests, Menu)));

        var menu = Assert.Single(provider.GetServices<IPlatformMenuClient>());
        Assert.Equal(ProviderPlatform.TrendyolYemek, menu.Platform);
        Assert.IsNotType<MockTrendyolYemekMenuClient>(menu);

        var credentials = new CountingCredentialSource();
        var result = await menu.ReadMenuAsync(Connection(ProviderPlatform.TrendyolYemek, credentials), Ct);

        Assert.True(result.IsSuccess);
        var product = Assert.Single(result.Value.Products);
        Assert.Equal(("1", "Adana Kebap", PlatformSaleStatus.Passive, 25m), (product.Id, product.Name, product.Status, product.Price));
        var request = Assert.Single(requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://trendyol.consumer.test/integrator/product/meal/suppliers/supplier-1/stores/store-1/products", request.RequestUri!.AbsoluteUri);
        Assert.Equal(1, credentials.Calls);
    }

    private const string Menu = """
        {"sections":[{"id":10,"name":"Kebaplar","position":1,"status":"ACTIVE","products":[{"id":1,"position":1}]}],"products":[{"id":1,"name":"Adana Kebap","sellingPrice":25,"status":"PASSIVE"}],"ingredients":[],"modifierGroups":[]}
        """;

    [Fact]
    public async Task RealMode_TrendyolGo_FetchesThroughItsOwnHttpClient_WithTheConsumersCredentials()
    {
        var requests = new List<HttpRequestMessage>();
        await using var provider = Compose("Real", services =>
            services.AddHttpClient(TrendyolGoFoodPlatformClient.TrendyolGoHttpClientName)
                .AddHttpMessageHandler(() => new StubHandler(requests, Page)));

        var clients = provider.GetServices<IFoodPlatformClient>().ToList();
        Assert.IsType<YemeksepetiFoodPlatformClient>(clients.Single(c => c.Platform == ProviderPlatform.Yemeksepeti));
        Assert.Equal(2, clients.Count);
        Assert.DoesNotContain(clients, c => c is IMockFoodPlatformClient);
        var trendyol = Assert.IsType<TrendyolGoFoodPlatformClient>(clients.Single(c => c.Platform == ProviderPlatform.TrendyolYemek));
        Assert.NotNull(provider.GetService<TrendyolRequestRateLimiter>());
        Assert.IsType<TrendyolGoDeploymentApiRouter>(provider.GetRequiredService<ITrendyolGoApiRouter>());

        var credentials = new CountingCredentialSource();
        var order = Assert.Single(await trendyol.FetchOrdersAsync(Connection(ProviderPlatform.TrendyolYemek, credentials), Window, Ct));

        Assert.Equal(ProviderPlatform.TrendyolYemek, order.Platform);
        Assert.Equal("p1", order.ExternalOrderId);
        Assert.Equal("Created", order.ExternalStatus);
        Assert.Equal(ProviderPaymentMethod.Unknown, order.PaymentMethod);
        Assert.Equal(ProviderPaymentStatus.Unknown, order.PaymentStatus);

        var request = Assert.Single(requests);
        Assert.Equal("trendyol.consumer.test", request.RequestUri!.Host);
        Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
        Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("consumer-key:consumer-secret")), request.Headers.Authorization.Parameter);
        Assert.Equal(1, credentials.Calls);
    }

    private const string Page = """
        {"page":0,"size":50,"totalPages":1,"totalCount":1,"content":[{"id":"p1","orderNumber":"p1","packageCreationDate":1792141200000,"packageStatus":"Created","totalPrice":10}]}
        """;

    private static ServiceProvider Compose(string mode, Action<IServiceCollection>? configure = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Platforms:ProviderMode"] = mode,
                ["Platform:TrendyolGo:BaseUrl"] = "https://trendyol.consumer.test/",
                ["Platform:TrendyolGo:AgentName"] = "ConsumerTests"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWaslaIntegrations(configuration);
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static ProviderConnectionContext Connection(ProviderPlatform platform, IProviderCredentialSource credentials) =>
        new(Guid.NewGuid(), platform, "store-1", "supplier-1", "executor@example.invalid", isActive: true, credentials);

    private sealed class CountingCredentialSource : IProviderCredentialSource
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<ProviderCredentials> GetCredentialsAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new ProviderCredentials("consumer-key", "consumer-secret"));
        }
    }

    /// <summary>Answers every request itself, so nothing reaches the primary handler or the network.</summary>
    private sealed class StubHandler(List<HttpRequestMessage> requests, string body) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (requests)
                requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
