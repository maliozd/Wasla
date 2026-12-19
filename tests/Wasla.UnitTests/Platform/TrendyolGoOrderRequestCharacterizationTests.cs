using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Platform.TrendyolGo;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// Pins every request the Trendyol GO order client sends: method, full URL with its query, every request and content
/// header in order, and the body bytes. Written when WAS-266 moved the order client's request building into
/// <c>TrendyolGoRequests</c> so the store and menu calls share it; the same file passes on the commit before that move.
/// Every value is synthetic and the handler is a stub, so no request leaves the process.
/// </summary>
public sealed class TrendyolGoOrderRequestCharacterizationTests
{
    private const string BaseUrl = "https://trendyol-go.example.invalid";
    private const string Supplier = "900001";
    private const string Store = "900002";
    private const string Executor = "executor-characterization@example.invalid";
    private const string AgentName = "WaslaTest";
    private const string PackageId = "pkg-characterization-1";

    // Base64 of "fake-char-api-key:fake-char-api-secret", written out so a change in how the pair is encoded fails.
    private const string ExpectedAuthorization = "Basic ZmFrZS1jaGFyLWFwaS1rZXk6ZmFrZS1jaGFyLWFwaS1zZWNyZXQ=";

    private const string ExpectedStatuses = "Created,Picking,Invoiced,Cancelled,UnSupplied,Shipped,Delivered";

    // 2026-11-03 08:00 and 09:00 UTC in Unix milliseconds.
    private static readonly OrderFetchWindow Window = new(
        new DateTime(2026, 11, 3, 8, 0, 0, DateTimeKind.Utc),
        new DateTime(2026, 11, 3, 9, 0, 0, DateTimeKind.Utc));
    private const string WindowQuery = "packageModificationStartDate=1793692800000&packageModificationEndDate=1793696400000";

    private static readonly string[] JsonContentHeaders = ["Content-Type: application/json; charset=utf-8"];

    private readonly List<SentRequest> _sent = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FetchOrders_SendsOneGetPerPage_WithTheDocumentedQuery()
    {
        var client = Client((request, index) => index switch
        {
            0 => Json(Page(0, totalPages: 2, "pkg-a")),
            _ => Json(Page(1, totalPages: 2, "pkg-b"))
        });

        var orders = await client.FetchOrdersAsync(Connection(), Window, Ct);

        Assert.Equal(["pkg-a", "pkg-b"], orders.Select(o => o.ExternalOrderId));
        Assert.Equal(2, _sent.Count);
        for (var page = 0; page < 2; page++)
        {
            AssertSent(
                _sent[page],
                "GET",
                $"{BaseUrl}/integrator/order/meal/suppliers/{Supplier}/packages?packageStatuses={ExpectedStatuses}&size=50&page={page}&storeId={Store}&{WindowQuery}",
                userAgentSupplier: Supplier,
                body: null);
        }
    }

    [Fact]
    public async Task FetchOrders_WithoutASupplierId_UsesTheTrimmedStoreId_AndEscapesTheStoreIdInTheQuery()
    {
        var client = Client((_, _) => Json(EmptyPage));

        await client.FetchOrdersAsync(Connection(storeId: " 900003 ", supplierId: null), Window, Ct);

        var request = Assert.Single(_sent);
        AssertSent(
            request,
            "GET",
            $"{BaseUrl}/integrator/order/meal/suppliers/900003/packages?packageStatuses={ExpectedStatuses}&size=50&page=0&storeId=%20900003%20&{WindowQuery}",
            userAgentSupplier: "900003",
            body: null);
    }

    [Fact]
    public async Task FetchOrders_WithoutAStoreId_SendsNoStoreIdParameter()
    {
        var client = Client((_, _) => Json(EmptyPage));

        await client.FetchOrdersAsync(Connection(storeId: ""), Window, Ct);

        AssertSent(
            Assert.Single(_sent),
            "GET",
            $"{BaseUrl}/integrator/order/meal/suppliers/{Supplier}/packages?packageStatuses={ExpectedStatuses}&size=50&page=0&{WindowQuery}",
            userAgentSupplier: Supplier,
            body: null);
    }

    [Fact]
    public async Task FetchOrders_ForAConnectionTheRouterSendsElsewhere_UsesThatApiWithTheSamePathAndQuery()
    {
        var client = Client((_, _) => Json(EmptyPage), new FixedApiRouter(new Uri("https://routed-api.example.invalid/base/")));

        await client.FetchOrdersAsync(Connection(), Window, Ct);

        AssertSent(
            Assert.Single(_sent),
            "GET",
            $"https://routed-api.example.invalid/base/integrator/order/meal/suppliers/{Supplier}/packages?packageStatuses={ExpectedStatuses}&size=50&page=0&storeId={Store}&{WindowQuery}",
            userAgentSupplier: Supplier,
            body: null);
    }

