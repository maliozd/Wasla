using System.Net;
using System.Net.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Platform;
using Wasla.Integrations.Platform;
using Wasla.Application.Abstractions.Security;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Diagnostics;
using Wasla.Integrations.Diagnostics;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Integrations.Platform.TrendyolGo;
using Wasla.Integrations.Platform.Yemeksepeti;
using Wasla.Infrastructure.Sync;
using Wasla.UnitTests.Platform;

namespace Wasla.UnitTests.Diagnostics;

public sealed class ProviderFailureLoggingTests
{
    private const string SensitiveBody =
        "{\"customerName\":\"Ali Veli\",\"phone\":\"5551112233\",\"address\":\"Secret Street 5\",\"client_secret\":\"super-secret\"}";

    [Fact]
    public async Task TrendyolFailure_DoesNotLogOrThrowResponseBody()
    {
        var logger = new CollectingLogger<TrendyolGoFoodPlatformClient>();
        var client = new TrendyolGoFoodPlatformClient(
            new HttpClient(new FixedHandler(HttpStatusCode.BadRequest, SensitiveBody))
            {
                BaseAddress = new Uri("https://trendyol.example/")
            },
            Options.Create(new TrendyolGoOptions { AgentName = "Wasla", BaseUrl = "https://trendyol.example/" }),
                        new TrendyolGoDeploymentApiRouter(),
            logger,
            new Wasla.UnitTests.Platform.LimiterClock().Limiter(),
            TimeProvider.System);

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(() =>
            client.FetchOrdersAsync(Connection().AsProviderContext(new PassthroughSecrets()), LastHour(), CancellationToken.None));

        AssertSafe(ex, logger.Entries);
        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Equal("FetchOrders", ex.Operation);
    }

    [Fact]
    public async Task YemeksepetiTokenFailure_DoesNotLogOrThrowResponseBody()
    {
        var logger = new CollectingLogger<YemeksepetiFoodPlatformClient>();
        var failing = CreateYemeksepeti(logger, _ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(SensitiveBody)
        });

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(() =>
            failing.AcceptOrderAsync(Connection().AsProviderContext(new PassthroughSecrets()), YemeksepetiOrder(), preparationMinutes: 0, CancellationToken.None));

