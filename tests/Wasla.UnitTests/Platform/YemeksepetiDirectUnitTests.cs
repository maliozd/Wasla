using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Integrations.DependencyInjection;
using Wasla.Integrations.Diagnostics;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Yemeksepeti;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The pieces of the Yemeksepeti Direct flow (WAS-306) on their own: the middleware JWT check, the dispatch mapping, the
/// receiver settings and the middleware client's status updates. Every value is synthetic.
/// </summary>
public sealed class YemeksepetiDirectUnitTests
{
    private const string Secret = "synthetic-plugin-secret-0123456789";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    // ── Middleware JWT ──────────────────────────────────────────────────────────

    [Fact]
    public void Token_TheDocumentedExample_IsValidForItsSecret()
    {
        // The contract's example, signed with the secret "123": header HS512, payload { service: middleware }.
        const string example = "eyJ0eXAiOiJKV1QiLCJhbGciOiJIUzUxMiJ9.eyJzZXJ2aWNlIjoibWlkZGxld2FyZSJ9.VKb-yT2Zz2e4j7R5ssXzU0Mj5MrQ7yxP1H1YRPFmlVANhOYwadSk-5GepYUBz19KASD0QjwLTWtOKLR63Y_R9g";

        Assert.True(YemeksepetiMiddlewareToken.IsValid("Bearer " + example, "123", Now));
        Assert.True(YemeksepetiMiddlewareToken.IsValid("bearer " + example, "123", Now));
        Assert.False(YemeksepetiMiddlewareToken.IsValid("Bearer " + example, "1234", Now));
        Assert.False(YemeksepetiMiddlewareToken.IsValid(example, "123", Now));
    }

