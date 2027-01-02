using System.Data.Common;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.Billing;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The Trendyol GO Meal webhook of every restaurant (WAS-175) through the real Wasla.Api pipeline, over SQLite: which
/// restaurant an event belongs to, what is stored, what is answered, and that nothing about another business's customer
/// is kept anywhere. The bodies follow "Event Types and Event Payloads" (developers.tgoapps.com, read 2027-01-01) and what
/// the stage pilot saw: a 64-digit hexadecimal package id, a numeric order code, every event delivered twice. All values
/// are invented.
/// </summary>
public sealed class TrendyolGoMealWebhookEveryRestaurantTests(TrendyolGoMealWebhookEveryRestaurantTests.Receiving receiving)
    : IClassFixture<TrendyolGoMealWebhookEveryRestaurantTests.Receiving>, IAsyncDisposable
{
    private const string Secret = "synthetic-integrator-secret-for-every-restaurant";
    private const string NextSecret = "synthetic-next-secret-while-it-is-changed";
    private const string Seller = "501001";
    private const string AlphaStore = "7001";
    private const string BetaStore = "7002";
    private const string ForeignStore = "7999";

    /// <summary>What must never reach a table, a log or, for another business's order, a file.</summary>
    private static readonly string[] CustomerData =
        ["Ayşe", "Örnekkaya", "synthetic.person@example.invalid", "Deneme Sokağı", "0850 000 0000", "40.987654", "Zili çalmayın", "Örnek Menü"];

    private static readonly string Package = Hex("package-1");

    // The class fixture's hosts, or a test's own when it needs other settings.
    private Receiving _hosts = receiving;
    private int _logsBefore;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Guid AlphaId => _hosts.Web.AlphaId;

    private Guid BetaId => _hosts.Web.BetaId;

    /// <summary>What Wasla.Api logged since the test started.</summary>
    private List<string> Logs => _hosts.Api.Logs.Entries.Skip(_logsBefore).ToList();

    public async ValueTask DisposeAsync()
    {
        if (!ReferenceEquals(_hosts, receiving))
            await _hosts.DisposeAsync();
    }

    /// <summary>
    /// Alpha holds the seller's first store and beta its second: two restaurants of one seller. With
    /// <paramref name="own"/> the test gets hosts of its own; otherwise it shares the class's, emptied.
    /// </summary>
    private async Task StartAsync(Receiving? own = null)
    {
        if (own is not null)
        {
            _hosts = own;
            await own.InitializeAsync();
        }

        await using (var central = _hosts.Web.Central.CreateContext())
        {
            await central.TrendyolGoWebhookEvents.ExecuteDeleteAsync(Ct);
            await central.Tenants.ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, true).SetProperty(t => t.Product, TenantProduct.Orders), Ct);
        }

        AddRoute(AlphaId, Seller, AlphaStore);
        AddRoute(BetaId, Seller, BetaStore);
        _logsBefore = _hosts.Api.Logs.Entries.Count;
    }

    // --- The switch and the secret -------------------------------------------------------------------

    [Fact]
    public async Task WithoutTheSetting_AnswersNotFound_AndStoresNothing()
    {
        await StartAsync(new Receiving { Secrets = [] });

        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync("created", Created(Package, Seller, AlphaStore))).StatusCode);
        Assert.Empty(await EventsAsync());
    }

    [Fact]
    public async Task WithoutTheSecret_IsRefusedBeforeTheBodyIsRead()
    {
        await StartAsync(new Receiving { Capture = true });
        string?[] wrong = [null, "", "not-the-secret"];

        foreach (var secret in wrong)
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync("created", Created(Package, Seller, AlphaStore), secret)).StatusCode);

        Assert.Empty(await EventsAsync());
        foreach (var file in await CaptureFilesAsync(wrong.Length))
        {
            using var capture = JsonDocument.Parse(file);
            Assert.Equal("[not captured: not read by the endpoint]", capture.RootElement.GetProperty("requestBody").GetString());
        }

        Assert.DoesNotContain(Logs, e => e.Contains("not-the-secret", StringComparison.Ordinal) || e.Contains(Sha256(Secret), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WhileTheSecretIsChanged_BothSecretsAreTaken_AndOnlyThey()
    {
        await StartAsync(new Receiving { Secrets = [Secret, NextSecret] });

        Assert.Equal(HttpStatusCode.OK, (await PostAsync("created", Created(Hex("old"), Seller, AlphaStore), Secret)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("created", Created(Hex("new"), Seller, AlphaStore), NextSecret)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync("created", Created(Hex("none"), Seller, AlphaStore), Secret + NextSecret)).StatusCode);
        Assert.Equal(2, (await EventsAsync()).Count);
    }

    // --- Which restaurant ----------------------------------------------------------------------------

    [Fact]
    public async Task ANewPackage_GoesToTheRestaurantOfItsStore_WithIdentifiersOnly()
    {
        await StartAsync();

        var alpha = await PostAsync("created", Created(Package, Seller, AlphaStore));
        var beta = await PostAsync("created", Created(Hex("package-2"), Seller, BetaStore));

        Assert.Equal(HttpStatusCode.OK, alpha.StatusCode);
        Assert.Equal(HttpStatusCode.OK, beta.StatusCode);
        var events = await EventsAsync();
        Assert.Equal(2, events.Count);
        var stored = Assert.Single(events, e => e.TenantId == AlphaId);
        Assert.Equal(ConnectionOf(AlphaId), stored.ConnectionId);
        Assert.Equal("created", stored.EventType);
        Assert.Equal(Package, stored.ExternalOrderId);
        Assert.Equal(ProviderWebhookEventStatus.Pending, stored.Status);
        Assert.Equal(1, stored.DeliveryCount);
        Assert.NotNull(stored.EventTimestampUtc);
        Assert.Equal(Hex("package-2"), Assert.Single(events, e => e.TenantId == BetaId).ExternalOrderId);
        AssertNoCustomerData(JsonSerializer.Serialize(events));
        AssertNoCustomerData(string.Join('\n', Logs));
        // The restaurant's database is not needed to take the event, so its trouble cannot refuse one.
        Assert.Empty(_hosts.Web.Tenants.Opened);
    }

    [Fact]
    public async Task ASellerAndStoreTypedWithLeadingZeros_AreTheSame()
    {
        await StartAsync();
        AddRoute(BetaId, "000620", "000830");

        await PostAsync("created", Created(Package, "620", "830"));

        Assert.Equal(BetaId, Assert.Single(await EventsAsync()).TenantId);
    }

    [Fact]
    public async Task AnotherBusinessesOrder_IsAcknowledged_AndNothingAboutItIsKept()
    {
        await StartAsync(new Receiving { Capture = true });
        (string Seller, string Store)[] others =
        [
            (Seller, ForeignStore),     // Another store of the same seller, not on Wasla.
            ("999999", AlphaStore),     // The same store number under another seller.
            ("999999", ForeignStore)
        ];

        foreach (var (seller, store) in others)
            Assert.Equal(HttpStatusCode.OK, (await PostAsync("created", Created(Package, seller, store))).StatusCode);

        Assert.Empty(await EventsAsync());
        Assert.Contains(Logs, e => e.Contains("acknowledged and not stored", StringComparison.Ordinal) && e.Contains("NotOurs=1", StringComparison.Ordinal));
        var captures = await CaptureFilesAsync(others.Length);
        Assert.All(captures, file => Assert.Contains("[not captured: not about a restaurant on Wasla]", file, StringComparison.Ordinal));
        foreach (var text in captures.Append(string.Join('\n', Logs)))
        {
            AssertNoCustomerData(text);
            Assert.DoesNotContain(Package, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ARestaurantsOwnOrder_IsCapturedAsBefore_WhileTheCaptureIsOn()
    {
        await StartAsync(new Receiving { Capture = true });

        await PostAsync("created", Created(Package, Seller, AlphaStore));

        using var capture = JsonDocument.Parse(Assert.Single(await CaptureFilesAsync(1)));
        Assert.Equal(Package, capture.RootElement.GetProperty("requestBody").GetProperty("id").GetString());
        Assert.DoesNotContain(Secret, capture.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStoreTwoRestaurantsHold_IsGivenToNeither()
    {
        await StartAsync();
        AddRoute(BetaId, Seller, AlphaStore);

        var response = await PostAsync("created", Created(Package, Seller, AlphaStore));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(await EventsAsync());
        Assert.Contains(Logs, e => e.StartsWith("Warning", StringComparison.Ordinal)
            && e.Contains(AlphaId.ToString(), StringComparison.Ordinal)
            && e.Contains(BetaId.ToString(), StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, TenantProduct.Orders)]
    [InlineData(true, TenantProduct.Pos)]
    [InlineData(true, TenantProduct.MovingToPos)]
    public async Task ATenantOrdersDoesNotServe_GetsNoEvent_NewOrKnown(bool active, TenantProduct product)
    {
        await StartAsync();
        await PostAsync("created", Created(Package, Seller, AlphaStore));
        await using (var central = _hosts.Web.Central.CreateContext())
        {
            await central.Tenants.Where(t => t.Id == AlphaId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, active).SetProperty(t => t.Product, product), Ct);
        }

        var created = await PostAsync("created", Created(Hex("package-2"), Seller, AlphaStore));
        var cancelled = await PostAsync("cancelled", Cancelled(Package, "Cancelled", 601));

        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        Assert.Equal("created", Assert.Single(await EventsAsync()).EventType);
    }

    [Fact]
    public async Task ACreatedEventThatNamesNoStore_IsGivenToNobody()
    {
        await StartAsync();

        var response = await PostAsync("created", $$"""{"id":"{{Package}}","orderNumber":"1","timestamp":{{Now()}}}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(await EventsAsync());
    }

    // --- Events that name only the package -----------------------------------------------------------

    [Fact]
    public async Task LaterEvents_FindTheRestaurantByThePackage_AndKeepOnlyADocumentedCancellation()
    {
        await StartAsync();
        await PostAsync("created", Created(Package, Seller, AlphaStore));

        foreach (var (type, body) in new[]
                 {
                     ("shipped", Thin(Package)),
                     ("delivered", Thin(Package)),
                     ("cancelled", Cancelled(Package, "Cancelled", 601)),
                     ("unsupplied", Cancelled(Package, "UnSupplied", 621))
                 })
        {
            Assert.Equal(HttpStatusCode.OK, (await PostAsync(type, body)).StatusCode);
        }

        var events = (await EventsAsync()).ToDictionary(e => e.EventType);
        Assert.Equal(5, events.Count);
        Assert.All(events.Values, e => Assert.Equal((AlphaId, ConnectionOf(AlphaId)), (e.TenantId, e.ConnectionId)));
        Assert.Null(events["shipped"].PackageStatus);
        Assert.Equal(("Cancelled", 601), (events["cancelled"].PackageStatus, events["cancelled"].CancelReasonCode));
        Assert.Equal(("UnSupplied", 621), (events["unsupplied"].PackageStatus, events["unsupplied"].CancelReasonCode));
    }

    [Fact]
    public async Task ACancellationWithAnotherStatus_KeepsNoStatus_SoThePackageDecides()
    {
        await StartAsync();
        await PostAsync("created", Created(Package, Seller, AlphaStore));

        await PostAsync("cancelled", Cancelled(Package, "Delivered", 601));

        var stored = Assert.Single(await EventsAsync(), e => e.EventType == "cancelled");
        Assert.Null(stored.PackageStatus);
        Assert.Null(stored.CancelReasonCode);
    }

    [Fact]
    public async Task ALaterEventOfAnUnknownPackage_IsAcknowledged_AndGivenToNobody()
    {
        await StartAsync();

        Assert.Equal(HttpStatusCode.OK, (await PostAsync("cancelled", Cancelled(Package, "Cancelled", 601))).StatusCode);

        Assert.Empty(await EventsAsync());
        Assert.DoesNotContain(Logs, e => e.Contains(Package, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AfterTheConnectionStopped_ACancellationOfAKnownPackageStillArrives_AndANewPackageDoesNot()
    {
        await StartAsync();
        await PostAsync("created", Created(Package, Seller, AlphaStore));
        await using (var central = _hosts.Web.Central.CreateContext())
            await central.TrendyolGoWebhookRoutes.Where(r => r.TenantId == AlphaId).ExecuteDeleteAsync(Ct);

        await PostAsync("created", Created(Hex("package-2"), Seller, AlphaStore));
        await PostAsync("cancelled", Cancelled(Package, "Cancelled", 601));

        var events = await EventsAsync();
        Assert.Equal(2, events.Count);
        Assert.Equal(AlphaId, Assert.Single(events, e => e.EventType == "cancelled").TenantId);
        Assert.DoesNotContain(events, e => e.ExternalOrderId == Hex("package-2"));
    }

    [Fact]
    public async Task ALaterEventThatNamesTheStore_IsRoutedByIt_ShouldTrendyolGoAddIt()
    {
        await StartAsync();

        await PostAsync("delivered", $$"""{"id":"{{Package}}","supplierId":{{Seller}},"storeId":"{{BetaStore}}","timestamp":{{Now()}}}""");

        Assert.Equal(BetaId, Assert.Single(await EventsAsync()).TenantId);
    }

    // --- Repeats, odd events and trouble -------------------------------------------------------------

    [Fact]
    public async Task ARepeatedDelivery_IsCountedOnTheSameEvent()
    {
        await StartAsync();
        var body = Created(Package, Seller, AlphaStore);

        Assert.Equal(HttpStatusCode.OK, (await PostAsync("created", body)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("created", body)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("CREATED", body)).StatusCode);

        Assert.Equal(3, Assert.Single(await EventsAsync()).DeliveryCount);
        Assert.DoesNotContain(Logs, e => e.StartsWith("Error", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("courierNearby")]
    [InlineData("pickupEtaCalculated")]
    [InlineData("storeChanged")]
    public async Task EventsWaslaDoesNothingWith_AreAcknowledged_AndNotStored(string eventType)
    {
        await StartAsync();
        await PostAsync("created", Created(Package, Seller, AlphaStore));

        Assert.Equal(HttpStatusCode.OK, (await PostAsync(eventType, Thin(Package))).StatusCode);

        Assert.Single(await EventsAsync());
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("[]")]
    [InlineData("""{"orderNumber":"1"}""")]
    [InlineData("""{"id":12345}""")]
    [InlineData("""{"id":"\ud83d"}""")]     // Half of an emoji.
    [InlineData("")]
    public async Task ABodyWithoutAReadablePackage_IsAcknowledged_BecauseSendingItAgainBringsTheSame(string body)
    {
        await StartAsync();

        Assert.Equal(HttpStatusCode.OK, (await PostAsync("created", body)).StatusCode);

        Assert.Empty(await EventsAsync());
        Assert.Contains(Logs, e => e.StartsWith("Warning", StringComparison.Ordinal) && e.Contains("left out", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("9223372036854775807")]   // long.MaxValue: past what a date can hold
    [InlineData("253402300799999")]       // the last representable instant: far in the future
    [InlineData("-1")]
    [InlineData("946684799999")]          // just before 2000
    [InlineData("1e30")]                  // not a 64-bit integer
    [InlineData("\"1734951413945\"")]     // a string, not a number
    [InlineData("null")]
    public async Task AnOddTimestamp_IsStoredWithoutATime_AndARepeatIsStillTheSameEvent(string timestamp)
    {
        await StartAsync();
        var body = $$"""{"id":"{{Package}}","supplierId":{{Seller}},"storeId":{{AlphaStore}},"timestamp":{{timestamp}}}""";

        Assert.Equal(HttpStatusCode.OK, (await PostAsync("created", body)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("created", body)).StatusCode);

        var stored = Assert.Single(await EventsAsync());
        Assert.Equal(2, stored.DeliveryCount);
        Assert.Null(stored.EventTimestampUtc);
    }

    [Fact]
    public void EventTime_AcceptsOnlyInstantsFrom2000UntilTheProviderClockTolerance()
    {
        var now = new DateTime(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc);
        var nowMs = new DateTimeOffset(now).ToUnixTimeMilliseconds();
        var tolerance = (long)Wasla.Infrastructure.Sync.OrderIngestion.ProviderClockTolerance.TotalMilliseconds;

        Assert.Equal(now, EventTime(nowMs));
        Assert.Equal(now.AddMilliseconds(tolerance), EventTime(nowMs + tolerance));
        Assert.Equal(new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc), EventTime(946684800000));
        foreach (var odd in new long?[]
                 {
                     nowMs + tolerance + 1, 946684799999, null, 0, -1, long.MinValue, long.MaxValue,
                     DateTimeOffset.MaxValue.ToUnixTimeMilliseconds(), DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() + 1
                 })
        {
            Assert.Null(EventTime(odd));
        }

        DateTime? EventTime(long? ms) => TrendyolGoMealWebhookEnvelope.EventTime(ms, now);
    }

    /// <summary>
    /// Tenant resolution skips only the listed receivers (WAS-305). A provider path whose receiver has not shipped keeps the
    /// plain unknown-tenant 404 on the webhook host: never a redirect, never a 401 or a 200.
    /// </summary>
    [Fact]
    public async Task AWebhookPathWithoutAReceiver_KeepsTheUnknownTenantAnswer()
    {
        await StartAsync();
        using var http = new HttpClient { BaseAddress = _hosts.Api.BaseAddress };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/other-provider/order/remote-1")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        request.Headers.Host = "api.wasla.test";

        var response = await http.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Equal("Tenant not found", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task ABodyAboveTheLimit_IsRefused()
    {
        await StartAsync();

        var response = await PostAsync("created", "{\"id\":\"" + Package + "\",\"pad\":\"" + new string('x', TrendyolGoMealWebhookOptions.MaxBodyBytes) + "\"}");

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Empty(await EventsAsync());
    }

    [Fact]
    public async Task AnEventThatCannotBeStored_IsNotAcknowledged_AndTheNextDeliveryIsStoredOnce()
    {
        var failing = new FailingEventInsert();
        await StartAsync(new Receiving { CentralInterceptor = failing });
        var body = Created(Package, Seller, AlphaStore);

        failing.Fail = true;
        var refused = await PostAsync("created", body);
        failing.Fail = false;
        var taken = await PostAsync("created", body);

        Assert.Equal(HttpStatusCode.InternalServerError, refused.StatusCode);
        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        Assert.Equal(1, Assert.Single(await EventsAsync()).DeliveryCount);
        AssertNoCustomerData(string.Join('\n', Logs));
    }

    [Fact]
    public void TheTally_SaysHowMany_AtOnceAndThenAtMostEveryQuarterOfAnHour()
    {
        var time = new BillingClock(new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        using var logs = new CapturingLoggerProvider();
        var tally = new TrendyolGoMealWebhookTally(new LoggerFactory([logs]).CreateLogger<TrendyolGoMealWebhookTally>(), time);

        tally.Count(TrendyolGoMealWebhookResult.NotOurs);
        for (var i = 0; i < 40; i++)
            tally.Count(TrendyolGoMealWebhookResult.NotOurs);
        tally.Count(TrendyolGoMealWebhookResult.UnknownPackage);
        Assert.Contains("NotOurs=1,", Assert.Single(logs.Entries), StringComparison.Ordinal);

        time.UtcNow += TrendyolGoMealWebhookTally.ReportInterval;
        tally.Count(TrendyolGoMealWebhookResult.NotOurs);

        Assert.Equal(2, logs.Entries.Count);
        Assert.Contains("NotOurs=41, UnknownPackage=1,", logs.Entries[1], StringComparison.Ordinal);
    }

    // --- Startup -------------------------------------------------------------------------------------

    [Fact]
    public void Startup_RefusesTheSettingWithoutAUsableSecret()
    {
        var hash = Sha256(Secret);

        Assert.True(Validate(new() { Enabled = false, SecretSha256 = ["odd"] }).Succeeded);
        Assert.True(Validate(new() { Enabled = true, SecretSha256 = [hash] }).Succeeded);
        Assert.True(Validate(new() { Enabled = true, SecretSha256 = [hash, Sha256(NextSecret)] }).Succeeded);
        foreach (var secrets in new[] { [], [""], [Secret], [hash + "\n"], [hash, "odd"], new[] { hash, hash, hash } })
            Assert.True(Validate(new() { Enabled = true, SecretSha256 = secrets }).Failed);

        static ValidateOptionsResult Validate(TrendyolGoMealWebhookOptions options) =>
            new TrendyolGoMealWebhookOptionsValidator().Validate(null, options);
    }

    // --- Helpers -------------------------------------------------------------------------------------

    private static Guid ConnectionOf(Guid tenantId) => new(MD5.HashData(tenantId.ToByteArray()));

    private void AddRoute(Guid tenantId, string seller, string store)
    {
        using var central = _hosts.Web.Central.CreateContext();
        central.TrendyolGoWebhookRoutes.Where(r => r.TenantId == tenantId).ExecuteDelete();
        central.TrendyolGoWebhookRoutes.Add(new TrendyolGoWebhookRoute
        {
            TenantId = tenantId,
            ConnectionId = ConnectionOf(tenantId),
            SellerId = Wasla.Infrastructure.Platform.ProviderIdentifier.Canonical(seller),
            StoreId = Wasla.Infrastructure.Platform.ProviderIdentifier.Canonical(store),
            UpdatedAtUtc = DateTime.UtcNow
        });
        central.SaveChanges();
    }

    private async Task<List<TrendyolGoWebhookEvent>> EventsAsync()
    {
        await using var central = _hosts.Web.Central.CreateContext();
        return await central.TrendyolGoWebhookEvents.AsNoTracking().ToListAsync(Ct);
    }

    private async Task<HttpResponseMessage> PostAsync(string eventType, string body, string? secret = Secret)
    {
        using var http = new HttpClient { BaseAddress = _hosts.Api.BaseAddress };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/trendyol-go/meal/" + eventType)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Host = "api.wasla.test";
        request.Headers.TryAddWithoutValidation("User-Agent", "fasthttp");
        if (secret is not null)
            request.Headers.TryAddWithoutValidation("X-Wasla-Webhook-Key", secret);
        return await http.SendAsync(request, Ct);
    }

    /// <summary>The capture writes after the answer has been sent, so the files may come a moment later.</summary>
    private async Task<List<string>> CaptureFilesAsync(int expected)
    {
        string[] files = [];
        for (var attempt = 0; attempt < 100; attempt++)
        {
            files = Directory.Exists(_hosts.CaptureFolder) ? Directory.GetFiles(_hosts.CaptureFolder, "*.json", SearchOption.AllDirectories) : [];
            if (files.Length >= expected)
                break;
            await Task.Delay(100, Ct);
        }

        Assert.Equal(expected, files.Length);
        return files.Select(File.ReadAllText).ToList();
    }

    private static void AssertNoCustomerData(string text) =>
        Assert.All(CustomerData, value =>
        {
            Assert.DoesNotContain(value, text, StringComparison.Ordinal);
            // The JSON writer escapes letters outside ASCII.
            Assert.DoesNotContain(JsonEncodedText.Encode(value).ToString(), text, StringComparison.Ordinal);
        });

    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string Hex(string seed) => Sha256(seed).ToLowerInvariant();

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>shipped, delivered and courierNearby: the package and a time.</summary>
    private static string Thin(string packageId) => $$"""{"id":"{{packageId}}","orderNumber":"900000001","orderCode":"047","timestamp":{{Now()}}}""";

    /// <summary>cancelled and unsupplied: a status, the cancelled units and the reason.</summary>
    private static string Cancelled(string packageId, string status, int reasonCode) => $$"""
        {
          "id": "{{packageId}}", "orderNumber": "900000001", "orderCode": "047", "status": "{{status}}", "timestamp": {{Now()}},
          "lines": [ { "items": [ { "packageItemId": "1", "lineItemId": 1000004632264 } ] } ],
          "cancelInfo": { "reasonCode": {{reasonCode}}, "reason": "Deneme sebebi" }
        }
        """;

    /// <summary>The documented "created" event with invented values.</summary>
    private static string Created(string packageId, string seller, string store) => $$"""
        {
          "id": "{{packageId}}", "supplierId": {{seller}}, "storeId": {{store}}, "orderCode": "047", "storePickupSelected": false,
          "orderId": "1000900000001", "orderNumber": "900000001", "deliveryType": "STORE", "timestamp": {{Now()}}, "totalPrice": 173.93,
          "callCenterPhone": "0850 000 0000", "packageStatus": "Created",
          "customer": { "id": 1, "firstName": "Ayşe", "lastName": "Örnekkaya", "email": "synthetic.person@example.invalid" },
          "payment": { "paymentType": "PAY_WITH_CARD", "mealCard": null, "onDelivery": null },
          "customerNote": "Zili çalmayın",
          "address": { "firstName": "Ayşe", "lastName": "Örnekkaya", "address1": "Deneme Sokağı 5", "city": "İstanbul",
                       "latitude": "40.987654", "longitude": "29.123456", "phone": "0850 000 0000" },
          "lines": [ { "price": 9.99, "unitSellingPrice": 9.99, "name": "Örnek Menü", "productId": 317891, "quantity": 1,
                       "items": [ { "packageItemId": "1", "lineItemId": 1000004632216, "isCancelled": false } ],
                       "modifierProducts": [], "extraIngredients": [], "removedIngredients": [] } ],
          "eta": "15 - 36 dk", "testPackage": false, "userInformation": { "appName": "TrendyolGo" }, "totalDeliveryPrice": 14.99
        }
        """;

    /// <summary>Wasla.Api and the databases it uses. As the class fixture: receiving, with one secret.</summary>
    public sealed class Receiving : IAsyncLifetime
    {
        private readonly DirectoryInfo _keys = Directory.CreateTempSubdirectory("wasla-tgo-webhook-keys-");

        /// <summary>The secrets it accepts; none leaves the setting away.</summary>
        internal string[] Secrets { get; init; } = [Secret];

        internal bool Capture { get; init; }

        internal IInterceptor? CentralInterceptor { get; init; }

        internal TenantSessionWebHost Web { get; private set; } = null!;

        internal TenantSessionApiHost Api { get; private set; } = null!;

        internal string CaptureFolder => Path.Combine(_keys.FullName, "capture");

        public async ValueTask InitializeAsync()
        {
            Web = await TenantSessionWebHost.StartAsync(_keys);
            var configuration = new Dictionary<string, string?>();
            if (Secrets.Length > 0)
                configuration["TrendyolGoMealWebhook:Enabled"] = "true";
            for (var i = 0; i < Secrets.Length; i++)
                configuration[$"TrendyolGoMealWebhook:SecretSha256:{i}"] = Sha256(Secrets[i]);
            if (Capture)
            {
                // The provider capture as production sets it (Real mode only). The receiver calls no provider.
                configuration["Platforms:ProviderMode"] = "Real";
                configuration["ProviderCapture:Directory"] = CaptureFolder;
            }

            Api = await TenantSessionApiHost.StartAsync(Web, _keys, configuration, services =>
            {
                if (CentralInterceptor is null)
                    return;
                services.RemoveAll<DbContextOptions<CentralDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<CentralDbContext>>();
                services.RemoveAll<CentralDbContext>();
                services.AddDbContext<CentralDbContext>(options => options.UseSqlite(Web.Central.ConnectionString).AddInterceptors(CentralInterceptor));
            });
        }

        public async ValueTask DisposeAsync()
        {
            if (Api is not null)
                await Api.DisposeAsync();
            if (Web is not null)
                await Web.DisposeAsync();
            try { _keys.Delete(recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>The central database refuses the event's insert while <see cref="Fail"/> is true.</summary>
    private sealed class FailingEventInsert : DbCommandInterceptor
    {
        public bool Fail { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Refuse(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Refuse(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Refuse(DbCommand command)
        {
            if (Fail && command.CommandText.Contains("INSERT INTO \"TrendyolGoWebhookEvents\"", StringComparison.Ordinal))
                throw new InvalidOperationException("Synthetic: the central database refused the insert.");
        }
    }
}
