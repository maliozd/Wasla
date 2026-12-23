using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.Integrations.Platform.Yemeksepeti;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// WAS-334: the Yemeksepeti branch client against a local stand-in for the Delivery Hero POS middleware
/// (<see cref="LoopbackProviderOrigin"/>), over real HTTP. The availability answers follow the middleware API's documented
/// shape (<c>middlewareExternalApi.yaml</c>, "Availability Status GET/PUT"); every value is synthetic. These tests prove
/// Wasla's handling, not the provider contract: nothing is sent to Delivery Hero.
/// </summary>
public sealed class YemeksepetiStoreClientTests : IAsyncLifetime
{
    private const string AvailabilityPath = "/v2/chains/chain-1/remoteVendors/remote-1/availability";

    private LoopbackProviderOrigin _origin = null!;
    private readonly List<TimeSpan> _waits = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _origin = await LoopbackProviderOrigin.StartAsync();

    public async ValueTask DisposeAsync() => await _origin.DisposeAsync();

    // ---- Read ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Read_AddressesTheChainAndRemoteId_WithTheMiddlewareToken_AndMapsTheEntry()
    {
        Answer(get: _ => (200, Entries(Entry("CLOSED_UNTIL", closedReason: "TOO_BUSY_KITCHEN", closedUntil: "2026-12-22T15:30:00Z"))));

        var read = await Client().ReadBranchAsync(Connection(), Ct);

        Assert.True(read.IsSuccess);
        Assert.Equal("remote-1", read.Value.StoreId);
        Assert.Equal(PlatformBranchStatus.Closed, read.Value.Status);
        Assert.Null(read.Value.Name);
        Assert.Null(read.Value.WorkingHours);
        var availability = Assert.IsType<PlatformBranchAvailability>(read.Value.Availability);
        Assert.True(availability.Changeable);
        Assert.Equal(PlatformBranchCloseReason.BusyKitchen, availability.ClosedReason);
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 15, 30, 0, TimeSpan.Zero), availability.ClosedUntil);
        // A reason Wasla has no name for is never offered.
        Assert.Equal([PlatformBranchCloseReason.BusyKitchen, PlatformBranchCloseReason.Other], availability.CloseReasons);
        Assert.Equal(
            [
                new PlatformBranchClosing(PlatformBranchClosingKind.UntilReopened),
                new PlatformBranchClosing(PlatformBranchClosingKind.ForMinutes, 30),
                new PlatformBranchClosing(PlatformBranchClosingKind.ForMinutes, 60)
            ],
            availability.Closings);

        var get = Assert.Single(_origin.Requests, r => r.Method == "GET");
        Assert.Equal(AvailabilityPath, get.Path);
        Assert.Equal($"Bearer {_origin.AccessToken}", get.Header("Authorization"));
    }

    [Theory]
    [InlineData("OPEN", PlatformBranchStatus.Open)]
    [InlineData("CLOSED", PlatformBranchStatus.Closed)]
    [InlineData("CLOSED_TODAY", PlatformBranchStatus.Closed)]
    [InlineData("CLOSED_UNTIL", PlatformBranchStatus.Closed)]
    [InlineData("INACTIVE", PlatformBranchStatus.Unknown)]
    [InlineData("UNKNOWN", PlatformBranchStatus.Unknown)]
    [InlineData("SOMETHING_NEW", PlatformBranchStatus.Unknown)]
    public async Task Read_MapsOnlyOpenAndTheClosedStates_AnythingElseIsUnknown(string state, PlatformBranchStatus expected)
    {
        Answer(get: _ => (200, Entries(Entry(state))));

        var read = await Client().ReadBranchAsync(Connection(), Ct);

        Assert.True(read.IsSuccess);
        Assert.Equal(expected, read.Value.Status);
    }

    [Fact]
    public async Task Read_NotReadyYet_IsReadAgainTwoSecondsApart_InsideOneRead()
    {
        var gets = 0;
        Answer(get: _ => ++gets < 3 ? (204, string.Empty) : (200, Entries(Entry("OPEN"))));

        var read = await Client().ReadBranchAsync(Connection(), Ct);

        Assert.True(read.IsSuccess);
        Assert.Equal(PlatformBranchStatus.Open, read.Value.Status);
        Assert.Equal(3, _origin.Requests.Count(r => r.Method == "GET"));
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)], _waits);
    }

    [Fact]
    public async Task Read_StillNotReadyAfterItsRetries_IsUnknown_NeverOpenOrClosed()
    {
        Answer(get: _ => (204, string.Empty));

        var read = await Client().ReadBranchAsync(Connection(), Ct);

        Assert.False(read.IsSuccess);
        Assert.Equal(PlatformCallOutcome.Unknown, read.Outcome);
        Assert.Equal(204, read.StatusCode);
        Assert.Equal(1 + YemeksepetiStoreClient.NotReadyRetries, _origin.Requests.Count(r => r.Method == "GET"));
    }

    [Fact]
    public async Task Read_WithoutAPlatformEntry_IsStoreNotFound()
    {
        Answer(get: _ => (200, "[]"));

        var read = await Client().ReadBranchAsync(Connection(), Ct);

        Assert.Equal(PlatformCallOutcome.Unknown, read.Outcome);
        Assert.Equal(PlatformCallFailure.StoreNotFound, read.Failure);
    }

    [Theory]
    [InlineData("several")]
    [InlineData("object")]
    [InlineData("text")]
    public async Task Read_ThatIsNotExactlyOneEntry_IsUnreadable_WaslaDoesNotGuessThePlatform(string shape)
    {
        var body = shape switch
        {
            "several" => Entries(Entry("OPEN"), Entry("CLOSED")),
            "object" => Entry("OPEN"),
            _ => "not json"
        };
        Answer(get: _ => (200, body));

        var read = await Client().ReadBranchAsync(Connection(), Ct);

        Assert.Equal(PlatformCallOutcome.Unknown, read.Outcome);
        Assert.Equal(PlatformCallFailure.UnreadableResponse, read.Failure);
    }

    [Theory]
    [InlineData(400, PlatformCallOutcome.Rejected)]
    [InlineData(403, PlatformCallOutcome.AuthFailed)]
    [InlineData(404, PlatformCallOutcome.Rejected)]
    [InlineData(429, PlatformCallOutcome.Throttled)]
    [InlineData(500, PlatformCallOutcome.Unknown)]
    [InlineData(502, PlatformCallOutcome.Unknown)]
    public async Task Read_ClassifiesTheMiddlewaresAnswer(int status, PlatformCallOutcome expected)
    {
        Answer(get: _ => (status, """{"code":"POS_ERROR","message":"synthetic"}"""));

        var read = await Client().ReadBranchAsync(Connection(), Ct);

        Assert.Equal(expected, read.Outcome);
        Assert.Equal(status, read.StatusCode);
    }

    [Fact]
    public async Task Read_Refused401_DropsTheToken_SoTheNextReadLogsInAgain()
    {
        var gets = 0;
        Answer(get: _ => ++gets == 1 ? (401, "{}") : (200, Entries(Entry("OPEN"))));
        var client = Client();

        var refused = await client.ReadBranchAsync(Connection(), Ct);
        var read = await client.ReadBranchAsync(Connection(), Ct);

        Assert.Equal(PlatformCallOutcome.AuthFailed, refused.Outcome);
        Assert.True(read.IsSuccess);
        Assert.Equal(2, _origin.Requests.Count(r => r.Path == YemeksepetiTestOrders.LoginPath));
    }

    [Fact]
    public async Task Read_RefusedLogin_IsAuthFailed_AndNoAvailabilityRequestIsSent()
    {
        _origin.AnswerAsMiddleware(request => request.Path == YemeksepetiTestOrders.LoginPath ? (401, "{}") : null);

        var read = await Client().ReadBranchAsync(Connection(), Ct);

        Assert.Equal(PlatformCallOutcome.AuthFailed, read.Outcome);
        Assert.DoesNotContain(_origin.Requests, r => r.Path == AvailabilityPath);
    }

    [Fact]
    public async Task AConnectionWithoutItsChainCode_IsRefusedBeforeAnyRequest()
    {
        Answer(get: _ => (200, Entries(Entry("OPEN"))));
        var connection = Connection(chainCode: null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Client().ReadBranchAsync(connection, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Client().CloseBranchAsync(connection, Close(), Ct));

        Assert.Empty(_origin.Requests);
    }

    // ---- Write --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Close_ReadsFirst_ThenSendsOnePut_WithTheReadsPlatform_AndTheChosenReasonAndMinutes()
    {
        Answer(get: _ => (200, Entries(Entry("OPEN"))), put: _ => (200, string.Empty));

        var result = await Client().CloseBranchAsync(
            Connection(),
            new PlatformBranchClose(PlatformBranchCloseReason.BusyKitchen, new PlatformBranchClosing(PlatformBranchClosingKind.ForMinutes, 60)),
            Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(
            ["POST " + YemeksepetiTestOrders.LoginPath, "GET " + AvailabilityPath, "PUT " + AvailabilityPath],
            _origin.Requests.Select(r => $"{r.Method} {r.Path}"));
        var put = _origin.Requests.Single(r => r.Method == "PUT");
        Assert.Equal($"Bearer {_origin.AccessToken}", put.Header("Authorization"));
        using var body = JsonDocument.Parse(put.Body);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["availabilityState"] = "CLOSED_UNTIL",
                ["closedReason"] = "TOO_BUSY_KITCHEN",
                ["closingMinutes"] = "60",
                ["platformKey"] = "PK_TEST",
                ["platformRestaurantId"] = "platform-restaurant-1"
            },
            body.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ToString()));
    }

    [Fact]
    public async Task Close_UntilReopened_SendsClosedWithoutMinutes()
    {
        Answer(get: _ => (200, Entries(Entry("OPEN"))), put: _ => (200, string.Empty));

        var result = await Client().CloseBranchAsync(Connection(), Close(PlatformBranchCloseReason.Other), Ct);

        Assert.True(result.IsSuccess);
        using var body = JsonDocument.Parse(_origin.Requests.Single(r => r.Method == "PUT").Body);
        Assert.Equal("CLOSED", body.RootElement.GetProperty("availabilityState").GetString());
        Assert.Equal("OTHER", body.RootElement.GetProperty("closedReason").GetString());
        Assert.False(body.RootElement.TryGetProperty("closingMinutes", out _));
    }

    [Fact]
    public async Task Open_SendsOpen_WithoutAReason()
    {
        Answer(get: _ => (200, Entries(Entry("CLOSED", closedReason: "OTHER"))), put: _ => (200, string.Empty));

        var result = await Client().SetBranchStatusAsync(Connection(), PlatformBranchStatus.Open, Ct);

        Assert.True(result.IsSuccess);
        using var body = JsonDocument.Parse(_origin.Requests.Single(r => r.Method == "PUT").Body);
        Assert.Equal(
            ["availabilityState", "platformKey", "platformRestaurantId"],
            body.RootElement.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("OPEN", body.RootElement.GetProperty("availabilityState").GetString());
    }

    [Fact]
    public async Task AStateThePlatformDoesNotLetTheRestaurantChange_SendsNothing()
    {
        Answer(get: _ => (200, Entries(Entry("CLOSED", closedReason: "UNREACHABLE", changeable: false))), put: _ => (200, string.Empty));
        var client = Client();

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SetBranchStatusAsync(Connection(), PlatformBranchStatus.Open, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CloseBranchAsync(Connection(), Close(), Ct));

        Assert.DoesNotContain(_origin.Requests, r => r.Method == "PUT");
    }

    [Theory]
    [InlineData("reason")]
    [InlineData("minutes")]
    [InlineData("today")]
    public async Task ACloseTheReadDidNotOffer_SendsNothing(string what)
    {
        Answer(get: _ => (200, Entries(Entry("OPEN"))), put: _ => (200, string.Empty));
        var close = what switch
        {
            // The entry offers TOO_BUSY_KITCHEN and OTHER, CLOSED and CLOSED_UNTIL, and 30 and 60 minutes.
            "reason" => Close(PlatformBranchCloseReason.NoCouriers),
            "minutes" => new PlatformBranchClose(PlatformBranchCloseReason.Other, new PlatformBranchClosing(PlatformBranchClosingKind.ForMinutes, 45)),
            _ => new PlatformBranchClose(PlatformBranchCloseReason.Other, new PlatformBranchClosing(PlatformBranchClosingKind.ForToday))
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => Client().CloseBranchAsync(Connection(), close, Ct));

        Assert.DoesNotContain(_origin.Requests, r => r.Method == "PUT");
    }

    [Fact]
    public async Task APlainClose_IsRefusedBeforeAnyRequest_ACloseNeedsAReasonAndADuration()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Client().SetBranchStatusAsync(Connection(), PlatformBranchStatus.Closed, Ct));

        Assert.Empty(_origin.Requests);
    }

    [Fact]
    public async Task AWrite_WhoseReadFails_SendsNoPut_AndReturnsTheReadsResult()
    {
        Answer(get: _ => (503, "{}"), put: _ => (200, string.Empty));

        var result = await Client().CloseBranchAsync(Connection(), Close(), Ct);

        Assert.Equal(PlatformCallOutcome.Unknown, result.Outcome);
        Assert.Equal(503, result.StatusCode);
        Assert.DoesNotContain(_origin.Requests, r => r.Method == "PUT");
    }

    [Theory]
    [InlineData(400, PlatformCallOutcome.Rejected)]
    [InlineData(401, PlatformCallOutcome.AuthFailed)]
    [InlineData(404, PlatformCallOutcome.Rejected)]
    [InlineData(409, PlatformCallOutcome.Conflict)]
    [InlineData(429, PlatformCallOutcome.Throttled)]
    [InlineData(500, PlatformCallOutcome.Unknown)]
    public async Task TheWritesAnswer_IsClassified_AndTheWriteIsNeverRepeated(int status, PlatformCallOutcome expected)
    {
        Answer(get: _ => (200, Entries(Entry("OPEN"))), put: _ => (status, """{"code":"POS_ERROR","message":"synthetic"}"""));

        var result = await Client().CloseBranchAsync(Connection(), Close(), Ct);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(status, result.StatusCode);
        Assert.Single(_origin.Requests, r => r.Method == "PUT");
    }

    // ---- Composition ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// The production Real-mode registration offers Trendyol GO's branch client only: the Yemeksepeti branch client stays
    /// unregistered until Delivery Hero allows availability calls and the owner approves (WAS-333), so Real mode sends
    /// Yemeksepeti no store request.
    /// </summary>
    [Fact]
    public async Task RealMode_RegistersOnlyTrendyolGosBranchClient()
    {
        await using var provider = ProviderCookieIsolationTests.ProductionServices(_origin.BaseAddress);

        var store = Assert.Single(provider.GetServices<IPlatformStoreClient>());

        Assert.Equal(ProviderPlatform.TrendyolYemek, store.Platform);
        Assert.Empty(_origin.Requests);
    }

    /// <summary>
    /// The branch client built from the production Real-mode services, as registering it would: it authorizes through the
    /// order client, so a store read and an order accept share one middleware login and token.
    /// </summary>
    [Fact]
    public async Task TheBranchClient_SharesTheOrderClientsLoginAndToken()
    {
        Answer(get: _ => (200, Entries(Entry("OPEN"))));
        await using var provider = ProviderCookieIsolationTests.ProductionServices(_origin.BaseAddress);
        var store = ActivatorUtilities.CreateInstance<YemeksepetiStoreClient>(provider);
        Assert.True(store.ClosingTakesDetails);
        var orders = provider.GetServices<IFoodPlatformClient>().Single(c => c.Platform == ProviderPlatform.Yemeksepeti);
        Assert.Same(provider.GetRequiredService<YemeksepetiFoodPlatformClient>(), orders);

        var connection = Entity();
        Assert.True((await store.ReadBranchAsync(connection.AsProviderContext(), Ct)).IsSuccess);
        await ((YemeksepetiFoodPlatformClient)orders).AcceptOrderAsync(
            connection.AsProviderContext(), YemeksepetiTestOrders.Order(_origin.BaseAddress), 15, Ct);

        Assert.Single(_origin.Requests, r => r.Path == YemeksepetiTestOrders.LoginPath);
        Assert.All(
            _origin.Requests.Where(r => r.Path != YemeksepetiTestOrders.LoginPath),
            r => Assert.Equal($"Bearer {_origin.AccessToken}", r.Header("Authorization")));
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------

    private void Answer(
        Func<LoopbackRequest, (int Status, string Body)>? get = null,
        Func<LoopbackRequest, (int Status, string Body)>? put = null) =>
        _origin.AnswerAsMiddleware(request => request.Path == AvailabilityPath
            ? request.Method switch
            {
                "GET" when get is not null => get(request),
                "PUT" when put is not null => put(request),
                _ => (405, "{}")
            }
            : null);

    private YemeksepetiStoreClient Client()
    {
        var http = new HttpClient { BaseAddress = _origin.BaseAddress };
        var authorization = new YemeksepetiFoodPlatformClient(
            new SingleClientFactory(http),
            Options.Create(new YemeksepetiOptions
            {
                BaseUrl = _origin.BaseAddress.AbsoluteUri,
                TokenPath = YemeksepetiTestOrders.LoginPath
            }),
            NullLogger<YemeksepetiFoodPlatformClient>.Instance);
        var clock = new LimiterClock();
        return new YemeksepetiStoreClient(
            authorization,
            () => http,
            clock.Limiter(),
            clock,
            NullLogger<YemeksepetiStoreClient>.Instance,
            (wait, _) =>
            {
                _waits.Add(wait);
                return Task.CompletedTask;
            });
    }

    private static ProviderConnectionContext Connection(string? chainCode = "chain-1") => Entity(chainCode).AsProviderContext();

    // PassthroughSecrets returns the stored value as the decrypted one, so these fields hold the fake credentials.
    private static PlatformConnection Entity(string? chainCode = "chain-1") => new()
    {
        Id = Guid.Parse("7a5f1c2e-3b4d-4e6f-8a9b-0c1d2e3f4a5b"),
        Platform = FoodPlatform.Yemeksepeti,
        StoreId = "remote-1",
        SupplierId = chainCode,
        EncryptedApiKey = "plugin-username",
        EncryptedApiSecret = "plugin-password",
        IsActive = true,
        SyncIntervalSeconds = 0
    };

    private static PlatformBranchClose Close(PlatformBranchCloseReason reason = PlatformBranchCloseReason.BusyKitchen) =>
        new(reason, new PlatformBranchClosing(PlatformBranchClosingKind.UntilReopened));

    private static string Entries(params string[] entries) => $"[{string.Join(',', entries)}]";

    /// <summary>One platform entry in the documented shape; it offers CLOSED_UNTIL, CLOSED and OPEN, two named reasons and one Wasla does not know.</summary>
    private static string Entry(string state, string? closedReason = null, string? closedUntil = null, bool changeable = true) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["availabilityState"] = state,
            ["availabilityStates"] = new[] { "CLOSED_UNTIL", "CLOSED", "OPEN" },
            ["changeable"] = changeable,
            ["closedReason"] = closedReason,
            ["closedUntil"] = closedUntil,
            ["closingMinutes"] = new[] { 60, 30 },
            ["closingReasons"] = new[] { "TOO_BUSY_KITCHEN", "OTHER", "SOMETHING_NEW" },
            ["platformId"] = "1",
            ["platformKey"] = "PK_TEST",
            ["platformRestaurantId"] = "platform-restaurant-1",
            ["platformType"] = "TEST_PLATFORM"
        });

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