        AssertSafe(ex, logger.Entries);
        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.Equal("Token", ex.Operation);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("Operation=Token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task YemeksepetiStatusUpdateFailure_DoesNotLogOrThrowResponseBody()
    {
        var logger = new CollectingLogger<YemeksepetiFoodPlatformClient>();
        var failing = CreateYemeksepeti(logger, request => IsLogin(request)
            ? Login()
            : new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(SensitiveBody) });

        var ex = await Assert.ThrowsAsync<ProviderRequestException>(() =>
            failing.RejectOrderAsync(Connection().AsProviderContext(new PassthroughSecrets()), YemeksepetiOrder(), reasonId: 1, CancellationToken.None));

        AssertSafe(ex, logger.Entries);
        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Equal("RejectOrder", ex.Operation);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning
                                                 && entry.Message.Contains("Operation=RejectOrder", StringComparison.Ordinal)
                                                 && entry.Message.Contains("StatusCode=400", StringComparison.Ordinal));
    }

    /// <summary>
    /// Yemeksepeti no longer fetches orders (WAS-306): the success path that makes requests is a status update. It logs
    /// nothing at Warning or above, nothing from the response body and nothing from the stored order (customer data).
    /// </summary>
    [Fact]
    public async Task YemeksepetiSuccessfulAccept_LogsNoWarningNorResponseOrOrderContent()
    {
        var logger = new CollectingLogger<YemeksepetiFoodPlatformClient>();
        var succeeding = CreateYemeksepeti(logger, request => IsLogin(request)
            ? Login()
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"message\":\"Order status successfully changed.\",\"customerName\":\"Ali Veli\",\"phone\":\"5551112233\"}")
            });
        var callback = YemeksepetiTestOrders.CallbackUrl(YemeksepetiBaseAddress).AbsoluteUri;
        var order = new ProviderOrderReference(
            "ys-1",
            $$$"""{"token":"ys-1","expeditionType":"pickup","customer":{"firstName":"Ali Veli","mobilePhone":"5551112233"},"callbackUrls":{"orderAcceptedUrl":"{{{callback}}}","orderRejectedUrl":"{{{callback}}}"}}""");

        await succeeding.AcceptOrderAsync(Connection().AsProviderContext(new PassthroughSecrets()), order, preparationMinutes: 15, CancellationToken.None);

        Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Warning);
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("5551112233", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("Ali Veli", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("successfully changed", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("yemeksepeti-token", StringComparison.Ordinal));
    }

    [Fact]
    public void SanitizeErrorMessage_DropsProviderBodyAndCredentialFragments()
    {
        var sanitized = OrderSyncService.SanitizeErrorMessage(new HttpRequestException(
            "TrendyolGo fetch failed: 400 BadRequest token=abc123 Body: {\"phone\":\"5551112233\",\"name\":\"Ali Veli\"}"));

        Assert.DoesNotContain("5551112233", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("Ali Veli", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123", sanitized, StringComparison.Ordinal);
        Assert.Contains("token=[redacted]", sanitized, StringComparison.Ordinal);
        Assert.Contains("400", sanitized, StringComparison.Ordinal);
    }

    private static void AssertSafe(Exception exception, IReadOnlyList<CollectedLog> entries)
    {
        Assert.DoesNotContain("5551112233", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Ali Veli", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret Street", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Body:", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.All(entries, entry =>
        {
            Assert.DoesNotContain("5551112233", entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("Ali Veli", entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("super-secret", entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(SensitiveBody, entry.Message, StringComparison.Ordinal);
        });
    }

    private static YemeksepetiFoodPlatformClient CreateYemeksepeti(
        ILogger<YemeksepetiFoodPlatformClient> logger,
        Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var http = new HttpClient(new FixedHandler(responder))
        {
            BaseAddress = YemeksepetiBaseAddress
        };
        return new YemeksepetiFoodPlatformClient(
            new SingleClientFactory(http),
            Options.Create(new YemeksepetiOptions
            {
                BaseUrl = YemeksepetiBaseAddress.AbsoluteUri,
                TokenPath = YemeksepetiTestOrders.LoginPath
            }),
            logger);
    }

    private static readonly Uri YemeksepetiBaseAddress = new("https://yemeksepeti.example/");

    private static ProviderOrderReference YemeksepetiOrder() => YemeksepetiTestOrders.Order(YemeksepetiBaseAddress);

    private static bool IsLogin(HttpRequestMessage request) =>
        request.RequestUri?.AbsolutePath == YemeksepetiTestOrders.LoginPath;

    private static HttpResponseMessage Login() =>
        new(HttpStatusCode.OK) { Content = new StringContent(YemeksepetiTestOrders.LoginBody("yemeksepeti-token")) };

    private static OrderFetchWindow LastHour()
    {
        var now = DateTime.UtcNow;
        return new OrderFetchWindow(now.AddHours(-1), now);
    }

    private static PlatformConnection Connection() => new()
    {
        Platform = FoodPlatform.TrendyolYemek,
        StoreId = "store-1",
        SupplierId = "chain-1",
        ExecutorEmail = "executor@example.invalid",
        EncryptedApiKey = "client-id",
        EncryptedApiSecret = "client-secret",
        IsActive = true,
        SyncIntervalSeconds = 0
    };

    private sealed class PassthroughSecrets : ISecretManager
    {
        public Task<(string EncryptedBase64, int KeyVersion)> EncryptAsync(string plaintext, CancellationToken ct) =>
            Task.FromResult((plaintext, 1));

        public Task<string> DecryptAsync(string encryptedBase64, int keyVersion, CancellationToken ct) =>
            Task.FromResult(encryptedBase64);
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class FixedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public FixedHandler(HttpStatusCode statusCode, string body)
            : this(_ => new HttpResponseMessage(statusCode) { Content = new StringContent(body) })
        {
        }

        public FixedHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }
}
