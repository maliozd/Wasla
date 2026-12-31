using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Refunds;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.Integrations.Platform.TrendyolGo;
using Wasla.UnitTests.Demos;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// WAS-379: reading and answering Trendyol GO refund requests as its documentation and one trial on its Stage describe them,
/// through a fake handler. These tests show what Wasla sends and what it does with an answer. Synthetic values.
/// </summary>
public sealed class TrendyolGoRefundClientTests
{
    private const string Supplier = "900001";
    private const string Store = "900002";
    private static readonly DateTime Since = new(2026, 12, 25, 9, 30, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The documented example of a money refund, with invented ids.</summary>
    private const string Money = """
        { "totalElements": 1, "totalPages": 1, "page": 0, "size": 50, "content": [ {
          "id": "request-1", "orderNumber": "98765001", "orderId": 1009000000001, "storeId": 900002, "packageId": "package-1",
          "claimItems": [ {
            "id": "piece-1", "lineItemId": 20001, "status": "Accepted", "note": " Paketten çıkmadı. ",
            "customerClaimItemReason": { "id": 4005, "name": "Eksik ürün", "code": "OTHER" },
            "completionClaimItemReason": { "id": 5026, "reasonText": "Satıcı para iade/ürün telafisi yaptı", "descriptionAvailable": false, "isSellerPaid": true },
            "completionDate": 1798447500000, "price": 43.6, "imageUrls": ["https://photos.example.invalid/1.jpeg"] } ],
          "createdDate": 1798443720000, "type": "Standard", "totalPrice": 43.6, "sellerRefundType": "PAY_BACK" } ] }
        """;

    [Fact]
    public async Task ADocumentedRequest_IsReadWhole()
    {
        var read = await new Fake(_ => Json(Money)).Client().ReadAsync(Connection(), PlatformRefundQuery.Waiting, Ct);

        Assert.True(read.IsSuccess);
        Assert.True(read.Value.Complete);
        var request = Assert.Single(read.Value.Requests);
        Assert.Equal(("request-1", "package-1", "98765001", Store), (request.Id, request.ExternalOrderId, request.OrderNumber, request.StoreId));
        Assert.Equal((43.6m, PlatformRefundSettlement.Money), (request.TotalAmount, request.Settlement));
        Assert.Equal(new DateTime(2026, 12, 28, 7, 42, 0, DateTimeKind.Utc), request.OpenedAtUtc);
        var piece = Assert.Single(request.Items);
        Assert.Equal(("piece-1", "20001", PlatformRefundItemState.Accepted, "Accepted"), (piece.Id, piece.LineItemId, piece.State, piece.PlatformState));
        Assert.Equal((4005, "Eksik ürün", "Paketten çıkmadı.", 43.6m), (piece.ReasonCode, piece.ReasonText, piece.CustomerNote, piece.Amount));
        Assert.Equal((new DateTime(2026, 12, 28, 8, 45, 0, DateTimeKind.Utc), true), (piece.CompletedAtUtc, piece.PaidByRestaurant));
        Assert.Equal(["https://photos.example.invalid/1.jpeg"], piece.PhotoUrls);
        Assert.False(piece.HasPhotosWithoutLink);
    }

    /// <summary>Stage named photos without a host (2026-12-29). Wasla guesses none, and says that they exist.</summary>
    [Theory]
    [InlineData("[]", 0, false)]
    [InlineData("null", 0, false)]
    [InlineData("[null, \" \"]", 0, false)]
    [InlineData("[\"/tgo2/spm/prod/example/1.jpeg\"]", 0, true)]
    [InlineData("[{\"url\":\"https://photos.example.invalid/1.jpeg\"}]", 0, true)]
    [InlineData("[\"https://photos.example.invalid/1.jpeg\", \"/tgo2/spm/prod/example/2.jpeg\"]", 1, true)]
    public async Task APhotoWithoutAWholeAddress_IsRemembered_AndNeverLinked(string addresses, int links, bool withoutLink)
    {
        var answer = Money.Replace("[\"https://photos.example.invalid/1.jpeg\"]", addresses, StringComparison.Ordinal);

        var piece = Assert.Single(Assert.Single((await new Fake(_ => Json(answer)).Client().ReadAsync(Connection(), PlatformRefundQuery.Waiting, Ct)).Value!.Requests).Items);

        Assert.Equal((links, withoutLink), (piece.PhotoUrls.Count, piece.HasPhotosWithoutLink));
    }

    [Theory]
    [InlineData("WaitingInAction", PlatformRefundItemState.WaitingForRestaurant)]
    [InlineData("Unresolved", PlatformRefundItemState.UnderReview)]
    [InlineData("Accepted", PlatformRefundItemState.Accepted)]
    [InlineData("Rejected", PlatformRefundItemState.Rejected)]
    // Only in the documentation's example of a product that is sent again; nothing says who has to act.
    [InlineData("WaitingForSellerRefund", PlatformRefundItemState.Unknown)]
    [InlineData("SomethingNew", PlatformRefundItemState.Unknown)]
    public async Task EveryState_IsTakenAtItsWord_AndAnUnknownOneIsReportedOnce(string status, PlatformRefundItemState expected)
    {
        var log = new RecordingLogger();
        var client = new Fake(_ => Json(Money.Replace("\"status\": \"Accepted\"", $"\"status\": \"{status}\"", StringComparison.Ordinal))).Client(log: log);

        for (var round = 0; round < 3; round++)
        {
            var piece = Assert.Single(Assert.Single((await client.ReadAsync(Connection(), PlatformRefundQuery.Waiting, Ct)).Value!.Requests).Items);
            Assert.Equal((expected, status), (piece.State, piece.PlatformState));
        }

        Assert.Equal(expected == PlatformRefundItemState.Unknown ? 1 : 0, log.Lines.Count(line => line.Contains(status, StringComparison.Ordinal)));
    }

    /// <summary>A resent product, a package that does not exist yet, and links that are not https.</summary>
    [Fact]
    public async Task OtherDocumentedShapes_AreRead()
    {
        var answer = Money
            .Replace("PAY_BACK", "PRODUCT_RESEND", StringComparison.Ordinal)
            .Replace("\"package-1\"", "\"0\"", StringComparison.Ordinal)
            .Replace("[\"https://photos.example.invalid/1.jpeg\"]", "[\"javascript:alert(1)\", \"http://a.example.invalid/2.jpeg\", null, 7]", StringComparison.Ordinal);

        var request = Assert.Single((await new Fake(_ => Json(answer)).Client().ReadAsync(Connection(), PlatformRefundQuery.Waiting, Ct)).Value!.Requests);

        Assert.Equal((PlatformRefundSettlement.ProductSentAgain, (string?)null), (request.Settlement, request.ExternalOrderId));
        Assert.Empty(Assert.Single(request.Items).PhotoUrls);
    }

    /// <summary>
    /// A page larger than the reader's first buffer (16 KB) is read while it is still arriving. A value with another type is
    /// then only missing: it costs neither its request nor the others on the page (the fault of #363 in the order page).
    /// </summary>
    [Theory]
    [InlineData("false")]
    [InlineData("null")]
    [InlineData("""{"a":{"b":[1,2]}}""")]
    [InlineData("""[1,{"a":"x"}]""")]
    [InlineData("\"text\"")]
    [InlineData("-1")]
    public async Task ALargePage_IsReadToItsEnd_WhateverAValueHolds(string odd)
    {
        const int requests = 60;
        var page = $$"""{"totalElements":{{odd}},"totalPages":1,"page":{{odd}},"size":50,"content":[{{string.Join(',', Enumerable.Range(1, requests).Select(Request))}}]}""";
        Assert.True(page.Length > 16 * 1024, "The page fits into the first buffer, so it proves nothing.");

        var read = await new Fake(_ => Streamed(page)).Client().ReadAsync(Connection(), PlatformRefundQuery.Waiting, Ct);

        Assert.True(read.IsSuccess);
        Assert.Equal(Enumerable.Range(1, requests).Select(n => $"request-{n}"), read.Value.Requests.Select(r => r.Id));
        Assert.All(read.Value.Requests, r => Assert.Equal(PlatformRefundItemState.WaitingForRestaurant, r.Items[0].State));
        // Every second request has only odd values where it may.
        Assert.All(read.Value.Requests.Where((_, i) => i % 2 == 0), r => Assert.Equal(10m, r.TotalAmount));

        string Request(int n) => n % 2 == 1
            ? $$"""{"id":"request-{{n}}","orderNumber":"98765{{n}}","storeId":900002,"packageId":"package-{{n}}","claimItems":[{"id":"piece-{{n}}","lineItemId":{{n}},"status":"WaitingInAction","note":"{{new string('n', 200)}}","customerClaimItemReason":{"id":4005,"name":"Eksik ürün"},"completionClaimItemReason":null,"completionDate":null,"price":10,"imageUrls":[]}],"createdDate":1798443720000,"totalPrice":10,"sellerRefundType":"PAY_BACK"}"""
            : $$"""{"id":"request-{{n}}","orderNumber":{{odd}},"storeId":{{odd}},"packageId":{{odd}},"claimItems":[{"id":"piece-{{n}}","lineItemId":{{odd}},"status":"WaitingInAction","note":{{odd}},"customerClaimItemReason":{{odd}},"completionClaimItemReason":{{odd}},"completionDate":{{odd}},"price":{{odd}},"imageUrls":{{odd}}},{{odd}}],"createdDate":{{odd}},"totalPrice":{{odd}},"sellerRefundType":{{odd}}}""";
    }

    /// <summary>What cannot be told apart or shown is passed over; the rest of the page stays.</summary>
    [Fact]
    public async Task ARequestWithoutAnId_OrWithoutAProduct_IsPassedOver()
    {
        var answer = $$"""{"totalPages":1,"content":[{"id":null,"claimItems":[{"id":"x","status":"Accepted"}]},{"id":"empty","claimItems":[]},7,{"id":"kept","claimItems":[{"id":"piece","status":"Accepted"}]}]}""";

        var read = await new Fake(_ => Json(answer)).Client().ReadAsync(Connection(), PlatformRefundQuery.Waiting, Ct);

        Assert.Equal("kept", Assert.Single(read.Value!.Requests).Id);
    }

    [Fact]
    public async Task EachQuery_AsksForTheConnectionsOwnStore_AndOnlyReads()
    {
        var fake = new Fake(_ => Json("""{"totalPages":0,"content":[]}"""));
        var client = fake.Client();

        await client.ReadAsync(Connection(), PlatformRefundQuery.Waiting, Ct);
        await client.ReadAsync(Connection(), PlatformRefundQuery.OpenedSince(Since), Ct);
        await client.ReadAsync(Connection(), PlatformRefundQuery.OfOrder("98 765&x=1"), Ct);

        const string address = "GET /integrator/claim/meal/suppliers/900001/claims?storeId=900002&";
        Assert.Equal(
            [
                address + "itemStatuses=WaitingInAction&page=0&size=50",
                address + $"createdStartDate={new DateTimeOffset(Since).ToUnixTimeMilliseconds()}&page=0&size=50",
                address + "orderNumber=98%20765%26x%3D1&page=0&size=50"
            ],
            fake.Requests);
    }

    [Fact]
    public async Task EveryPage_IsRead_AndAFailedOneFailsTheRead()
    {
        var paged = new Fake(request => Json(Money
            .Replace("\"totalPages\": 1", "\"totalPages\": 3", StringComparison.Ordinal)
            .Replace("request-1", $"request-{Page(request)}", StringComparison.Ordinal)));
        var read = await paged.Client().ReadAsync(Connection(), PlatformRefundQuery.Waiting, Ct);
        Assert.Equal(["request-0", "request-1", "request-2"], read.Value!.Requests.Select(r => r.Id));

        var failing = new Fake(request => Page(request) == 1 ? new HttpResponseMessage(HttpStatusCode.BadGateway) : Json(Money.Replace("\"totalPages\": 1", "\"totalPages\": 3", StringComparison.Ordinal)));
        var failed = await failing.Client().ReadAsync(Connection(), PlatformRefundQuery.Waiting, Ct);
        Assert.Equal((false, PlatformCallOutcome.Unknown), (failed.IsSuccess, failed.Outcome));
        Assert.Null(failed.Value);
    }

    [Fact]
    public async Task AnEndlessList_StopsAtTheCap_AndSaysSo()
    {
        var fake = new Fake(_ => Json(Money.Replace("\"totalPages\": 1", "\"totalPages\": 999", StringComparison.Ordinal)));

        var read = await fake.Client().ReadAsync(Connection(), PlatformRefundQuery.Waiting, Ct);

        Assert.Equal((true, false), (read.IsSuccess, read.Value!.Complete));
        Assert.Equal(TrendyolGoRefundClient.MaxPages, fake.Requests.Count);
    }

    [Theory]
    [InlineData(401, "application/json", PlatformCallOutcome.AuthFailed)]
    [InlineData(404, "text/plain", PlatformCallOutcome.NotSupported)]
    [InlineData(404, "application/json", PlatformCallOutcome.Rejected)]
    [InlineData(429, "application/json", PlatformCallOutcome.Throttled)]
    [InlineData(500, "application/json", PlatformCallOutcome.Unknown)]
    public async Task ARefusedRead_IsClassified_AndNotRepeated(int status, string contentType, PlatformCallOutcome expected)
    {
        var fake = new Fake(_ => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("404 page not found", Encoding.UTF8, contentType) });

        var read = await fake.Client().ReadAsync(Connection(), PlatformRefundQuery.Waiting, Ct);

        Assert.Equal(expected, read.Outcome);
        Assert.Single(fake.Requests);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"content":{"id":"x"}}""")]
    public async Task AnAnswerWithoutAList_IsUnreadable_NeverEmpty(string body)
    {
        var read = await new Fake(_ => Json(body)).Client().ReadAsync(Connection(), PlatformRefundQuery.Waiting, Ct);

        Assert.Equal((PlatformCallOutcome.Unknown, PlatformCallFailure.UnreadableResponse), (read.Outcome, read.Failure));
    }

    /// <summary>One PUT that names exactly the products it is about; the note is the restaurant's, or the reason's own words.</summary>
    [Fact]
    public async Task AnAnswer_NamesItsProducts_AndIsSentOnce()
    {
        var bodies = new List<string>();
        var fake = new Fake(request =>
        {
            bodies.Add(request.Content!.ReadAsStringAsync(Ct).GetAwaiter().GetResult());
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var client = fake.Client();

        Assert.True((await client.AcceptAsync(Connection(), "request 1", ["piece-1", "piece-2"], Ct)).IsSuccess);
        Assert.True((await client.RejectAsync(Connection(), "request-1", ["piece-3"], 5003, " İki kişi kontrol etti. ", Ct)).IsSuccess);
        Assert.True((await client.RejectAsync(Connection(), "request-1", ["piece-4"], 5003, "  ", Ct)).IsSuccess);

        const string address = "PUT /integrator/claim/meal/suppliers/900001/claims/";
        Assert.Equal([address + "request%201/accept", address + "request-1/unresolve", address + "request-1/unresolve"], fake.Requests);
        var sent = bodies.Select(body => System.Text.Json.JsonDocument.Parse(body).RootElement).ToList();
        Assert.Equal(["claimItemIds"], sent[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal(["piece-1", "piece-2"], sent[0].GetProperty("claimItemIds").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal(("piece-3", 5003, "İki kişi kontrol etti."), (sent[1].GetProperty("claimItemIds")[0].GetString(), sent[1].GetProperty("reasonId").GetInt32(), sent[1].GetProperty("note").GetString()));
        Assert.Equal("Gönderdiğim ürünlerde eksik yok.", sent[2].GetProperty("note").GetString());
    }

    [Theory]
    [InlineData(400, "application/json", PlatformCallOutcome.Rejected)]
    [InlineData(401, "application/json", PlatformCallOutcome.AuthFailed)]
    [InlineData(404, "text/plain", PlatformCallOutcome.NotSupported)]
    // It may have been applied: only a read tells.
    [InlineData(408, "application/json", PlatformCallOutcome.Unknown)]
    [InlineData(429, "application/json", PlatformCallOutcome.Throttled)]
    [InlineData(502, "text/html", PlatformCallOutcome.Unknown)]
    public async Task AnAnswerThatFails_IsClassified_AndNeverRepeated(int status, string contentType, PlatformCallOutcome expected)
    {
        var fake = new Fake(_ => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("x", Encoding.UTF8, contentType) });

        Assert.Equal(expected, (await fake.Client().AcceptAsync(Connection(), "request-1", ["piece-1"], Ct)).Outcome);
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task AnAnswerWithoutAProduct_OrWithAnUnknownReason_IsNeverSent()
    {
        var fake = new Fake(_ => new HttpResponseMessage(HttpStatusCode.OK));

        await Assert.ThrowsAsync<ArgumentException>(() => fake.Client().AcceptAsync(Connection(), "request-1", [], Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => fake.Client().RejectAsync(Connection(), "request-1", ["piece-1"], 4005, null, Ct));
        Assert.Empty(fake.Requests);
    }

    /// <summary>A throttled refund read waits alone: the store and menu calls keep their own budgets.</summary>
    [Fact]
    public async Task ARefundRead_HasALimiterOfItsOwn()
    {
        var clock = new LimiterClock();
        var transport = new Fake(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7)) } }).Transport(clock);

        await new TrendyolGoRefundClient(transport, NullLogger<TrendyolGoRefundClient>.Instance).ReadAsync(Connection(), PlatformRefundQuery.Waiting, Ct);

        await transport.StoreLimiter.AcquireAsync(Ct);
        await transport.ProductLimiter.AcquireAsync(Ct);
        Assert.Empty(clock.Waits);
        await transport.ClaimLimiter.AcquireAsync(Ct);
        Assert.Equal([TimeSpan.FromSeconds(7)], clock.Waits);
        Assert.Equal(3, new[] { transport.StoreLimiter, transport.ProductLimiter, transport.ClaimLimiter }.Distinct(ReferenceEqualityComparer.Instance).Count());
    }

    /// <summary>
    /// A throttled family pauses for up to a minute, and the answer is on record from before the wait. One that gets its turn in
    /// time is sent; one that does not is given up unsent, long before a read may settle it.
    /// </summary>
    [Theory]
    [InlineData(20, true)]
    [InlineData(60, false)]
    public async Task AnAnswer_WaitsAShortTimeForItsTurn_AndIsThenGivenUpUnsent(int pauseSeconds, bool isSent)
    {
        var time = new ManualTime();
        var fake = new Fake(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var transport = fake.Transport(time, () => new TrendyolRequestRateLimiter(time));
        var client = new TrendyolGoRefundClient(transport, NullLogger<TrendyolGoRefundClient>.Instance, time);
        transport.ClaimLimiter.Defer(TimeSpan.FromSeconds(pauseSeconds));

        var answer = client.AcceptAsync(Connection(), "request-1", ["piece-1"], Ct);
        time.Advance(TimeSpan.FromSeconds(19));
        Assert.False(answer.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));

        if (isSent)
        {
            Assert.True((await answer.WaitAsync(TimeSpan.FromSeconds(30), Ct)).IsSuccess);
        }
        else
        {
            time.Advance(TimeSpan.FromSeconds(9));
            Assert.False(answer.IsCompleted);
            time.Advance(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answer.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        }

        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(isSent ? 1 : 0, fake.Requests.Count);
        Assert.True(TrendyolGoRefundClient.LongestWaitToAnswer + new TrendyolGoOptions().RequestTimeout < Wasla.Application.Orders.OrderRefundRules.AnswerSettlesAfter);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"lines":[{"name":null,"items":[{"lineItemId":1}]},{"name":"X"},7]}""")]
    public void AStoredOrderThatNamesNothing_GivesNoNames(string stored) =>
        Assert.Empty(new Fake(_ => Json("{}")).Client().ProductNames(stored));

    [Fact]
    public void ProductNames_ComeFromTheStoredOrder_ByLineId()
    {
        var names = new Fake(_ => Json("{}")).Client().ProductNames(
            """{"lines":[{"name":"Künefe","items":[{"lineItemId":20001},{"lineItemId":20002}]},{"name":"Ayran","items":[{"lineItemId":20003}]}]}""");

        Assert.Equal([("20001", "Künefe"), ("20002", "Künefe"), ("20003", "Ayran")], names.OrderBy(n => n.Key).Select(n => (n.Key, n.Value)));
    }

    private static ProviderConnectionContext Connection() =>
        new(Guid.NewGuid(), ProviderPlatform.TrendyolYemek, Store, Supplier, "executor@example.invalid", isActive: true, new FakeCredentials());

    private static int Page(HttpRequestMessage request) =>
        int.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["page"]!, System.Globalization.CultureInfo.InvariantCulture);

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Streamed(string body)
    {
        var content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(body)));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        public TrendyolGoRefundClient Client(LimiterClock? clock = null, ILogger<TrendyolGoRefundClient>? log = null) =>
            new(Transport(clock ?? new LimiterClock()), log ?? NullLogger<TrendyolGoRefundClient>.Instance);

        public TrendyolGoStoreMenuTransport Transport(LimiterClock clock) => Transport(clock, () => clock.Limiter());

        public TrendyolGoStoreMenuTransport Transport(TimeProvider clock, Func<TrendyolRequestRateLimiter> limiter) => new(
            () => new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri("https://trendyol-go.example.invalid") },
            Options.Create(new TrendyolGoOptions { AgentName = "WaslaTest", BaseUrl = "https://trendyol-go.example.invalid" }),
            new TrendyolGoDeploymentApiRouter(),
            NullLogger<TrendyolGoStoreMenuTransport>.Instance,
            clock,
            limiter(),
            limiter(),
            limiter());

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            return Task.FromResult(responder(request));
        }
    }

    private sealed class RecordingLogger : ILogger<TrendyolGoRefundClient>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }

    private sealed class FakeCredentials : IProviderCredentialSource
    {
        public Task<ProviderCredentials> GetCredentialsAsync(CancellationToken ct) => Task.FromResult(new ProviderCredentials("fake-key", "fake-secret"));
    }
}
