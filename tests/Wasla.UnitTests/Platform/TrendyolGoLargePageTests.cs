using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Platform.TrendyolGo;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// A page of orders is read while it is still arriving once it is larger than the reader's first buffer (16 KB, about six
/// orders). A tolerant field that can only be read from a complete answer then fails the whole page, and with it every
/// order and status change of the restaurant, as on the stage API on 2026-12-28. So every tolerant field is read here from
/// a large page, with every kind of value it does not expect, through the client and its stream. Synthetic values only.
/// </summary>
public sealed class TrendyolGoLargePageTests
{
    private const string Supplier = "900001";
    private const string Store = "900002";
    private const int Orders = 40;

    private static readonly OrderFetchWindow Window = new(
        new DateTime(2026, 11, 3, 8, 0, 0, DateTimeKind.Utc),
        new DateTime(2026, 11, 3, 9, 0, 0, DateTimeKind.Utc));

    /// <summary>One field for each tolerant reader, with the value a normal order has.</summary>
    private static readonly Dictionary<string, string> Usual = new()
    {
        ["isCourierNearby"] = "false",
        ["estimatedPickupTimeMin"] = "0",
        ["supplierId"] = Supplier,
        ["pinCode"] = "\"900000482\"",
        ["price"] = "12.5"
    };

    public static TheoryData<string, string> OddValues()
    {
        var data = new TheoryData<string, string>();
        foreach (var field in Usual.Keys)
        {
            foreach (var value in new[] { "false", "null", """{"a":{"b":[1,2]}}""", """[1,{"a":"x"}]""" })
                data.Add(field, value);
        }

        return data;
    }

    [Fact]
    public async Task AnOrdinaryLargePage_IsReadToItsLastOrder() => await AssertEveryOrderIsReadAsync(Usual);

    [Theory]
    [MemberData(nameof(OddValues))]
    public async Task AnUnexpectedValue_NeverHoldsTheOtherOrdersBack(string field, string value) =>
        await AssertEveryOrderIsReadAsync(new Dictionary<string, string>(Usual) { [field] = value });

    /// <summary>The value alone is larger than the buffer.</summary>
    [Fact]
    public async Task AVeryLargeUnexpectedValue_IsPassedOver() =>
        await AssertEveryOrderIsReadAsync(new Dictionary<string, string>(Usual) { ["isCourierNearby"] = $$"""{"a":"{{new string('x', 40_000)}}"}""" }, orders: 3);

    private static async Task AssertEveryOrderIsReadAsync(Dictionary<string, string> values, int orders = Orders)
    {
        var page = $$"""{"page":0,"size":50,"totalPages":1,"totalCount":{{orders}},"content":[{{string.Join(',', Enumerable.Range(1, orders).Select(n => Order(n, values)))}}]}""";
        Assert.True(page.Length > 16 * 1024, "The page fits into the first buffer, so it proves nothing.");

        var read = await Client(page).FetchOrdersAsync(Connection(), Window, TestContext.Current.CancellationToken);

        Assert.Equal(Enumerable.Range(1, orders).Select(n => $"pkg-{n}"), read.Select(o => o.ExternalOrderId).OrderBy(id => int.Parse(id[4..])));
        Assert.All(read, o => Assert.Equal("Synthetic Menu", Assert.Single(o.Items).ProductName));
    }

    private static string Order(int n, Dictionary<string, string> values) => $$"""
        {
          "id": "pkg-{{n}}",
          "supplierId": {{values["supplierId"]}},
          "storeId": {{Store}},
          "orderCode": "C{{n}}",
          "orderNumber": "98765{{n}}",
          "packageCreationDate": 1793696000000,
          "packageModificationDate": 1793696060000,
          "packageStatus": "Created",
          "totalPrice": 145,
          "estimatedPickupTimeMin": {{values["estimatedPickupTimeMin"]}},
          "isCourierNearby": {{values["isCourierNearby"]}},
          "address": { "pinCode": {{values["pinCode"]}} },
          "lines": [
            {
              "price": 145, "unitSellingPrice": 145,
              "items": [ { "packageItemId": "1000{{n}}", "lineItemId": {{20000 + n}}, "isCancelled": false } ],
              "name": "Synthetic Menu",
              "modifierProducts": [ { "name": "Synthetic Choice", "price": {{values["price"]}}, "modifierProducts": [], "extraIngredients": [], "removedIngredients": [] } ],
              "extraIngredients": [], "removedIngredients": []
            }
          ]
        }
        """;

    private static ProviderConnectionContext Connection() =>
        new(Guid.NewGuid(), ProviderPlatform.TrendyolYemek, Store, Supplier, "executor@example.invalid", isActive: true, new FakeCredentials());

    private static TrendyolGoFoodPlatformClient Client(string page)
    {
        var options = new TrendyolGoOptions { AgentName = "WaslaTest", BaseUrl = "https://trendyol-go.example.invalid" };
        var clock = new LimiterClock();
        return new TrendyolGoFoodPlatformClient(
            new HttpClient(new StreamingHandler(page)) { BaseAddress = new Uri(options.BaseUrl) },
            Options.Create(options),
            new TrendyolGoDeploymentApiRouter(),
            NullLogger<TrendyolGoFoodPlatformClient>.Instance,
            clock.Limiter(),
            clock);
    }

    private sealed class StreamingHandler(string page) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(page)));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class FakeCredentials : IProviderCredentialSource
    {
        public Task<ProviderCredentials> GetCredentialsAsync(CancellationToken ct) =>
            Task.FromResult(new ProviderCredentials("fake-key", "fake-secret"));
    }
}