    [Fact]
    public async Task FetchOrders_AfterA429_RetriesWithAnIdenticalRequest()
    {
        var client = Client((_, index) =>
        {
            if (index > 0)
                return Json(EmptyPage);
            var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            throttled.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
            return throttled;
        });

        await client.FetchOrdersAsync(Connection(), Window, Ct);

        Assert.Equal(2, _sent.Count);
        foreach (var request in _sent)
        {
            AssertSent(
                request,
                "GET",
                $"{BaseUrl}/integrator/order/meal/suppliers/{Supplier}/packages?packageStatuses={ExpectedStatuses}&size=50&page=0&storeId={Store}&{WindowQuery}",
                userAgentSupplier: Supplier,
                body: null);
        }
    }

    [Fact]
    public async Task AcceptOrder_PutsPicked_WithThePackageAndPreparationTime()
    {
        var client = Client((_, _) => Json(""));

        await client.AcceptOrderAsync(Connection(), PackageId, 15, Ct);

        AssertSent(
            Assert.Single(_sent),
            "PUT",
            $"{BaseUrl}/integrator/order/meal/suppliers/{Supplier}/packages/picked",
            userAgentSupplier: Supplier,
            body: $$"""{"packageId":"{{PackageId}}","preparationTime":15}""");
    }

    [Fact]
    public async Task MarkInvoiced_PutsInvoiced_WithThePackageAndTheCurrentTime()
    {
        var client = Client((_, _) => Json(""));

        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await client.MarkInvoicedAsync(Connection(), PackageId, Ct);
        var after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var request = Assert.Single(_sent);
        AssertSent(
            request,
            "PUT",
            $"{BaseUrl}/integrator/order/meal/suppliers/{Supplier}/packages/invoiced",
            userAgentSupplier: Supplier,
            body: $$"""{"packageId":"{{PackageId}}","actualDate":<now>}""",
            nowRange: (before, after));
    }

    [Fact]
    public async Task MarkShipped_PutsManualShipped_ForThePackage_WithTheCurrentTime()
    {
        var client = Client((_, _) => Json(""));

        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await client.MarkShippedAsync(Connection(), PackageId, Ct);
        var after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        AssertSent(
            Assert.Single(_sent),
            "PUT",
            $"{BaseUrl}/integrator/order/meal/suppliers/{Supplier}/packages/{PackageId}/manual-shipped",
            userAgentSupplier: Supplier,
            body: """{"actualDate":<now>}""",
            nowRange: (before, after));
    }

    [Fact]
    public async Task MarkDelivered_PutsManualDelivered_ForThePackage_WithTheCurrentTime()
    {
        var client = Client((_, _) => Json(""));

        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await client.MarkDeliveredAsync(Connection(), PackageId, Ct);
        var after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        AssertSent(
            Assert.Single(_sent),
            "PUT",
            $"{BaseUrl}/integrator/order/meal/suppliers/{Supplier}/packages/{PackageId}/manual-delivered",
            userAgentSupplier: Supplier,
            body: """{"actualDate":<now>}""",
            nowRange: (before, after));
    }

    [Fact]
    public async Task RejectOrder_PutsUnsupplied_WithEveryPackageItemIdAndTheReason()
    {
        var client = Client((_, _) => Json(""));
        var stored = $$"""{"id":"{{PackageId}}","lines":[{"items":[{"packageItemId":"11"},{"packageItemId":"12"}]},{"items":[{"packageItemId":"13"}]}]}""";

        await client.RejectOrderAsync(Connection(), new ProviderOrderReference(PackageId, stored), 623, Ct);

        AssertSent(
            Assert.Single(_sent),
            "PUT",
            $"{BaseUrl}/integrator/order/meal/suppliers/{Supplier}/packages/unsupplied",
            userAgentSupplier: Supplier,
            body: $$"""{"packageId":"{{PackageId}}","itemIdList":["11","12","13"],"reasonId":623}""");
    }