    [Fact]
    public void Token_Refuses_OtherAlgorithms_MissingServiceClaim_TamperedPayload_AndTimeOutsideItsWindow()
    {
        Assert.True(YemeksepetiMiddlewareToken.IsValid(Jwt(), Secret, Now));
        Assert.False(YemeksepetiMiddlewareToken.IsValid(Jwt(alg: "HS256"), Secret, Now));
        Assert.False(YemeksepetiMiddlewareToken.IsValid(Jwt(alg: "none"), Secret, Now));
        Assert.False(YemeksepetiMiddlewareToken.IsValid(Jwt(claims: new { service = "other" }), Secret, Now));
        Assert.False(YemeksepetiMiddlewareToken.IsValid(Jwt(claims: new { name = "middleware" }), Secret, Now));
        Assert.False(YemeksepetiMiddlewareToken.IsValid(Jwt(claims: new { service = "middleware", exp = Now.AddMinutes(-2).ToUnixTimeSeconds() }), Secret, Now));
        Assert.True(YemeksepetiMiddlewareToken.IsValid(Jwt(claims: new { service = "middleware", exp = Now.AddMinutes(5).ToUnixTimeSeconds() }), Secret, Now));
        Assert.False(YemeksepetiMiddlewareToken.IsValid(Jwt(claims: new { service = "middleware", nbf = Now.AddMinutes(5).ToUnixTimeSeconds() }), Secret, Now));
        Assert.False(YemeksepetiMiddlewareToken.IsValid(Jwt(claims: new { service = "middleware", exp = "tomorrow" }), Secret, Now));

        var parts = Jwt()["Bearer ".Length..].Split('.');
        var forged = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { service = "middleware", admin = true }));
        Assert.False(YemeksepetiMiddlewareToken.IsValid($"Bearer {parts[0]}.{forged}.{parts[2]}", Secret, Now));
        Assert.False(YemeksepetiMiddlewareToken.IsValid("Bearer a.b", Secret, Now));
        Assert.False(YemeksepetiMiddlewareToken.IsValid("Bearer !!.??.**", Secret, Now));
        Assert.False(YemeksepetiMiddlewareToken.IsValid(null, Secret, Now));
        Assert.False(YemeksepetiMiddlewareToken.IsValid(Jwt(), string.Empty, Now));
    }

    // ── Dispatch mapping ────────────────────────────────────────────────────────

    [Fact]
    public void Mapper_ReadsTheDocumentedFields_AndKeepsTheWholeBody()
    {
        var json = DispatchBody("tok-1", expedition: "delivery", withAddress: true);

        var order = YemeksepetiDispatchMapper.TryMap("wasla-test-hb-54", json, out var problem);

        Assert.Null(problem);
        Assert.NotNull(order);
        Assert.Equal(ProviderPlatform.Yemeksepeti, order.Platform);
        Assert.Equal("tok-1", order.ExternalOrderId);
        Assert.Equal("ys-code-1", order.ExternalOrderCode);
        Assert.Equal("wasla-test-hb-54", order.ProviderStoreId);
        Assert.Equal("RECEIVED", order.ExternalStatus);
        Assert.Equal(new DateTime(2026, 12, 18, 11, 58, 0, DateTimeKind.Utc), order.OrderedAtUtc);
        Assert.Equal("Ayşe Yılmaz", order.CustomerName);
        Assert.Equal("+905551112233", order.CustomerPhone);
        Assert.Equal("Kapıda arayın", order.CustomerNote);
        // WAS-330: deliveryInstructions are the address directions, kept apart from the address text.
        Assert.Equal("Cumhuriyet Cd. No: 5, B, Kat: 2, Daire: 4 / Merkez, Akyazı", order.CustomerAddress);
        Assert.Equal("Siteye girişte sağ", order.CustomerAddressDirections);
        Assert.Null(order.CustomerCallCode);
        Assert.Equal(120m, order.Subtotal);
        Assert.Equal(12.5m, order.DeliveryFee);
        Assert.Equal(132.5m, order.Total);
        Assert.Equal(ProviderPaymentMethod.Cash, order.PaymentMethod);
        Assert.Equal(ProviderPaymentStatus.Pending, order.PaymentStatus);
        Assert.Equal(json, order.RawPayloadJson);

        var item = Assert.Single(order.Items);
        Assert.Equal("Köfte", item.ProductName);
        Assert.Equal(2, item.Quantity);
        Assert.Equal(60m, item.UnitPrice);
        Assert.Equal(120m, item.TotalPrice);
        Assert.Equal("Az pişmiş", item.Notes);
        Assert.Equal(["Pilav", "2 x Acı sos"], item.Options.Select(o => o.Name));
    }

    [Fact]
    public void Mapper_PickupAndOwnDeliveryOrders_HaveNoAddress()
    {
        var pickup = YemeksepetiDispatchMapper.TryMap("r", DispatchBody("tok-p", expedition: "pickup", withAddress: false), out _);
        var ownDelivery = YemeksepetiDispatchMapper.TryMap("r", DispatchBody("tok-o", expedition: "delivery", withAddress: false), out _);

        Assert.Equal(string.Empty, pickup!.CustomerAddress);
        Assert.Equal(string.Empty, ownDelivery!.CustomerAddress);
        Assert.Null(pickup.CustomerAddressDirections);
        Assert.Null(ownDelivery.CustomerAddressDirections);
    }

    /// <summary>
    /// WAS-330: blank delivery instructions are no directions, a value that is not a string is ignored, and a long one is
    /// cut to the column's 500 characters, so it never fails the save.
    /// </summary>
    [Theory]
    [InlineData("\"   \"", null)]
    [InlineData("null", null)]
    [InlineData("42", null)]
    [InlineData("\"  Zil bozuk, arayın  \"", "Zil bozuk, arayın")]
    public void Mapper_DeliveryInstructions_AreTheDirections(string instructions, string? expected)
    {
        var json = DispatchBody("tok-d", expedition: "delivery", withAddress: true)
            .Replace("\"deliveryInstructions\":\"Siteye girişte sağ\"", "\"deliveryInstructions\":" + instructions, StringComparison.Ordinal);

        var order = YemeksepetiDispatchMapper.TryMap("r", json, out _);

        Assert.Equal(expected, order!.CustomerAddressDirections);
        Assert.Equal("Cumhuriyet Cd. No: 5, B, Kat: 2, Daire: 4 / Merkez, Akyazı", order.CustomerAddress);
    }

    [Fact]
    public void Mapper_LongDeliveryInstructions_AreCutToTheColumn()
    {
        var json = DispatchBody("tok-l", expedition: "delivery", withAddress: true)
            .Replace("Siteye girişte sağ", new string('y', 700), StringComparison.Ordinal);

        var order = YemeksepetiDispatchMapper.TryMap("r", json, out _);

        Assert.Equal(new string('y', 500), order!.CustomerAddressDirections);
    }

    /// <summary>
    /// WAS-318: the plugin API's three order types ("Identify order type"): <c>expeditionType</c> pickup is a pickup;
    /// delivery with a <c>riderPickupTime</c> is an Own Delivery Order (a Delivery Hero rider); delivery with it null is a
    /// Vendor Delivery Order (the restaurant's courier).
    /// </summary>
    [Theory]
    [InlineData("pickup", false, ProviderFulfillmentMode.CustomerPickup)]
    [InlineData("delivery", false, ProviderFulfillmentMode.PlatformCourier)]
    [InlineData("delivery", true, ProviderFulfillmentMode.RestaurantCourier)]
    public void Mapper_ReadsTheOrderType_AsTheFulfillmentMode(string expedition, bool vendorDelivery, ProviderFulfillmentMode expected)
    {
        var order = YemeksepetiDispatchMapper.TryMap("r", DispatchBody("tok-t", expedition, withAddress: vendorDelivery), out var problem);

        Assert.Null(problem);
        Assert.Equal(expected, order!.FulfillmentMode);
    }

    /// <summary>Shapes the plugin API does not document are unknown, never a guess, and never refuse the order.</summary>
    [Theory]
    [InlineData("""{"token":"t"}""")]
    [InlineData("""{"expeditionType":null}""")]
    [InlineData("""{"expeditionType":"dinein"}""")]
    [InlineData("""{"expeditionType":"delivery"}""")]
    [InlineData("""{"expeditionType":"delivery","delivery":null}""")]
    [InlineData("""{"expeditionType":"delivery","delivery":{"expectedDeliveryTime":"2026-12-18T12:45:00Z"}}""")]
    [InlineData("""{"expeditionType":"delivery","delivery":{"riderPickupTime":1766059200}}""")]
    public void OrderType_UndocumentedShapes_AreUnknown(string json)
    {
        using var document = JsonDocument.Parse(json);

        Assert.Null(YemeksepetiOrderType.FulfillmentMode(document.RootElement));
    }

    [Theory]
    [InlineData("""{"expeditionType":"PICKUP"}""", ProviderFulfillmentMode.CustomerPickup)]
    [InlineData("""{"expeditionType":"delivery","delivery":{"riderPickupTime":""}}""", ProviderFulfillmentMode.RestaurantCourier)]
    [InlineData("""{"expeditionType":"delivery","delivery":{"riderPickupTime":"2026-12-18T12:20:00Z"}}""", ProviderFulfillmentMode.PlatformCourier)]
    public void OrderType_DocumentedShapes_AreRead(string json, ProviderFulfillmentMode expected)
    {
        using var document = JsonDocument.Parse(json);

        Assert.Equal(expected, YemeksepetiOrderType.FulfillmentMode(document.RootElement));
    }

    [Theory]
    [InlineData("{not json", "json-not-readable")]
    [InlineData("[]", "order-validation-error")]
    [InlineData("{\"products\":[]}", "order-validation-error: token")]
    [InlineData("{\"token\":\"t\"}", "order-validation-error: products")]
    [InlineData("{\"token\":\"t\",\"products\":[{\"quantity\":\"1\"}]}", "order-validation-error: product name")]
    public void Mapper_RefusesBodiesThatAreNotAnOrder(string json, string expected)
    {
        Assert.Null(YemeksepetiDispatchMapper.TryMap("r", json, out var problem));
        Assert.Equal(expected, problem);
    }

    // ── Receiver settings ──────────────────────────────────────────────────────

    [Fact]
    public void Options_Off_NeedNothing_On_NeedASecret_AndNoRestaurantList()
    {
        Assert.Empty(new YemeksepetiDirectOptions().Validate());

        var failures = new YemeksepetiDirectOptions
        {
            Enabled = true,
            PluginSecret = "short",
            MaxBodyBytes = 2 * 1024 * 1024
        }.Validate();

        Assert.Contains(failures, f => f.Contains("PluginSecret", StringComparison.Ordinal));
        Assert.Contains(failures, f => f.Contains("MaxBodyBytes", StringComparison.Ordinal));
        Assert.DoesNotContain(failures, f => f.Contains("short", StringComparison.Ordinal));
        // WAS-328: which tenant serves a Remote ID is each restaurant's setup in CentralDb, not a configured list.
        Assert.Empty(new YemeksepetiDirectOptions { Enabled = true, PluginSecret = Secret }.Validate());
    }

    // ── Middleware client ───────────────────────────────────────────────────────

    [Fact]
    public async Task Accept_UsesTheOrdersStatedTime_WhenItIsFarEnoughAhead_AndReusesTheToken()
    {
        var middleware = new RecordingHandler();
        var client = Client(middleware, new FixedTime(Now));
        var order = Reference("tok-1", expected: "2026-12-18T12:40:00Z");

        await client.AcceptOrderAsync(Connection(), order, preparationMinutes: 0, CancellationToken.None);
        await client.AcceptOrderAsync(Connection(), order, preparationMinutes: 0, CancellationToken.None);

        Assert.Equal(["POST /v2/login", "POST /v2/order/status/tok-1", "POST /v2/order/status/tok-1"], middleware.Lines);
        using var body = JsonDocument.Parse(middleware.Bodies[1]);
        Assert.Equal("order_accepted", body.RootElement.GetProperty("status").GetString());
        Assert.Equal("2026-12-18T12:40:00.000Z", body.RootElement.GetProperty("acceptanceTime").GetString());
        Assert.False(body.RootElement.TryGetProperty("reason", out _));
    }

    [Theory]
    [InlineData("2026-12-18T12:01:00Z", 0, "2026-12-18T12:20:00.000Z")]
    [InlineData(null, 0, "2026-12-18T12:20:00.000Z")]
    [InlineData(null, 35, "2026-12-18T12:35:00.000Z")]
    [InlineData(null, 1, "2026-12-18T12:03:00.000Z")]
    public async Task Accept_ReplacesATimeTooCloseOrMissing_WithATimeAtLeastThreeMinutesAhead(string? expected, int preparationMinutes, string sent)
    {
        var middleware = new RecordingHandler();

        await Client(middleware, new FixedTime(Now)).AcceptOrderAsync(Connection(), Reference("tok-2", expected), preparationMinutes, CancellationToken.None);

        using var body = JsonDocument.Parse(middleware.Bodies[1]);
        Assert.Equal(sent, body.RootElement.GetProperty("acceptanceTime").GetString());
    }

    [Fact]
    public async Task Accept_OfAPickupOrder_UsesItsPickupTime()
    {
        var middleware = new RecordingHandler();
        var payload = """{"token":"tok-p","expeditionType":"pickup","pickup":{"pickupTime":"2026-12-18T12:30:00Z"},"callbackUrls":{"orderAcceptedUrl":"https://middleware.example/v2/order/status/tok-p"}}""";

        await Client(middleware, new FixedTime(Now)).AcceptOrderAsync(Connection(), new ProviderOrderReference("tok-p", payload), 0, CancellationToken.None);

        using var body = JsonDocument.Parse(middleware.Bodies[1]);
        Assert.Equal("2026-12-18T12:30:00.000Z", body.RootElement.GetProperty("acceptanceTime").GetString());
    }

    // ── Handover (WAS-320) ──────────────────────────────────────────────────────

    /// <summary>
    /// Update Order Status with <c>order_picked_up</c> (shared-components.yaml: a body with only the status) to the order's
    /// <c>callbackUrls.orderPickedUpUrl</c>, for the two order types the contract allows it for: a pickup, when the customer
    /// collected it, and a vendor delivery, when the restaurant's own courier left with it (WAS-319).
    /// </summary>
    [Theory]
    [InlineData(false, """{"token":"tok-h","expeditionType":"pickup","pickup":{"pickupTime":"2026-12-18T12:30:00Z","pickupCode":""}""")]
    [InlineData(true, """{"token":"tok-h","expeditionType":"delivery","delivery":{"riderPickupTime":null,"expectedDeliveryTime":"2026-12-18T12:45:00Z"}""")]
    public async Task Handover_SendsOrderPickedUp_ToThePickedUpCallback(bool courierLeft, string orderStart)
    {
        var middleware = new RecordingHandler();
        var payload = orderStart + ""","callbackUrls":{"orderAcceptedUrl":"https://middleware.example/v2/order/status/tok-h","orderPickedUpUrl":"https://middleware.example/v2/order/status/tok-h"}}""";
        var order = new ProviderOrderReference("tok-h", payload);

        if (courierLeft)
            await Client(middleware).MarkShippedAsync(Connection(), order, CancellationToken.None);
        else
            await Client(middleware).MarkDeliveredAsync(Connection(), order, CancellationToken.None);

        Assert.Equal(["POST /v2/login", "POST /v2/order/status/tok-h"], middleware.Lines);
        using var body = JsonDocument.Parse(middleware.Bodies[1]);
        Assert.Equal("""{"status":"order_picked_up"}""", JsonSerializer.Serialize(body.RootElement));
    }

    /// <summary>
    /// The contract allows <c>order_picked_up</c> "only for vendor delivery and pickup orders": an Own Delivery Order (a
    /// Delivery Hero rider), an order whose type the payload does not show, a missing or foreign callback, and the call
    /// by order id alone all fail before any request or credential.
    /// </summary>
    [Theory]
    [InlineData("""{"token":"tok-h","expeditionType":"delivery","delivery":{"riderPickupTime":"2026-12-18T12:20:00Z"},"callbackUrls":{"orderPickedUpUrl":"https://middleware.example/v2/order/status/tok-h"}}""")]
    [InlineData("""{"token":"tok-h","callbackUrls":{"orderPickedUpUrl":"https://middleware.example/v2/order/status/tok-h"}}""")]
    [InlineData("""{"token":"tok-h","expeditionType":"pickup","callbackUrls":{"orderAcceptedUrl":"https://middleware.example/v2/order/status/tok-h"}}""")]
    [InlineData("""{"token":"tok-h","expeditionType":"pickup","callbackUrls":{"orderPickedUpUrl":"https://attacker.example/v2/order/status/tok-h"}}""")]
    [InlineData("""{"token":"tok-other","expeditionType":"pickup","callbackUrls":{"orderPickedUpUrl":"https://middleware.example/v2/order/status/tok-h"}}""")]
    public async Task Handover_OfAnOrderTheContractDoesNotAllow_FailsBeforeAnyRequestOrCredential(string payload)
    {
        var middleware = new RecordingHandler();
        var credentials = new CountingCredentials();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Client(middleware).MarkDeliveredAsync(Connection(credentials), new ProviderOrderReference("tok-h", payload), CancellationToken.None));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            Client(middleware).MarkDeliveredAsync(Connection(credentials), "tok-h", CancellationToken.None));

        Assert.Empty(middleware.Lines);
        Assert.Equal(0, credentials.Calls);
    }

    /// <summary>
    /// "On the way" is reported only for the restaurant's own courier: a pickup, a Delivery Hero rider's order, an unknown
    /// type, a foreign callback, another order's payload, and the call by order id alone fail before any request or
    /// credential. A vendor delivery has no delivered report, so the delivered call fails for it too.
    /// </summary>
    [Theory]
    [InlineData("""{"token":"tok-h","expeditionType":"pickup","callbackUrls":{"orderPickedUpUrl":"https://middleware.example/v2/order/status/tok-h"}}""")]
    [InlineData("""{"token":"tok-h","expeditionType":"delivery","delivery":{"riderPickupTime":"2026-12-18T12:20:00Z"},"callbackUrls":{"orderPickedUpUrl":"https://middleware.example/v2/order/status/tok-h"}}""")]
    [InlineData("""{"token":"tok-h","callbackUrls":{"orderPickedUpUrl":"https://middleware.example/v2/order/status/tok-h"}}""")]
    [InlineData("""{"token":"tok-h","expeditionType":"delivery","delivery":{"riderPickupTime":null},"callbackUrls":{"orderPickedUpUrl":"https://attacker.example/v2/order/status/tok-h"}}""")]
    [InlineData("""{"token":"tok-other","expeditionType":"delivery","delivery":{"riderPickupTime":null},"callbackUrls":{"orderPickedUpUrl":"https://middleware.example/v2/order/status/tok-h"}}""")]
    public async Task OnTheWay_OfAnOrderNoOwnCourierCarries_FailsBeforeAnyRequestOrCredential(string payload)
    {
        var middleware = new RecordingHandler();
        var credentials = new CountingCredentials();
        const string vendorDelivery = """{"token":"tok-h","expeditionType":"delivery","delivery":{"riderPickupTime":null},"callbackUrls":{"orderPickedUpUrl":"https://middleware.example/v2/order/status/tok-h"}}""";

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Client(middleware).MarkShippedAsync(Connection(credentials), new ProviderOrderReference("tok-h", payload), CancellationToken.None));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            Client(middleware).MarkShippedAsync(Connection(credentials), "tok-h", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Client(middleware).MarkDeliveredAsync(Connection(credentials), new ProviderOrderReference("tok-h", vendorDelivery), CancellationToken.None));

        Assert.Empty(middleware.Lines);
        Assert.Equal(0, credentials.Calls);
    }

    /// <summary>The contract: an order without a picked-up address skips the event, so the courier's step still succeeds.</summary>
    [Fact]
    public async Task OnTheWay_WithoutAPickedUpAddress_SendsNothing()
    {
        var middleware = new RecordingHandler();
        var credentials = new CountingCredentials();
        const string payload = """{"token":"tok-h","expeditionType":"delivery","delivery":{"riderPickupTime":null},"callbackUrls":{"orderAcceptedUrl":"https://middleware.example/v2/order/status/tok-h"}}""";

        await Client(middleware).MarkShippedAsync(Connection(credentials), new ProviderOrderReference("tok-h", payload), CancellationToken.None);

        Assert.Empty(middleware.Lines);
        Assert.Equal(0, credentials.Calls);
    }

    [Fact]
    public async Task Handover_ARefusedAnswer_IsAProviderFailureWithItsStatus()
    {
        var middleware = new RecordingHandler { StatusAnswer = HttpStatusCode.Conflict };
        var payload = """{"token":"tok-h","expeditionType":"pickup","callbackUrls":{"orderPickedUpUrl":"https://middleware.example/v2/order/status/tok-h"}}""";

        var failure = await Assert.ThrowsAsync<ProviderRequestException>(() =>
            Client(middleware).MarkDeliveredAsync(Connection(), new ProviderOrderReference("tok-h", payload), CancellationToken.None));

        Assert.Equal(HttpStatusCode.Conflict, failure.StatusCode);
        Assert.Equal("OrderPickedUp", failure.Operation);
    }

    // ── Mark ready (WAS-338) ────────────────────────────────────────────────────

    private const string PreparedUrl = "https://middleware.example/v2/orders/tok-r/preparation-completed";

    /// <summary>
    /// "Mark an order as prepared" (middlewareExternalApi.yaml): <c>POST</c> without a request body to the order's
    /// <c>callbackUrls.orderPreparedUrl</c>, only for an Own Delivery Order, which a Delivery Hero rider collects.
    /// </summary>
    [Fact]
    public async Task MarkReady_OfAnOwnDeliveryOrder_PostsPreparationCompleted_WithoutABody()
    {
        var middleware = new RecordingHandler();
        var payload = $$$"""{"token":"tok-r","expeditionType":"delivery","delivery":{"riderPickupTime":"2026-12-18T12:20:00Z"},"callbackUrls":{"orderPreparedUrl":"{{{PreparedUrl}}}"}}""";

        await Client(middleware).MarkInvoicedAsync(Connection(), new ProviderOrderReference("tok-r", payload), CancellationToken.None);

        Assert.Equal(["POST /v2/login", "POST /v2/orders/tok-r/preparation-completed"], middleware.Lines);
        Assert.Equal(string.Empty, middleware.Bodies[1]);
    }

    /// <summary>
    /// No rider waits for a pickup or a vendor-delivery order, and the contract allows the call for rider orders only: Mark
    /// ready sends nothing for them. An Own Delivery Order without a prepared address skips the event, as the contract says.
    /// </summary>
    [Theory]
    [InlineData($$$"""{"token":"tok-r","expeditionType":"pickup","pickup":{"pickupTime":"2026-12-18T12:30:00Z"},"callbackUrls":{"orderPreparedUrl":"{{{PreparedUrl}}}"}}""")]
    [InlineData($$$"""{"token":"tok-r","expeditionType":"delivery","delivery":{"riderPickupTime":null},"callbackUrls":{"orderPreparedUrl":"{{{PreparedUrl}}}"}}""")]
    [InlineData("""{"token":"tok-r","expeditionType":"delivery","delivery":{"riderPickupTime":"2026-12-18T12:20:00Z"},"callbackUrls":{}}""")]
    public async Task MarkReady_OfOrdersNoRiderWaitsFor_SendsNothing(string payload)
    {
        var middleware = new RecordingHandler();
        var credentials = new CountingCredentials();

        await Client(middleware).MarkInvoicedAsync(Connection(credentials), new ProviderOrderReference("tok-r", payload), CancellationToken.None);

        Assert.Empty(middleware.Lines);
        Assert.Equal(0, credentials.Calls);
    }

    [Theory]
    [InlineData("""{"token":"tok-r","callbackUrls":{"orderPreparedUrl":"https://middleware.example/v2/orders/tok-r/preparation-completed"}}""")]
    [InlineData("""{"token":"tok-r","expeditionType":"delivery","delivery":{"riderPickupTime":"2026-12-18T12:20:00Z"},"callbackUrls":{"orderPreparedUrl":"https://attacker.example/v2/orders/tok-r/preparation-completed"}}""")]
    [InlineData("""{"token":"tok-other","expeditionType":"delivery","delivery":{"riderPickupTime":"2026-12-18T12:20:00Z"},"callbackUrls":{"orderPreparedUrl":"https://middleware.example/v2/orders/tok-r/preparation-completed"}}""")]
    public async Task MarkReady_OfAnUnknownTypeOrAForeignCallback_FailsBeforeAnyRequestOrCredential(string payload)
    {
        var middleware = new RecordingHandler();
        var credentials = new CountingCredentials();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Client(middleware).MarkInvoicedAsync(Connection(credentials), new ProviderOrderReference("tok-r", payload), CancellationToken.None));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            Client(middleware).MarkInvoicedAsync(Connection(credentials), "tok-r", CancellationToken.None));

        Assert.Empty(middleware.Lines);
        Assert.Equal(0, credentials.Calls);
    }

    [Fact]
    public void Mapper_ReadsThePickupCodeAndTime_AndLeavesAnEmptyCodeUnknown()
    {
        var withCode = DispatchBody("tok-p1", expedition: "pickup", withAddress: false)
            .Replace("\"unknownFutureField\"", "\"pickup\":{\"pickupTime\":\"2026-12-18T12:30:00.000Z\",\"pickupCode\":\" AB12 \",\"pickupCity\":\"\",\"pickupAddress\":\"\"},\"unknownFutureField\"", StringComparison.Ordinal);
        var emptyCode = withCode.Replace("\" AB12 \"", "\"\"", StringComparison.Ordinal);
        var delivery = DispatchBody("tok-d1", expedition: "delivery", withAddress: true);

        var pickup = YemeksepetiDispatchMapper.TryMap("r", withCode, out _)!;
        var noCode = YemeksepetiDispatchMapper.TryMap("r", emptyCode, out _)!;
        var courier = YemeksepetiDispatchMapper.TryMap("r", delivery, out _)!;

        Assert.Equal("AB12", pickup.PickupCode);
        Assert.Equal(new DateTime(2026, 12, 18, 12, 30, 0, DateTimeKind.Utc), pickup.PickupAtUtc);
        Assert.Null(noCode.PickupCode);
        Assert.Equal(pickup.PickupAtUtc, noCode.PickupAtUtc);
        Assert.Null(courier.PickupCode);
        Assert.Null(courier.PickupAtUtc);
    }

    [Theory]
    [InlineData(1, "CLOSED")]
    [InlineData(2, "ITEM_UNAVAILABLE")]
    [InlineData(3, "TOO_BUSY")]
    [InlineData(4, "TECHNICAL_PROBLEM")]
    [InlineData(5, "MENU_ACCOUNT_SETTINGS")]
    public async Task Reject_SendsTheReasonsDeliveryHeroCode_ToTheRejectedCallback(int reasonId, string code)
    {
        var middleware = new RecordingHandler();

        await Client(middleware).RejectOrderAsync(Connection(), Reference("tok-3", null, rejected: "https://middleware.example/v2/order/status/tok-3/rejected"), reasonId, CancellationToken.None);

        Assert.Equal("POST /v2/order/status/tok-3/rejected", middleware.Lines[1]);
        using var body = JsonDocument.Parse(middleware.Bodies[1]);
        Assert.Equal("order_rejected", body.RootElement.GetProperty("status").GetString());
        Assert.Equal(code, body.RootElement.GetProperty("reason").GetString());
    }

    public static TheoryData<string, string?> UnusableCallbacks => new()
    {
        { "another host", "https://attacker.example/v2/order/status/tok-4" },
        { "plain http", "http://middleware.example/v2/order/status/tok-4" },
        { "another port", "https://middleware.example:8443/v2/order/status/tok-4" },
        { "user info", "https://user:pw@middleware.example/v2/order/status/tok-4" },
        { "relative", "/v2/order/status/tok-4" },
        { "missing", null }
    };

    [Theory]
    [MemberData(nameof(UnusableCallbacks))]
    public async Task ACallbackOffTheMiddlewareHost_FailsBeforeAnyRequestOrCredential(string _, string? callback)
    {
        var middleware = new RecordingHandler();
        var credentials = new CountingCredentials();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Client(middleware).AcceptOrderAsync(Connection(credentials), Reference("tok-4", null, accepted: callback), 0, CancellationToken.None));

        Assert.Empty(middleware.Lines);
        Assert.Equal(0, credentials.Calls);
    }

    [Fact]
    public async Task ASeparateCallbackHost_GetsAcceptAndReject_WhileTheLoginStaysOnTheMiddleware()
    {
        // Yemeksepeti production (WAS-329): orders name a callback host that is not the login host.
        const string callback = "https://callbacks.example/v2/order/status/tok-7";
        var middleware = new RecordingHandler();
        var client = Client(middleware, callbackBaseUrl: "https://callbacks.example");

        await client.AcceptOrderAsync(Connection(), Reference("tok-7", null, accepted: callback), 0, CancellationToken.None);
        await client.RejectOrderAsync(Connection(), Reference("tok-7", null, rejected: callback + "/rejected"), 3, CancellationToken.None);

        Assert.Equal(["POST /v2/login", "POST /v2/order/status/tok-7", "POST /v2/order/status/tok-7/rejected"], middleware.Lines);
        Assert.Equal(["middleware.example", "callbacks.example", "callbacks.example"], middleware.Hosts);
    }

    [Theory]
    [InlineData("https://attacker.example/v2/order/status/tok-8")]
    [InlineData("https://middleware.example/v2/order/status/tok-8")]
    [InlineData("https://sub.callbacks.example/v2/order/status/tok-8")]
    [InlineData("https://callbacks.example.attacker.example/v2/order/status/tok-8")]
    [InlineData("https://callbacks.example:8443/v2/order/status/tok-8")]
    [InlineData("https://callbacks.example@attacker.example/v2/order/status/tok-8")]
    [InlineData("http://callbacks.example/v2/order/status/tok-8")]
    public async Task WithASeparateCallbackHost_EveryOtherAddress_FailsBeforeAnyRequestOrCredential(string callback)
    {
        var middleware = new RecordingHandler();
        var credentials = new CountingCredentials();
        var client = Client(middleware, callbackBaseUrl: "https://callbacks.example");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.AcceptOrderAsync(Connection(credentials), Reference("tok-8", null, accepted: callback), 0, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.RejectOrderAsync(Connection(credentials), Reference("tok-8", null, rejected: callback), 1, CancellationToken.None));

        Assert.Empty(middleware.Lines);
        Assert.Equal(0, credentials.Calls);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("https://callbacks.example", true)]
    [InlineData("https://callbacks.example/", true)]
    [InlineData("https://callbacks.example:8443", true)]
    [InlineData("http://callbacks.example", false)]
    [InlineData("callbacks.example", false)]
    [InlineData("https://callbacks.example/v2", false)]
    [InlineData("https://callbacks.example/?a=1", false)]
    [InlineData("https://user:pw@callbacks.example", false)]
    public void TheCallbackHostSetting_IsCheckedAtStartup_InRealModeOnly(string? value, bool valid)
    {
        Assert.Null(StartupFailure("Mock", value));
        var failure = StartupFailure("Real", value);
        if (valid)
            Assert.Null(failure);
        else
            Assert.Contains("Platform:Yemeksepeti:CallbackBaseUrl", Assert.IsType<OptionsValidationException>(failure).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnusableStoredOrdersAndReasons_FailBeforeAnyRequest()
    {
        var middleware = new RecordingHandler();
        var client = Client(middleware);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.AcceptOrderAsync(Connection(), new ProviderOrderReference("tok-5", "{not json"), 0, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.AcceptOrderAsync(Connection(), Reference("another-token", null), 0, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.RejectOrderAsync(Connection(), Reference("tok-5", null), reasonId: null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.RejectOrderAsync(Connection(), Reference("tok-5", null), reasonId: 621, CancellationToken.None));
        Assert.Throws<NotSupportedException>(() => { _ = client.AcceptOrderAsync(Connection(), "tok-5", 0, CancellationToken.None); });

        Assert.Empty(middleware.Lines);
    }

    [Fact]
    public async Task ARejectedToken_IsDiscarded_AndTheFailureNamesNoTokenOrBody()
    {
        var middleware = new RecordingHandler { StatusAnswer = HttpStatusCode.Unauthorized };
        var client = Client(middleware);

        var failure = await Assert.ThrowsAsync<ProviderRequestException>(() =>
            client.AcceptOrderAsync(Connection(), Reference("tok-6", null), 0, CancellationToken.None));
        middleware.StatusAnswer = HttpStatusCode.OK;
        await client.AcceptOrderAsync(Connection(), Reference("tok-6", null), 0, CancellationToken.None);

        Assert.Equal(HttpStatusCode.Unauthorized, failure.StatusCode);
        Assert.DoesNotContain("token-", failure.Message, StringComparison.Ordinal);
        Assert.Equal(["POST /v2/login", "POST /v2/order/status/tok-6", "POST /v2/login", "POST /v2/order/status/tok-6"], middleware.Lines);
    }

    [Fact]
    public async Task Fetch_ReturnsNoOrders_WithoutARequestOrCredential()
    {
        var middleware = new RecordingHandler();
        var credentials = new CountingCredentials();

        var orders = await Client(middleware).FetchOrdersAsync(Connection(credentials), new Wasla.Integrations.Platform.Dtos.OrderFetchWindow(Now.UtcDateTime.AddHours(-1), Now.UtcDateTime), CancellationToken.None);

        Assert.Empty(orders);
        Assert.Empty(middleware.Lines);
        Assert.Equal(0, credentials.Calls);
    }

    [Fact]
    public void RejectReasons_AreTheSameIdsOnBothSides_AndEachHasACode()
    {
        Assert.Equal(ProviderRejectReasons.Yemeksepeti, Wasla.Application.Orders.OrderRejectReasons.For(Wasla.Domain.Enums.FoodPlatform.Yemeksepeti));
        Assert.All(ProviderRejectReasons.Yemeksepeti, id => Assert.NotNull(ProviderRejectReasons.YemeksepetiReasonCode(id)));
        Assert.Null(ProviderRejectReasons.YemeksepetiReasonCode(6));
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private static string Jwt(string alg = "HS512", object? claims = null)
    {
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { typ = "JWT", alg }));
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(claims ?? new { service = "middleware" }));
        var data = Encoding.ASCII.GetBytes(header + "." + payload);
        var key = Encoding.UTF8.GetBytes(Secret);
        var signature = alg switch
        {
            "HS256" => HMACSHA256.HashData(key, data),
            "none" => [],
            _ => HMACSHA512.HashData(key, data)
        };
        return "Bearer " + header + "." + payload + "." + (signature.Length == 0 ? "AA" : Base64Url(signature));
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string DispatchBody(string token, string expedition, bool withAddress)
    {
        var address = withAddress
            ? """{"street":"Cumhuriyet Cd.","number":"5","building":"B","floor":"2","flatNumber":"4","deliveryArea":"Merkez","city":"Akyazı","deliveryInstructions":"Siteye girişte sağ"}"""
            : "null";
        return $$"""
            {"token":"{{token}}","code":"ys-code-1","createdAt":"2026-12-18T14:58:00+03:00",
             "customer":{"firstName":"Ayşe","lastName":"Yılmaz","mobilePhone":"+905551112233"},
             "comments":{"customerComment":"Kapıda arayın"},
             "delivery":{"address":{{address}},"expectedDeliveryTime":"2026-12-18T12:45:00Z","riderPickupTime":{{(withAddress ? "null" : "\"2026-12-18T12:20:00Z\"")}}},
             "expeditionType":"{{expedition}}",
             "payment":{"status":"pending","type":"Kapıda nakit"},
             "price":{"deliveryFees":[{"name":"a","value":10},{"name":"b","value":2.5}],"grandTotal":"132.50","subTotal":"120.00"},
             "products":[{"id":"k1","name":"Köfte","quantity":"2","unitPrice":"60.00","paidPrice":"120.00","comment":"Az pişmiş",
               "selectedToppings":[{"name":"Pilav","price":"0","quantity":1,"children":[{"name":"Acı sos","price":"0","quantity":2}]}]}],
             "unknownFutureField":[1,2,3]}
            """;
    }

    // --- Taking products out (WAS-375) ---

    [Fact]
    public async Task RemoveItems_SendsWholeProductsAsARemoval_AndFewerAsWhatIsLeft_ToTheOrdersOwnAddress()
    {
        var middleware = new RecordingHandler { StatusAnswer = HttpStatusCode.Accepted };

        await Client(middleware).RemoveItemsAsync(
            Connection(), ModifiableOrder(), [new ProviderItemRemoval(0, "Köfte", 2, 2), new ProviderItemRemoval(2, "Lahmacun", 3, 2)], CancellationToken.None);

        Assert.Equal(["POST /v2/login", "POST /v2/order/tok-m/modifications/product"], middleware.Lines);
        Assert.Equal(
            """
            {"modifications":{"products":[{"id":"k1","remoteCode":"pos-1","modification":{"type":"REMOVAL"}},{"id":"k3","remoteCode":"pos-3","quantity":"1","modification":{"type":"CHANGE","properties":["quantity"]}}]}}
            """.Trim(),
            middleware.Bodies[1]);
    }

    public static TheoryData<string, int, string, int, int> ChoicesThatAreNotTheOrders => new()
    {
        { "no such line", 9, "Köfte", 2, 2 },
        { "another product", 0, "Ayran", 2, 2 },
        { "another quantity", 0, "Köfte", 3, 3 },
        { "more than there are", 0, "Köfte", 2, 3 },
        { "none", 0, "Köfte", 2, 0 },
        { "two products with one id", 3, "Su", 1, 1 },
        { "no code", 5, "Çorba", 1, 1 },
        { "an empty code", 6, "Künefe", 1, 1 }
    };

    /// <summary>A choice that does not fit the stored order fails before a login, and so does one that would leave nothing.</summary>
    [Theory]
    [MemberData(nameof(ChoicesThatAreNotTheOrders))]
    public async Task RemoveItems_ThatAreNotTheOrders_SendNothing(string what, int line, string name, int of, int quantity)
    {
        var middleware = new RecordingHandler();
        var credentials = new CountingCredentials();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Client(middleware).RemoveItemsAsync(
            Connection(credentials), ModifiableOrder(), [new ProviderItemRemoval(line, name, of, quantity)], CancellationToken.None));

        Assert.True(middleware.Lines.Count == 0 && credentials.Calls == 0, what);
    }

    [Fact]
    public async Task RemoveItems_OfEverything_OrToAnotherHost_OrWithoutAnAddress_SendNothing()
    {
        var middleware = new RecordingHandler();
        var client = Client(middleware);
        ProviderItemRemoval[] all = [new(0, "Köfte", 2, 2), new(1, "Ayran", 1, 1)];
        const string Two = """[{"id":"k1","remoteCode":"pos-1","name":"Köfte","quantity":"2"},{"id":"k2","remoteCode":"pos-2","name":"Ayran","quantity":"1"}]""";

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RemoveItemsAsync(Connection(), ModifiableOrder(products: Two), all, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => client.RemoveItemsAsync(Connection(), ModifiableOrder(products: Two), [], CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RemoveItemsAsync(
            Connection(), ModifiableOrder("https://elsewhere.example/v2/order/tok-m/modifications/product", Two), [all[0]], CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RemoveItemsAsync(Connection(), ModifiableOrder("", Two), [all[0]], CancellationToken.None));

        Assert.Empty(middleware.Lines);
    }

    [Fact]
    public void ProductsAreKnownByCode_OnlyWithBothCodes_AndOnOneLine()
    {
        const YemeksepetiProductCode Known = YemeksepetiProductCode.Known, Twice = YemeksepetiProductCode.OnTwoLines, Missing = YemeksepetiProductCode.Missing;
        Assert.Equal([Known, Known, Known, Twice, Twice, Missing, Missing], YemeksepetiProducts.CodesOf(ModifiableOrder().StoredPayloadJson));
        foreach (var unreadable in new[] { null, "", "{", "[]", "{}", """{"products":{}}""" })
            Assert.Empty(YemeksepetiProducts.CodesOf(unreadable));
    }

    private static ProviderOrderReference ModifiableOrder(string url = "https://middleware.example/v2/order/tok-m/modifications/product", string? products = null) =>
        new("tok-m", $$"""
            {"token":"tok-m","expeditionType":"delivery","delivery":{"riderPickupTime":null},
             "callbackUrls":{"orderProductModificationUrl":"{{url}}"},
             "products":{{products ?? """
             [{"id":"k1","remoteCode":"pos-1","name":"Köfte","quantity":"2"},{"id":"k2","remoteCode":"pos-2","name":"Ayran","quantity":"1"},
              {"id":"k3","remoteCode":"pos-3","name":"Lahmacun","quantity":3},{"id":"k4","remoteCode":"pos-4","name":"Su","quantity":"1"},{"id":"k4","remoteCode":"pos-4","name":"Su","quantity":"1"},
              {"id":"k6","remoteCode":null,"name":"Çorba","quantity":"1"},{"id":"k7","remoteCode":" ","name":"Künefe","quantity":"1"}]
             """}}}
            """);

    private static ProviderOrderReference Reference(string token, string? expected, string? accepted = "default", string? rejected = "default")
    {
        var acceptedUrl = accepted == "default" ? $"https://middleware.example/v2/order/status/{token}" : accepted;
        var rejectedUrl = rejected == "default" ? $"https://middleware.example/v2/order/status/{token}" : rejected;
        var callbacks = new Dictionary<string, string?>();
        if (acceptedUrl is not null) callbacks["orderAcceptedUrl"] = acceptedUrl;
        if (rejectedUrl is not null) callbacks["orderRejectedUrl"] = rejectedUrl;
        var payload = JsonSerializer.Serialize(new
        {
            token = token == "another-token" ? "tok-stored" : token,
            expeditionType = "delivery",
            delivery = new { expectedDeliveryTime = expected },
            callbackUrls = callbacks
        });
        return new ProviderOrderReference(token, payload);
    }

    private static Exception? StartupFailure(string mode, string? callbackBaseUrl)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWaslaIntegrations(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Platforms:ProviderMode"] = mode,
                ["Platform:Yemeksepeti:CallbackBaseUrl"] = callbackBaseUrl
            })
            .Build());
        using var provider = services.BuildServiceProvider();
        return Record.Exception(() => provider.GetService<IStartupValidator>()?.Validate());
    }

    private static YemeksepetiFoodPlatformClient Client(RecordingHandler handler, TimeProvider? time = null, string callbackBaseUrl = "") =>
        new(
            new SingleClientFactory(new HttpClient(handler) { BaseAddress = new Uri("https://middleware.example/") }),
            Options.Create(new YemeksepetiOptions { BaseUrl = "https://middleware.example/", CallbackBaseUrl = callbackBaseUrl, TokenPath = "/v2/login" }),
            NullLogger<YemeksepetiFoodPlatformClient>.Instance,
            time ?? new FixedTime(Now));

    private static ProviderConnectionContext Connection(IProviderCredentialSource? credentials = null) =>
        new(Guid.Parse("6b0f6f0e-3c2b-4b3a-9c1d-0a1b2c3d4e5f"), ProviderPlatform.Yemeksepeti, "wasla-test-hb-54", null, null, true,
            credentials ?? new CountingCredentials());

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class CountingCredentials : IProviderCredentialSource
    {
        public int Calls { get; private set; }

        public Task<ProviderCredentials> GetCredentialsAsync(CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new ProviderCredentials("plugin-user", "plugin-password"));
        }
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private int _logins;

        public List<string> Lines { get; } = [];

        public List<string> Hosts { get; } = [];

        public List<string> Bodies { get; } = [];

        public HttpStatusCode StatusAnswer { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Lines.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            Hosts.Add(request.RequestUri.Host);
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            if (request.RequestUri.AbsolutePath == "/v2/login")
            {
                _logins++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"access_token":"token-{{_logins}}","expires_in":1800,"token_type":"bearer"}""", Encoding.UTF8, "application/json")
                };
            }

            Assert.Equal($"Bearer token-{_logins}", request.Headers.Authorization?.ToString());
            return new HttpResponseMessage(StatusAnswer) { Content = new StringContent("""{"code":"INVALID_REQUEST","message":"synthetic"}""") };
        }
    }
}
