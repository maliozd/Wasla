using System.Net;
using System.Text;
using System.Text.Json;
using Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The integrator client against a fake Trendyol GO, in the documented shape of "Webhook Meal Integration" (checked
/// 2027-01-01). Credentials, tokens and secrets are synthetic.
/// </summary>
public sealed class TrendyolGoMealIntegratorClientTests
{
    private const string ApiKey = "fake-seller-key";
    private const string ApiSecret = "fake-seller-secret";
    private const string Token = "fake-integrator-token";
    private const string HeaderSecret = "fake-header-secret";
    private const string Receiver = "https://hooks.example.invalid/webhooks/trendyol-go/meal";
    private const string Path = "/integrator/order/meal/webhook/WaslaMeal";

    private static readonly TrendyolGoSellerCredentials Seller = new(900001, ApiKey, ApiSecret);

    private readonly List<(HttpRequestMessage Request, string? Body)> _requests = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TrendyolGoMealIntegratorClient Client(Func<HttpRequestMessage, HttpResponseMessage>? respond = null, string baseUrl = "https://api.tgoapis.com/", long? userAgentSeller = 900009)
    {
        var handler = new DelegateHandler(request =>
        {
            var body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            _requests.Add((request, body));
            return respond?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.OK);
        });
        return new TrendyolGoMealIntegratorClient(
            new HttpClient(handler) { BaseAddress = new Uri(baseUrl) }, "WaslaTest", "executor@example.invalid", userAgentSeller, "WaslaMeal", Token);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Theory]
    [InlineData("http://api.tgoapis.com")]
    [InlineData("http://stageapi.tgoapis.com")]
    [InlineData("https://api.tgoapis.com/integrator")]
    [InlineData("https://stageapi.tgoapis.com:8443")]
    [InlineData("https://user:pass@api.tgoapis.com")]
    [InlineData("https://api.tgoapis.com/?x=1")]
    [InlineData("https://api.tgoapis.com.evil.example")]
    [InlineData("https://api.trendyol.com")]
    public void AnythingButExactlyOneOfTheTwoApis_IsRefused(string baseUrl)
    {
        Assert.Throws<InvalidOperationException>(() => Client(baseUrl: baseUrl));
    }

    [Theory]
    [InlineData("https://api.tgoapis.com/")]
    [InlineData("https://stageapi.tgoapis.com/")]
    public async Task EveryCall_UsesItsDocumentedPathAndTheToken_AndOnlyTwoUseTheSellersKey(string baseUrl)
    {
        var client = Client(
            request => request.RequestUri!.AbsolutePath.EndsWith("/order/test", StringComparison.Ordinal) ? Json(HttpStatusCode.Created, """{ "orderNumber": "123456" }""")
                : request.RequestUri.AbsolutePath.EndsWith("/token/refresh", StringComparison.Ordinal) ? Json(HttpStatusCode.OK, """{ "token": "fake-next-token" }""")
                : new HttpResponseMessage(HttpStatusCode.OK),
            baseUrl);

        await client.EnableAsync(Ct);
        await client.DisableAsync(Ct);
        await client.UpdateAsync(Receiver, HeaderSecret, Ct);
        Assert.Equal("fake-next-token", await client.RefreshTokenAsync(Ct));
        await client.RemoveSellerAsync(900002, Ct);
        await client.AddSellerAsync(Seller, Ct);
        Assert.Equal("123456", await client.CreateTestOrderAsync(Seller, 1331, Ct));

        Assert.Equal(
            [
                $"PATCH {Path}/enable", $"PATCH {Path}/disable", $"PUT {Path}/update", $"POST {Path}/token/refresh",
                $"PATCH {Path}/seller/remove", $"PATCH {Path}/seller/add", $"POST {Path}/order/test"
            ],
            _requests.Select(r => $"{r.Request.Method} {r.Request.RequestUri!.AbsolutePath}"));
        Assert.All(_requests, r =>
        {
            Assert.Equal(new Uri(baseUrl).Host, r.Request.RequestUri!.Host);
            Assert.Equal("Bearer " + Token, Assert.Single(r.Request.Headers.GetValues("Authorization-int")));
            Assert.Equal("WaslaTest", Assert.Single(r.Request.Headers.GetValues("x-agentname")));
            Assert.Equal("executor@example.invalid", Assert.Single(r.Request.Headers.GetValues("x-executor-user")));
        });
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:{ApiSecret}"));
        Assert.All(_requests[..5], r => Assert.Null(r.Request.Headers.Authorization));
        Assert.All(_requests[5..], r => Assert.Equal(("Basic", basic), (r.Request.Headers.Authorization?.Scheme, r.Request.Headers.Authorization?.Parameter)));
        Assert.Equal("""{"sellerId":900002}""", _requests[4].Body);
        Assert.Equal("""{"sellerId":900001}""", _requests[5].Body);
        Assert.Equal("""{"storeId":1331,"sellerId":900001}""", _requests[6].Body);
        // A call about one seller names it in the User-Agent; the others name the seller they were given.
        Assert.Equal(
            ["900009 - WaslaTest", "900002 - WaslaTest", "900001 - WaslaTest"],
            new[] { 0, 4, 5 }.Select(i => string.Join(' ', _requests[i].Request.Headers.GetValues("User-Agent"))));
    }

    [Fact]
    public async Task Get_KeepsNoSecretOfTheIntegrator()
    {
        var client = Client(_ => Json(HttpStatusCode.OK, $$"""
            {
              "httpConfigs": { "baseUrl": "{{Receiver}}", "timeout": 5000 },
              "sellerIds": [900001, 900001, 900002],
              "eventTypes": { "created": { "destinationUrl": "/created" } },
              "secrets": { "httpHeaders": { "X-Wasla-Webhook-Key": "{{HeaderSecret}}" } },
              "lastModifiedDate": 1734951413945,
              "enabled": false
            }
            """), userAgentSeller: null);

        var view = await client.GetAsync(Ct);

        var (request, _) = Assert.Single(_requests);
        Assert.Equal((HttpMethod.Get, Path), (request.Method, request.RequestUri!.AbsolutePath));
        Assert.Equal("WaslaTest", string.Join(' ', request.Headers.GetValues("User-Agent")));
        Assert.Equal([900001L, 900002L], view.SellerIds);
        Assert.False(view.Enabled);
        Assert.Equal("/created", view.EventDestinations["created"]);
        Assert.False(view.HasPlaceholderSecret);
        Assert.DoesNotContain(HeaderSecret, view.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "httpHeaders": { "x-wasla-webhook-key": "PLACEHOLDER" } }""", true)]
    [InlineData("""{ "httpHeaders": { "X-Wasla-Webhook-Key": "*****" }, "httpQueryParams": null }""", false)]
    [InlineData("""{ "httpHeaders": null }""", false)]
    [InlineData("""{ "httpHeaders": ["PLACEHOLDER"] }""", false)]
    [InlineData("\"hidden\"", false)]
    [InlineData("null", false)]
    public async Task ThePlaceholder_IsRecognised_AndAnyOtherFormOfTheSecretsIsNoProblem(string secrets, bool placeholder)
    {
        var body = $$"""{ "sellerIds": [], "enabled": false, "secrets": {{secrets.Replace("PLACEHOLDER", TrendyolGoMealIntegratorExpectation.PlaceholderHeaderSecret, StringComparison.Ordinal)}} }""";

        Assert.Equal(placeholder, (await Client(_ => Json(HttpStatusCode.OK, body)).GetAsync(Ct)).HasPlaceholderSecret);
    }

    [Fact]
    public async Task Update_SendsTheWholeDocumentedConfiguration()
    {
        await Client().UpdateAsync(Receiver, HeaderSecret, Ct);

        using var json = JsonDocument.Parse(Assert.Single(_requests).Body!);
        Assert.Equal(["httpConfigs", "eventTypes", "secrets"], json.RootElement.EnumerateObject().Select(p => p.Name));
        AssertReceiverConfiguration(json.RootElement, HeaderSecret);
    }

    [Fact]
    public void TheTextForTrendyolGo_IsTheDocumentedCreateBody_AndHoldsNoSecret()
    {
        var text = JsonSerializer.Serialize(TrendyolGoMealIntegratorExpectation.CreateRequest("WaslaMeal", Receiver, 900001));

        using var json = JsonDocument.Parse(text);
        Assert.Equal(["name", "sellerId", "httpConfigs", "eventTypes", "secrets"], json.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("WaslaMeal", json.RootElement.GetProperty("name").GetString());
        Assert.Equal(900001, json.RootElement.GetProperty("sellerId").GetInt64());
        AssertReceiverConfiguration(json.RootElement, TrendyolGoMealIntegratorExpectation.PlaceholderHeaderSecret);
    }

    private static void AssertReceiverConfiguration(JsonElement root, string secret)
    {
        Assert.Equal(Receiver, root.GetProperty("httpConfigs").GetProperty("baseUrl").GetString());
        Assert.Equal(5000, root.GetProperty("httpConfigs").GetProperty("timeout").GetInt32());
        var events = root.GetProperty("eventTypes").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetProperty("destinationUrl").GetString());
        Assert.Equal(TrendyolGoMealWebhookEvents.Documented.Order(), events.Keys.Order());
        Assert.All(events, e => Assert.Equal("/" + e.Key, e.Value));
        Assert.Equal(secret, root.GetProperty("secrets").GetProperty("httpHeaders").GetProperty("X-Wasla-Webhook-Key").GetString());
        Assert.False(root.GetProperty("secrets").TryGetProperty("httpQueryParams", out _));
    }

    [Fact]
    public async Task ARefusal_TellsTheStatus_WithEverySecretRemoved()
    {
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:{ApiSecret}"));
        var client = Client(_ => Json(HttpStatusCode.BadRequest, $$"""{ "errors": [ "echo {{ApiKey}} {{ApiSecret}} {{basic}} {{Token}} {{HeaderSecret}}" ] }"""));

        var add = await Assert.ThrowsAsync<TrendyolGoMealIntegratorException>(() => client.AddSellerAsync(Seller, Ct));
        var update = await Assert.ThrowsAsync<TrendyolGoMealIntegratorException>(() => client.UpdateAsync(Receiver, HeaderSecret, Ct));

        Assert.Equal((400, 400), (add.StatusCode, update.StatusCode));
        foreach (var secret in new[] { ApiKey, ApiSecret, basic, Token })
            Assert.DoesNotContain(secret, add.Message, StringComparison.Ordinal);
        foreach (var secret in new[] { Token, HeaderSecret })
            Assert.DoesNotContain(secret, update.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiKey, Seller.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(basic, Seller.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<html>fake-header-secret</html>")]
    [InlineData("null")]
    [InlineData("""{ "sellerIds": [1] }""")]
    [InlineData("""{ "enabled": true }""")]
    [InlineData("""{ "enabled": true, "sellerIds": ["fake-header-secret"] }""")]
    public async Task AnAnswerThatCannotBeRead_IsNotTakenForARegistration(string body)
    {
        var error = await Assert.ThrowsAsync<TrendyolGoMealIntegratorException>(() => Client(_ => Json(HttpStatusCode.OK, body)).GetAsync(Ct));

        Assert.Null(error.StatusCode);
        Assert.DoesNotContain(HeaderSecret, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoAnswer_IsAnError_AndAStoppedCommandIsNot()
    {
        var unreachable = Client(_ => throw new HttpRequestException("no route to fake-host"));
        var slow = Client(_ => throw new TaskCanceledException());
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();

        Assert.Null((await Assert.ThrowsAsync<TrendyolGoMealIntegratorException>(() => unreachable.GetAsync(Ct))).StatusCode);
        Assert.Null((await Assert.ThrowsAsync<TrendyolGoMealIntegratorException>(() => slow.GetAsync(Ct))).StatusCode);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow.GetAsync(stopped.Token));
    }
}