    private static void AssertSent(
        SentRequest actual,
        string method,
        string url,
        string userAgentSupplier,
        string? body,
        (long Before, long After)? nowRange = null)
    {
        Assert.Equal(method, actual.Method);
        Assert.Equal(url, actual.Url);
        Assert.Equal(
            [
                $"Authorization: {ExpectedAuthorization}",
                $"x-agentname: {AgentName}",
                $"x-executor-user: {Executor}",
                $"User-Agent: {userAgentSupplier} - {AgentName}"
            ],
            actual.Headers);

        if (body is null)
        {
            Assert.Null(actual.Body);
            Assert.Empty(actual.ContentHeaders);
            return;
        }

        Assert.Equal(JsonContentHeaders, actual.ContentHeaders);
        var sentBody = actual.Body!;
        if (nowRange is { } range)
        {
            var match = Regex.Match(sentBody, "\"actualDate\":(\\d+)");
            Assert.True(match.Success, "The body has no numeric actualDate.");
            var sentNow = long.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            Assert.InRange(sentNow, range.Before, range.After);
            sentBody = sentBody.Replace(match.Value, "\"actualDate\":<now>", StringComparison.Ordinal);
        }

        Assert.Equal(body, sentBody);
    }

    private const string EmptyPage = """{"page":0,"size":50,"totalPages":0,"totalCount":0,"content":[]}""";

    private static string Page(int page, int totalPages, string packageId) => $$"""
        {
          "page": {{page}}, "size": 50, "totalPages": {{totalPages}}, "totalCount": {{totalPages}},
          "content": [
            {
              "id": "{{packageId}}",
              "supplierId": {{Supplier}},
              "storeId": {{Store}},
              "orderCode": "C{{page}}",
              "orderNumber": "98765432{{page}}",
              "packageCreationDate": 1793696000000,
              "packageModificationDate": 1793696060000,
              "packageStatus": "Created",
              "totalPrice": 145,
              "lines": [
                {
                  "price": 145, "unitSellingPrice": 145,
                  "items": [ { "packageItemId": "1000{{page}}", "lineItemId": 2000{{page}}, "isCancelled": false, "coupon": null, "promotions": [] } ],
                  "productId": 203695, "name": "Synthetic Menu",
                  "modifierProducts": [], "extraIngredients": [], "removedIngredients": []
                }
              ]
            }
          ]
        }
        """;

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static ProviderConnectionContext Connection(string storeId = Store, string? supplierId = Supplier) =>
        new(
            new Guid("6f1c2d3e-4b5a-4c6d-8e7f-90a1b2c3d4e5"),
            ProviderPlatform.TrendyolYemek,
            storeId,
            supplierId,
            Executor,
            isActive: true,
            new FakeCredentials());

    private TrendyolGoFoodPlatformClient Client(
        Func<HttpRequestMessage, int, HttpResponseMessage> respond,
        ITrendyolGoApiRouter? router = null)
    {
        var options = new TrendyolGoOptions { AgentName = AgentName, BaseUrl = BaseUrl };
        var clock = new LimiterClock();
        return new TrendyolGoFoodPlatformClient(
            new HttpClient(new RecordingHandler(_sent, respond)) { BaseAddress = new Uri(BaseUrl) },
            Options.Create(options),
            router ?? new TrendyolGoDeploymentApiRouter(),
            NullLogger<TrendyolGoFoodPlatformClient>.Instance,
            clock.Limiter(),
            clock);
    }

    private sealed record SentRequest(
        string Method,
        string Url,
        IReadOnlyList<string> Headers,
        IReadOnlyList<string> ContentHeaders,
        string? Body);

    // Reads everything while the request is alive: the client disposes it after sending. Headers are read without
    // validation, so each value is the text sent on the wire (joined by the header's own separator), not re-parsed.
    private sealed class RecordingHandler(List<SentRequest> sent, Func<HttpRequestMessage, int, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var index = sent.Count;
            sent.Add(new SentRequest(
                request.Method.Method,
                request.RequestUri!.AbsoluteUri,
                request.Headers.NonValidated.Select(h => $"{h.Key}: {h.Value}").ToList(),
                request.Content is null ? [] : request.Content.Headers.NonValidated.Select(h => $"{h.Key}: {h.Value}").ToList(),
                body));
            return respond(request, index);
        }
    }

    private sealed class FakeCredentials : IProviderCredentialSource
    {
        public Task<ProviderCredentials> GetCredentialsAsync(CancellationToken ct) =>
            Task.FromResult(new ProviderCredentials("fake-char-api-key", "fake-char-api-secret"));
    }

    private sealed class FixedApiRouter(Uri api) : ITrendyolGoApiRouter
    {
        public Uri? ApiFor(ProviderConnectionContext connection) => api;
    }
}
