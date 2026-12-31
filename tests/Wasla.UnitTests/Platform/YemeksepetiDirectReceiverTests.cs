using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Diagnostics;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Infrastructure.Sync;
using Wasla.Integrations.Platform.Yemeksepeti;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The Yemeksepeti Direct-flow plugin endpoints (WAS-306) through the real Wasla.Api pipeline over a SQLite CentralDb and
/// SQLite tenant databases, with the test restaurant's Remote ID <c>wasla-test-hb-54</c>. Each Remote ID is routed by its
/// restaurant setup in CentralDb (WAS-328), read on every request. Accept and reject run Real mode against an in-memory
/// Delivery Hero middleware, with Wasla's plugin credentials from the server's configuration. Every value is synthetic;
/// the order follows the documented dispatch schema.
/// </summary>
public sealed class YemeksepetiDirectReceiverTests : IAsyncLifetime
{
    private const string Secret = "synthetic-plugin-secret-for-tests-0123456789";
    private const string RemoteId = "wasla-test-hb-54";
    // Alpha's earlier setup, retired when its connection was removed: its Remote ID routes nothing any more.
    private const string OtherRemoteId = "wasla-test-hb-99";
    // Beta's setup, while Beta's connection names Alpha's Remote ID: neither routes an order to Beta.
    private const string BetaRemoteId = "wasla-test-beta-1";
    private const string Middleware = "https://middleware.example";
    private const string NonTenantHost = "api.wasla.test";

    private DirectoryInfo _keys = null!;
    private TenantSessionWebHost _web = null!;
    private TenantSessionApiHost _api = null!;
    private readonly FakeMiddleware _middleware = new();
    private readonly string _captureFolder = Path.Combine(Path.GetTempPath(), "wasla-ys-capture-" + Guid.NewGuid().ToString("N"));

    public ValueTask InitializeAsync()
    {
        _keys = Directory.CreateTempSubdirectory("wasla-ys-direct-keys-");
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_api is not null)
            await _api.DisposeAsync();
        if (_web is not null)
            await _web.DisposeAsync();
        try { _keys.Delete(recursive: true); } catch (IOException) { }
        try { if (Directory.Exists(_captureFolder)) Directory.Delete(_captureFolder, recursive: true); } catch (IOException) { }
    }

    private async Task StartAsync(
        bool enabled = true,
        bool real = false,
        bool settingsRow = false,
        bool seedSetups = true,
        bool autoApprove = false,
        bool apiStopsBeforeTheApproval = false,
        bool capture = false,
        bool recordsFail = false)
    {
        _web = await TenantSessionWebHost.StartAsync(_keys);
        _web.Tenants.Seed(_web.AlphaId, db =>
        {
            db.PlatformConnections.Add(new PlatformConnection
            {
                Platform = FoodPlatform.Yemeksepeti,
                StoreId = RemoteId,
                // A connection made before WAS-328 may still hold credentials; Wasla never uses them for Yemeksepeti.
                EncryptedApiKey = "fake-encrypted:stored-user",
                EncryptedApiSecret = "fake-encrypted:stored-password",
                EncryptionKeyVersion = 1,
                IsActive = true
            });
            if (settingsRow || autoApprove)
            {
                db.TenantOperationalSettings.Add(new TenantOperationalSettings
                {
                    Id = Guid.Parse("00000000-0000-0000-0000-000000000001"),
                    OperationalMode = TenantOperationalMode.Live,
                    AutoApproveNewOrders = autoApprove
                });
            }
        });
        _web.Tenants.Seed(_web.BetaId, db => db.PlatformConnections.Add(new PlatformConnection
        {
            Platform = FoodPlatform.Yemeksepeti,
            StoreId = RemoteId,
            EncryptedApiKey = string.Empty,
            EncryptedApiSecret = string.Empty,
            IsActive = true
        }));
        if (seedSetups)
        {
            AddSetup(_web.AlphaId, OtherRemoteId, YemeksepetiLinkStatus.Connected, retired: true);
            AddSetup(_web.AlphaId, RemoteId, YemeksepetiLinkStatus.AwaitingFirstOrder);
            AddSetup(_web.BetaId, BetaRemoteId, YemeksepetiLinkStatus.AwaitingFirstOrder);
        }

        var configuration = new Dictionary<string, string?>
        {
            ["YemeksepetiDirect:Enabled"] = enabled ? "true" : "false",
            ["YemeksepetiDirect:PluginSecret"] = Secret,
            ["Platform:Yemeksepeti:BaseUrl"] = Middleware,
            // Wasla's plugin credentials: server configuration (secrets in production), one set for every restaurant.
            ["Platform:Yemeksepeti:PluginUsername"] = "plugin-user",
            ["Platform:Yemeksepeti:PluginPassword"] = "plugin-password"
        };
        if (real)
            configuration["Platforms:ProviderMode"] = "Real";
        // The provider capture, as production would set it (Real mode only).
        if (capture)
            configuration["ProviderCapture:Directory"] = _captureFolder;

        _api = await TenantSessionApiHost.StartAsync(_web, _keys, configuration, services =>
        {
            if (real)
                services.AddHttpClient(YemeksepetiFoodPlatformClient.YemeksepetiHttpClientName).AddHttpMessageHandler(() => new FakeMiddlewareHandler(_middleware));
            // Wasla.Api answers the dispatch, then cannot run the approval: as when it stops right after the answer.
            if (apiStopsBeforeTheApproval)
            {
                services.AddSingleton(sp => new YemeksepetiDispatchAutomation(
                    new StoppedScopeFactory(),
                    sp.GetRequiredService<ILogger<YemeksepetiDispatchAutomation>>()));
            }

            if (recordsFail)
            {
                services.AddSingleton(sp => new YemeksepetiOrderFailureRecorder(
                    new StoppedScopeFactory(),
                    sp.GetRequiredService<ILogger<YemeksepetiOrderFailureRecorder>>()));
            }
        });
    }

    [Fact]
    public async Task ReceiverOff_AnswersNotFound_AndStoresNothing()
    {
        await StartAsync(enabled: false);

        var response = await DispatchAsync(RemoteId, Order("ys-off"), Token(Secret));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await OrdersAsync(_web.AlphaId));
    }

    public static TheoryData<string?> InvalidAuthorizations => new()
    {
        (string?)null,
        "Bearer not-a-jwt",
        Token("another-secret-that-is-long-enough"),
        Token(Secret, service: "not-middleware"),
        Token(Secret, service: null),
        Token(Secret, alg: "HS256"),
        Token(Secret, expiresInSeconds: -3600),
        "Bearer " + Unsigned("none")
    };

    [Theory]
    [MemberData(nameof(InvalidAuthorizations))]
    public async Task WithoutAValidMiddlewareToken_AnswersUnauthorized_AndStoresNothing(string? authorization)
    {
        await StartAsync();

        var response = await DispatchAsync(RemoteId, Order("ys-auth"), authorization);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(await OrdersAsync(_web.AlphaId));
        Assert.DoesNotContain(_api.Logs.Entries, e => e.Contains(Secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Dispatch_StoresTheOrderBeforeTheAnswer_OnANonTenantHost_AndAcknowledgesWithTheWaslaOrderId()
    {
        await StartAsync();

        var response = await DispatchAsync(RemoteId, Order("ys-tok-0001"), Token(Secret));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var remoteOrderId = await RemoteOrderIdAsync(response);
        var order = Assert.Single(await OrdersAsync(_web.AlphaId));
        Assert.Equal(order.Id.ToString("D"), remoteOrderId);
        Assert.Equal(FoodPlatform.Yemeksepeti, order.Platform);
        Assert.Equal("ys-tok-0001", order.ExternalOrderId);
        Assert.Equal("hb54-a1b2", order.ExternalOrderCode);
        Assert.Equal(OrderStatus.New, order.InternalStatus);
        Assert.Equal(RemoteId, order.StoreId);
        Assert.Equal("Deneme Müşteri", order.CustomerName);
        Assert.Equal(265m, order.TotalAmount);
        Assert.Contains("Atatürk Cd. No: 12", order.CustomerAddress, StringComparison.Ordinal);
        Assert.Equal(PaymentStatus.Paid, order.PaymentStatus);
        Assert.Contains("\"callbackUrls\"", order.RawPayloadJson, StringComparison.Ordinal);

        await using var db = Tenant(_web.AlphaId);
        var items = await db.OrderItems.AsNoTracking().Where(i => i.OrderId == order.Id).OrderBy(i => i.ProductName).ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["Ayran", "Hardal Burger"], items.Select(i => i.ProductName));
        Assert.Equal(2, items.Single(i => i.ProductName == "Hardal Burger").Quantity);

        // The body and the customer stay in the tenant database; no log carries them.
        Assert.DoesNotContain(_api.Logs.Entries, e => e.Contains("Müşteri", StringComparison.Ordinal) || e.Contains("5550000000", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RepeatedDispatchOfTheSameOrder_CreatesNoSecondOrder_AndGetsTheSameRemoteOrderId()
    {
        await StartAsync();

        var first = await DispatchAsync(RemoteId, Order("ys-tok-dup"), Token(Secret));
        var second = await DispatchAsync(RemoteId, Order("ys-tok-dup"), Token(Secret));
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => DispatchAsync(RemoteId, Order("ys-tok-dup"), Token(Secret))));

        var ids = new List<string> { await RemoteOrderIdAsync(first), await RemoteOrderIdAsync(second) };
        foreach (var response in concurrent)
            ids.Add(await RemoteOrderIdAsync(response));
        Assert.Single(ids.Distinct());
        var order = Assert.Single(await OrdersAsync(_web.AlphaId));
        Assert.Equal(order.Id.ToString("D"), ids[0]);
    }

    /// <summary>
    /// WAS-394: Yemeksepeti repeats payment.type in the note and at the end of the directions. A new order is stored without
    /// it, with the body kept as it came, and the receipt an older Print Bridge gets has none of it in the address either.
    /// </summary>
    [Fact]
    public async Task Dispatch_LeavesThePaymentWordsOutOfTheNoteAndTheDirections()
    {
        await StartAsync();

        await RemoteOrderIdAsync(await DispatchAsync(RemoteId, OrderWithPaymentWords("ys-tok-words"), Token(Secret)));

        var order = Assert.Single(await OrdersAsync(_web.AlphaId));
        Assert.Null(order.CustomerNote);
        Assert.Equal("zil bozuk, arayın", order.CustomerAddressDirections);
        Assert.Equal(PaymentMethod.CreditCard, order.PaymentMethod);
        Assert.Equal(OrderWithPaymentWords("ys-tok-words"), order.RawPayloadJson);
        using var receipt = JsonDocument.Parse(Wasla.Infrastructure.Printing.ReceiptPayloadBuilder.Build(order, "Deneme"));
        Assert.False(receipt.RootElement.TryGetProperty("customerNote", out _));
        Assert.Equal("zil bozuk, arayın", receipt.RootElement.GetProperty("deliveryAddressDirections").GetString());
        var addressForAnOlderPrintBridge = receipt.RootElement.GetProperty("deliveryAddress").GetString();
        Assert.Contains("zil bozuk, arayın", addressForAnOlderPrintBridge, StringComparison.Ordinal);
        Assert.DoesNotContain(PaymentWords, addressForAnOlderPrintBridge, StringComparison.Ordinal);
    }

    /// <summary>
    /// WAS-394: with the words out of the note, the payment itself says where the money is taken, from the dispatched body to
    /// the values every Print Bridge version reads, while the restaurant's payment setting is off.
    /// </summary>
    [Theory]
    [InlineData("pending", PaymentWords, false, "Kapıda kredi/banka kartı", true)]
    [InlineData("pending", PaymentWords, true, "Kredi/banka kartı", true)]
    [InlineData("pending", "Kapıda Nakit", false, "Kapıda nakit", true)]
    [InlineData("pending", "Kapıda Nakit", true, "Nakit", true)]
    [InlineData("pending", "Kapıda Multinet kartı", false, "Kapıda Multinet kartı", true)]
    [InlineData("pending", "Kapıda Multinet kartı", true, "Multinet kartı", true)]
    [InlineData("paid", "online", false, "Online Ödeme", false)]
    [InlineData("something-new", "Kapıda Nakit", false, "Nakit", false)]
    public async Task Dispatch_SaysOnTheReceiptThatTheMoneyIsStillToBeCollected(string status, string type, bool pickup, string words, bool alwaysPrinted)
    {
        await StartAsync();
        var body = (pickup ? PickupOrder("ys-tok-collect") : Order("ys-tok-collect"))
            .Replace("{ \"status\": \"paid\", \"type\": \"online\" }", $"{{ \"status\": \"{status}\", \"type\": \"{type}\" }}", StringComparison.Ordinal);

        await RemoteOrderIdAsync(await DispatchAsync(RemoteId, body, Token(Secret)));

        var order = Assert.Single(await OrdersAsync(_web.AlphaId));
        foreach (var setting in new[] { false, true })
        {
            using var receipt = JsonDocument.Parse(Wasla.Infrastructure.Printing.ReceiptPayloadBuilder.Build(
                order, "Deneme", new Wasla.Application.Abstractions.Printing.ReceiptTemplateSettings { ShowPaymentMethod = setting }));
            Assert.Equal(words, receipt.RootElement.GetProperty("paymentMethod").GetString());
            Assert.Equal(setting || alwaysPrinted, receipt.RootElement.GetProperty("template").GetProperty("showPaymentMethod").GetBoolean());
        }
    }

    /// <summary>
    /// WAS-394: an order stored before the fix keeps its texts. The same dispatch again writes nothing; one that changes
    /// something else writes only that; a text the platform changed is read by the new rule.
    /// </summary>
    [Fact]
    public async Task RepeatedDispatch_OfAnOrderStoredWithThePaymentWords_IsNoChange()
    {
        await StartAsync();
        var body = OrderWithPaymentWords("ys-tok-old");
        await RemoteOrderIdAsync(await DispatchAsync(RemoteId, body, Token(Secret)));
        const string oldDirections = "1 | zil bozuk, arayın; " + PaymentWords;
        await using (var db = Tenant(_web.AlphaId))
        {
            await db.Orders.ExecuteUpdateAsync(
                s => s.SetProperty(o => o.CustomerNote, PaymentWords).SetProperty(o => o.CustomerAddressDirections, oldDirections),
                TestContext.Current.CancellationToken);
        }

        var before = Assert.Single(await OrdersAsync(_web.AlphaId));
        await RemoteOrderIdAsync(await DispatchAsync(RemoteId, body, Token(Secret)));

        var same = Assert.Single(await OrdersAsync(_web.AlphaId));
        Assert.Equal((PaymentWords, oldDirections), (same.CustomerNote, same.CustomerAddressDirections));
        // The live notice is sent only with a new change version.
        Assert.Equal((before.ChangeVersion, before.UpdatedAt), (same.ChangeVersion, same.UpdatedAt));

        var otherPhone = body.Replace("+905550000000", "+905550000001", StringComparison.Ordinal);
        await RemoteOrderIdAsync(await DispatchAsync(RemoteId, otherPhone, Token(Secret)));

        var changed = Assert.Single(await OrdersAsync(_web.AlphaId));
        Assert.Equal("+905550000001", changed.CustomerPhone);
        Assert.Equal((PaymentWords, oldDirections), (changed.CustomerNote, changed.CustomerAddressDirections));
        Assert.True(changed.ChangeVersion > before.ChangeVersion);

        var otherText = otherPhone.Replace("zil bozuk, arayın", "kapıya bırakın", StringComparison.Ordinal);
        await RemoteOrderIdAsync(await DispatchAsync(RemoteId, otherText, Token(Secret)));

        Assert.Equal("kapıya bırakın", Assert.Single(await OrdersAsync(_web.AlphaId)).CustomerAddressDirections);
    }

    /// <summary>
    /// WAS-394: an address stored without the names of its floor and flat stays, and so do its parts with the flat as the
    /// entrance, until the platform changes the address itself.
    /// </summary>
    [Fact]
    public async Task RepeatedDispatch_OfAnOrderStoredWithTheOldAddress_IsNoChange()
    {
        await StartAsync();
        var body = Order("ys-tok-address").Replace("\"building\": \"A\", \"floor\": \"3\", \"flatNumber\": \"7\"", "\"building\": \"12\", \"floor\": \"3\", \"entrance\": \"7\", \"flatNumber\": \"\"", StringComparison.Ordinal);
        await RemoteOrderIdAsync(await DispatchAsync(RemoteId, body, Token(Secret)));
        var stored = Assert.Single(await OrdersAsync(_web.AlphaId));
        Assert.Equal(
            ("Atatürk Cd. No: 12, Kat: 3, Daire: 7 / Merkez, Akyazı", null, "7"),
            (stored.CustomerAddress, stored.CustomerAddressEntrance, stored.CustomerAddressFlat));
        const string old = "Atatürk Cd. 12 / 12, 7, 3 / Merkez, Akyazı";
        await using (var db = Tenant(_web.AlphaId))
        {
            await db.Orders.ExecuteUpdateAsync(
                s => s.SetProperty(o => o.CustomerAddress, old).SetProperty(o => o.CustomerAddressEntrance, "7").SetProperty(o => o.CustomerAddressFlat, (string?)null),
                TestContext.Current.CancellationToken);
        }

        var before = Assert.Single(await OrdersAsync(_web.AlphaId));
        await RemoteOrderIdAsync(await DispatchAsync(RemoteId, body, Token(Secret)));

        var same = Assert.Single(await OrdersAsync(_web.AlphaId));
        Assert.Equal((before.ChangeVersion, before.UpdatedAt, old), (same.ChangeVersion, same.UpdatedAt, same.CustomerAddress));

        var otherPhone = body.Replace("+905550000000", "+905550000001", StringComparison.Ordinal);
        await RemoteOrderIdAsync(await DispatchAsync(RemoteId, otherPhone, Token(Secret)));

        var changed = Assert.Single(await OrdersAsync(_web.AlphaId));
        Assert.Equal(("+905550000001", old, "7", null), (changed.CustomerPhone, changed.CustomerAddress, changed.CustomerAddressEntrance, changed.CustomerAddressFlat));
        Assert.True(changed.ChangeVersion > before.ChangeVersion);

        await RemoteOrderIdAsync(await DispatchAsync(RemoteId, otherPhone.Replace("\"floor\": \"3\"", "\"floor\": \"4\"", StringComparison.Ordinal), Token(Secret)));

        var moved = Assert.Single(await OrdersAsync(_web.AlphaId));
        Assert.Equal(
            ("Atatürk Cd. No: 12, Kat: 4, Daire: 7 / Merkez, Akyazı", null, "7"),
            (moved.CustomerAddress, moved.CustomerAddressEntrance, moved.CustomerAddressFlat));
    }

    private const string PaymentWords = "Kapıda Kredi/Banka Kartı";

    private static string OrderWithPaymentWords(string token) => Order(token)
        .Replace("Zile basmayın", PaymentWords, StringComparison.Ordinal)
        .Replace("{ \"status\": \"paid\", \"type\": \"online\" }", "{ \"status\": \"pending\", \"type\": \"" + PaymentWords + "\" }", StringComparison.Ordinal)
        .Replace("\"floor\": \"3\"", "\"floor\": \"1\", \"entrance\": \"1\", \"deliveryInstructions\": \"1 | zil bozuk, arayın; " + PaymentWords + "\"", StringComparison.Ordinal);

    /// <summary>
    /// The optional order fields end to end: a dispatched pre-order is stored with them, the same dispatch again changes no
    /// row, and values that cannot be read leave the order stored without them.
    /// </summary>
    [Fact]
    public async Task Dispatch_StoresTheOptionalOrderFields_AndUnreadableOnesNeverRefuseTheOrder()
    {
        await StartAsync();
        static string PreOrder(string token) => Order(token)
            .Replace("\"preOrder\": false", "\"preOrder\": true", StringComparison.Ordinal)
            .Replace("\"flatNumber\": \"7\"", "\"flatNumber\": \"7\", \"company\": \"Örnek Ofis\", \"intercom\": \"1907#\"", StringComparison.Ordinal)
            .Replace("\"discounts\": []", "\"discounts\": [ { \"name\": \"Kampanya\", \"amount\": \"25.00\" } ]", StringComparison.Ordinal)
            .Replace("\"id\": \"p2\"", "\"id\": \"p2\", \"itemUnavailabilityHandling\": \"REMOVE\"", StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, (await DispatchAsync(RemoteId, PreOrder("ys-tok-pre"), Token(Secret))).StatusCode);

        var order = Assert.Single(await OrdersAsync(_web.AlphaId));
        Assert.True(order.IsPreOrder);
        Assert.Equal(new DateTime(2026, 12, 18, 12, 45, 0, DateTimeKind.Utc), order.ExpectedDeliveryAt);
        Assert.Null(order.CourierPickupAt);
        Assert.Equal(("17", "1907#", 20m, 25m), (order.ShortOrderCode, order.CustomerDoorCode, order.VatAmount, order.DiscountAmount));
        // The discount is only stored beside the total the platform states.
        Assert.Equal(265m, order.TotalAmount);
        Assert.Equal("Atatürk Cd. No: 12, A, Kat: 3, Daire: 7 / Örnek Ofis / Merkez, Akyazı", order.CustomerAddress);
        Assert.DoesNotContain("1907", order.CustomerAddress, StringComparison.Ordinal);
        await using (var db = Tenant(_web.AlphaId))
        {
            var wishes = await db.OrderItems.AsNoTracking().OrderBy(i => i.ProductName).Select(i => i.UnavailabilityHandling).ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal([OrderItemUnavailabilityHandling.Remove, null], wishes);
        }

        Assert.Equal(HttpStatusCode.OK, (await DispatchAsync(RemoteId, PreOrder("ys-tok-pre"), Token(Secret))).StatusCode);
        var again = Assert.Single(await OrdersAsync(_web.AlphaId));
        Assert.Equal((order.ChangeVersion, order.UpdatedAt), (again.ChangeVersion, again.UpdatedAt));

        var broken = PreOrder("ys-tok-broken")
            .Replace("\"preOrder\": true", "\"preOrder\": \"belki\"", StringComparison.Ordinal)
            .Replace("\"shortCode\": \"17\"", "\"shortCode\": \"" + new string('1', 33) + "\"", StringComparison.Ordinal)
            .Replace("\"1907#\"", "\"\\ud800\"", StringComparison.Ordinal)
            .Replace("2026-12-18T12:45:00.000Z", "0001-01-01T00:00:00Z", StringComparison.Ordinal)
            .Replace("\"vatTotal\": \"20.00\"", "\"vatTotal\": [\"20\"]", StringComparison.Ordinal)
            .Replace("\"amount\": \"25.00\"", "\"amount\": {}", StringComparison.Ordinal)
            .Replace("\"Örnek Ofis\"", "[\"Örnek Ofis\"]", StringComparison.Ordinal)
            .Replace("\"REMOVE\"", "\"SOMETHING_NEW\"", StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await DispatchAsync(RemoteId, broken, Token(Secret))).StatusCode);
        var plain = Assert.Single(await OrdersAsync(_web.AlphaId), o => o.ExternalOrderId == "ys-tok-broken");
        Assert.False(plain.IsPreOrder);
        Assert.Null(plain.ExpectedDeliveryAt);
        Assert.Null(plain.ShortOrderCode);
        Assert.Null(plain.CustomerDoorCode);
        Assert.Null(plain.VatAmount);
        Assert.Null(plain.DiscountAmount);
        Assert.Equal("Atatürk Cd. No: 12, A, Kat: 3, Daire: 7 / Merkez, Akyazı", plain.CustomerAddress);
        Assert.Equal(265m, plain.TotalAmount);
    }

    [Theory]
    [InlineData("wasla-test-unknown")]
    [InlineData("WASLA-TEST-HB-54")]
    [InlineData(OtherRemoteId)]
    [InlineData(BetaRemoteId)]
    public async Task ARemoteIdWithoutAMatchingActiveConnection_IsRefused_AndNothingIsStoredAnywhere(string remoteId)
    {
        await StartAsync();

        var response = await DispatchAsync(remoteId, Order("ys-tok-wrong"), Token(Secret));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("TECHNICAL_PROBLEM", body.RootElement.GetProperty("reason").GetString());
        Assert.Empty(await OrdersAsync(_web.AlphaId));
        Assert.Empty(await OrdersAsync(_web.BetaId));
        // A refused order completes no setup.
        Assert.All(Setups().Where(s => s.RetiredAtUtc is null), s => Assert.NotEqual(YemeksepetiLinkStatus.Connected, s.Status));
    }

    [Fact]
    public async Task AnOrderNeverReachesATenantWhoseConnectionDoesNotNameIt()
    {
        await StartAsync();

        // Beta's setup holds BetaRemoteId, but Beta's connection names Alpha's Remote ID: Beta gets nothing either way.
        var toBetaSetup = await DispatchAsync(BetaRemoteId, Order("ys-tok-beta"), Token(Secret));
        var toAlpha = await DispatchAsync(RemoteId, Order("ys-tok-alpha"), Token(Secret));

        Assert.Equal(HttpStatusCode.BadRequest, toBetaSetup.StatusCode);
        Assert.Equal(HttpStatusCode.OK, toAlpha.StatusCode);
        Assert.Equal("ys-tok-alpha", Assert.Single(await OrdersAsync(_web.AlphaId)).ExternalOrderId);
        Assert.Empty(await OrdersAsync(_web.BetaId));
        // A known Remote ID is not an unknown one: it is not listed for operators as one.
        Assert.Empty(UnroutedOrders());
    }

    [Fact]
    public async Task AnOrderForAnUnknownRemoteId_IsListedForOperators_WithItsIdentifiersOnly_AndRetriesCountOnOneRow()
    {
        await StartAsync();

        await DispatchAsync("wasla-test-unknown", Order("ys-tok-lost"), Token(Secret));
        await DispatchAsync("wasla-test-unknown", Order("ys-tok-lost"), Token(Secret));
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => DispatchAsync("wasla-test-unknown", Order("ys-tok-lost"), Token(Secret))));
        await DispatchAsync(OtherRemoteId, Order("ys-tok-retired"), Token(Secret));
        // Unauthenticated requests reach no list.
        await DispatchAsync("wasla-test-forged", Order("ys-tok-forged"), null);

        var rows = UnroutedOrders().OrderBy(o => o.RemoteId).ToList();
        Assert.Equal(["wasla-test-hb-99", "wasla-test-unknown"], rows.Select(r => r.RemoteId));
        var lost = rows.Single(r => r.RemoteId == "wasla-test-unknown");
        Assert.Equal("ys-tok-lost", lost.ExternalOrderId);
        Assert.Equal("hb54-a1b2", lost.OrderCode);
        Assert.Equal("hb54", lost.VendorCode);
        Assert.True(lost.IsTest);
        Assert.Equal(5, lost.Attempts);

        // Nothing of the customer, the address or the items is kept in CentralDb.
        await using var central = _web.Central.CreateContext();
        var dump = JsonSerializer.Serialize(await central.YemeksepetiUnroutedOrders.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
        Assert.DoesNotContain("Müşteri", dump, StringComparison.Ordinal);
        Assert.DoesNotContain("5550000000", dump, StringComparison.Ordinal);
        Assert.DoesNotContain("Atatürk", dump, StringComparison.Ordinal);
        Assert.DoesNotContain("Hardal Burger", dump, StringComparison.Ordinal);
        Assert.Empty(await OrdersAsync(_web.AlphaId));
        Assert.Empty(await OrdersAsync(_web.BetaId));
    }

    [Fact]
    public async Task TheFirstStoredOrder_CompletesTheSetup_AndLaterOrdersKeepItsTime()
    {
        await StartAsync();

        await DispatchAsync(RemoteId, Order("ys-tok-first"), Token(Secret));
        var completed = Setups().Single(s => s.RemoteId == RemoteId);
        await DispatchAsync(RemoteId, Order("ys-tok-second"), Token(Secret));
        var later = Setups().Single(s => s.RemoteId == RemoteId);

        Assert.Equal(YemeksepetiLinkStatus.Connected, completed.Status);
        Assert.NotNull(completed.FirstOrderAtUtc);
        Assert.Equal(completed.FirstOrderAtUtc, later.FirstOrderAtUtc);
        Assert.Equal(YemeksepetiLinkStatus.AwaitingFirstOrder, Setups().Single(s => s.RemoteId == BetaRemoteId).Status);
    }

    [Fact]
    public async Task ASetupAddedWhileTheApiRuns_RoutesTheNextOrder_WithoutARestart()
    {
        await StartAsync(seedSetups: false);

        var before = await DispatchAsync(RemoteId, Order("ys-tok-early"), Token(Secret));
        AddSetup(_web.AlphaId, RemoteId, YemeksepetiLinkStatus.SentToProvider);
        var after = await DispatchAsync(RemoteId, Order("ys-tok-late"), Token(Secret));

        Assert.Equal(HttpStatusCode.BadRequest, before.StatusCode);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        Assert.Equal("ys-tok-late", Assert.Single(await OrdersAsync(_web.AlphaId)).ExternalOrderId);
        // Even before an operator marked it mapped, the stored order proves the mapping.
        Assert.Equal(YemeksepetiLinkStatus.Connected, Setups().Single(s => s.RemoteId == RemoteId).Status);
    }

    [Fact]
    public async Task AnInactiveConnection_RefusesTheOrder()
    {
        await StartAsync();
        _web.Tenants.Execute(_web.AlphaId, "UPDATE \"PlatformConnections\" SET \"IsActive\" = 0");

        var response = await DispatchAsync(RemoteId, Order("ys-tok-inactive"), Token(Secret));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await OrdersAsync(_web.AlphaId));
    }

    /// <summary>WAS-343: no tenant setting stops order intake; a tenant with its settings row gets every order.</summary>
    [Fact]
    public async Task NoSettingRefusesAnOrder()
    {
        await StartAsync(settingsRow: true);

        var response = await DispatchAsync(RemoteId, Order("ys-tok-settings"), Token(Secret));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(await OrdersAsync(_web.AlphaId));
    }

    /// <summary>
    /// WAS-343, finding 4: on an inactive connection (internal state; no restaurant switch sets it) a new order is
    /// refused, but the cancellation and the pickup of orders Wasla already has are applied, not answered 404 and lost.
    /// </summary>
    [Fact]
    public async Task AnInactiveConnection_StillAppliesTheStatusOfItsStoredOrders_AndRefusesNewOnes()
    {
        await StartAsync();
        var cancelId = await RemoteOrderIdAsync(await DispatchAsync(RemoteId, Order("ys-tok-open-1"), Token(Secret)));
        var pickupId = await RemoteOrderIdAsync(await DispatchAsync(RemoteId, Order("ys-tok-open-2"), Token(Secret)));
        _web.Tenants.Execute(_web.AlphaId, "UPDATE \"PlatformConnections\" SET \"IsActive\" = 0");

        var cancelled = await StatusAsync(RemoteId, cancelId, "ORDER_CANCELLED", Token(Secret));
        var pickedUp = await StatusAsync(RemoteId, pickupId, "ORDER_PICKED_UP", Token(Secret));
        var unknownOrder = await StatusAsync(RemoteId, Guid.NewGuid().ToString("D"), "ORDER_CANCELLED", Token(Secret));
        var newOrder = await DispatchAsync(RemoteId, Order("ys-tok-new"), Token(Secret));

        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        Assert.Equal(HttpStatusCode.OK, pickedUp.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknownOrder.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, newOrder.StatusCode);
        var orders = await OrdersAsync(_web.AlphaId);
        Assert.Equal(2, orders.Count);
        Assert.Equal(OrderStatus.Cancelled, Assert.Single(orders, o => o.Id == Guid.Parse(cancelId)).InternalStatus);
        Assert.Equal(OrderStatus.OnTheWay, Assert.Single(orders, o => o.Id == Guid.Parse(pickupId)).InternalStatus);
    }

    [Fact]
    public async Task UnreadableBodies_AreRefusedWithAReason_AndNothingIsStored()
    {
        await StartAsync();

        var notJson = await DispatchAsync(RemoteId, "{not json", Token(Secret));
        var noToken = await DispatchAsync(RemoteId, "{\"products\":[]}", Token(Secret));
        var text = await DispatchAsync(RemoteId, Order("ys-tok-text"), Token(Secret), "text/plain");
        var tooLarge = await DispatchAsync(RemoteId, Order("ys-tok-big", pad: 1_100_000), Token(Secret));

        Assert.All([notJson, noToken, text, tooLarge], r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
        Assert.Empty(await OrdersAsync(_web.AlphaId));
    }

    [Fact]
    public async Task Cancellation_CancelsTheOrder_OnlyThroughItsOwnRemoteId()
    {
        await StartAsync();
        var remoteOrderId = await RemoteOrderIdAsync(await DispatchAsync(RemoteId, Order("ys-tok-cancel"), Token(Secret)));

        var unknownOrder = await StatusAsync(RemoteId, Guid.NewGuid().ToString("D"), "ORDER_CANCELLED", Token(Secret));
        var otherVendor = await StatusAsync(OtherRemoteId, remoteOrderId, "ORDER_CANCELLED", Token(Secret));
        var unauthenticated = await StatusAsync(RemoteId, remoteOrderId, "ORDER_CANCELLED", null);
        Assert.Equal(OrderStatus.New, Assert.Single(await OrdersAsync(_web.AlphaId)).InternalStatus);

        var cancelled = await StatusAsync(RemoteId, remoteOrderId, "ORDER_CANCELLED", Token(Secret));
        var again = await StatusAsync(RemoteId, remoteOrderId, "ORDER_CANCELLED", Token(Secret));
        var pickedUpAfterCancel = await StatusAsync(RemoteId, remoteOrderId, "ORDER_PICKED_UP", Token(Secret));

        Assert.Equal(HttpStatusCode.NotFound, unknownOrder.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, otherVendor.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(HttpStatusCode.OK, pickedUpAfterCancel.StatusCode);
        // A final status is never moved back.
        Assert.Equal(OrderStatus.Cancelled, Assert.Single(await OrdersAsync(_web.AlphaId)).InternalStatus);
    }

    [Fact]
    public async Task OtherStatuses_AreAcknowledged_AndPickedUpMovesTheOrderOnWithoutGoingBack()
    {
        await StartAsync();
        var remoteOrderId = await RemoteOrderIdAsync(await DispatchAsync(RemoteId, Order("ys-tok-pickup"), Token(Secret)));

        var warning = await StatusAsync(RemoteId, remoteOrderId, "SHOW_RIDER_WAITING_WARNING", Token(Secret));
        Assert.Equal(OrderStatus.New, Assert.Single(await OrdersAsync(_web.AlphaId)).InternalStatus);
        var pickedUp = await StatusAsync(RemoteId, remoteOrderId, "ORDER_PICKED_UP", Token(Secret));
        var malformed = await SendAsync(HttpMethod.Put, $"/webhooks/yemeksepeti/remoteId/{RemoteId}/remoteOrder/{remoteOrderId}/posOrderStatus", "{\"message\":\"no status\"}", Token(Secret));

        Assert.Equal(HttpStatusCode.OK, warning.StatusCode);
        Assert.Equal(HttpStatusCode.OK, pickedUp.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(OrderStatus.OnTheWay, Assert.Single(await OrdersAsync(_web.AlphaId)).InternalStatus);
    }

    [Fact]
    public async Task AcceptAndReject_FromWasla_ReachTheMiddlewareAtTheOrdersCallbackAddress()
    {
        await StartAsync(real: true);
        var acceptId = Guid.Parse(await RemoteOrderIdAsync(await DispatchAsync(RemoteId, Order("ys-tok-accept"), Token(Secret))));
        var rejectId = Guid.Parse(await RemoteOrderIdAsync(await DispatchAsync(RemoteId, Order("ys-tok-reject"), Token(Secret))));

        await using var scope = _api.Services.CreateAsyncScope();
        var actions = scope.ServiceProvider.GetRequiredService<IOrderActionService>();
        var before = DateTimeOffset.UtcNow;
        var noReason = await actions.TryRejectAsync(_web.AlphaId, rejectId, reasonId: null, CancellationToken.None);
        Assert.Empty(_middleware.Requests);

        var accepted = await actions.TryApproveAsync(_web.AlphaId, acceptId, CancellationToken.None);
        var rejected = await actions.TryRejectAsync(_web.AlphaId, rejectId, reasonId: 2, CancellationToken.None);

        Assert.Equal(OrderRejectReasons.ReasonRequiredKey, noReason.MessageKey);
        Assert.True(accepted.Succeeded, accepted.MessageKey);
        Assert.True(rejected.Succeeded, rejected.MessageKey);

        var requests = _middleware.Requests.ToArray();
        Assert.Equal(
            ["POST /v2/login", "POST /v2/order/status/ys-tok-accept", "POST /v2/order/status/ys-tok-reject"],
            requests.Select(r => $"{r.Method} {r.Path}"));
        // Wasla's plugin credentials from the server's configuration, never those the connection row still holds.
        Assert.Contains("username=plugin-user", requests[0].Body, StringComparison.Ordinal);
        Assert.Contains("password=plugin-password", requests[0].Body, StringComparison.Ordinal);
        Assert.DoesNotContain("stored", requests[0].Body, StringComparison.Ordinal);
        Assert.Contains("grant_type=client_credentials", requests[0].Body, StringComparison.Ordinal);
        Assert.All(requests.Skip(1), r => Assert.Equal("Bearer middleware-token-1", r.Authorization));

        using (var accept = JsonDocument.Parse(requests[1].Body))
        {
            Assert.Equal("order_accepted", accept.RootElement.GetProperty("status").GetString());
            var acceptanceTime = DateTimeOffset.Parse(accept.RootElement.GetProperty("acceptanceTime").GetString()!);
            Assert.True(acceptanceTime >= before.AddMinutes(2), $"acceptanceTime {acceptanceTime:O} is less than 2 minutes ahead.");
        }

        using (var reject = JsonDocument.Parse(requests[2].Body))
        {
            Assert.Equal("order_rejected", reject.RootElement.GetProperty("status").GetString());
            Assert.Equal("ITEM_UNAVAILABLE", reject.RootElement.GetProperty("reason").GetString());
        }

        var orders = await OrdersAsync(_web.AlphaId);
        Assert.Equal(OrderStatus.Preparing, orders.Single(o => o.Id == acceptId).InternalStatus);
        Assert.Equal(OrderStatus.Cancelled, orders.Single(o => o.Id == rejectId).InternalStatus);
        Assert.DoesNotContain(_api.Logs.Entries, e => e.Contains("plugin-password", StringComparison.Ordinal) || e.Contains("middleware-token-1", StringComparison.Ordinal));
    }

    // ── Auto Approve after the answer (WAS-339) ────────────────────────────────

    /// <summary>
    /// With Auto Approve on, the dispatch is answered before Wasla accepts the order. The middleware's accept is held
    /// open here: an accept made inside the dispatch request would hold the answer back with it. Once the accept is
    /// answered, the order is Preparing and was accepted exactly once.
    /// </summary>
    [Fact]
    public async Task AutoApprove_AcceptsTheOrder_OnlyAfterTheDispatchIsAnswered()
    {
        await StartAsync(real: true, autoApprove: true);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _middleware.HoldStatusUpdates = hold;

        var response = await DispatchAsync(RemoteId, Order("ys-tok-auto"), Token(Secret)).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        var orderId = Guid.Parse(await RemoteOrderIdAsync(response));

        // Answered while no accept has been answered: the order is still New.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(OrderStatus.New, (await OrdersAsync(_web.AlphaId)).Single(o => o.Id == orderId).InternalStatus);

        await WaitUntilAsync(() => _middleware.Requests.Any(r => r.Path == "/v2/order/status/ys-tok-auto"));
        hold.SetResult();
        await WaitUntilAsync(async () => (await OrdersAsync(_web.AlphaId)).Single(o => o.Id == orderId).InternalStatus == OrderStatus.Preparing);

        var order = (await OrdersAsync(_web.AlphaId)).Single(o => o.Id == orderId);
        Assert.Null(order.AutoApproveState);
        var accepts = _middleware.Requests.Where(r => r.Path == "/v2/order/status/ys-tok-auto").ToArray();
        var accept = Assert.Single(accepts);
        using var body = JsonDocument.Parse(accept.Body);
        Assert.Equal("order_accepted", body.RootElement.GetProperty("status").GetString());
    }

    /// <summary>A repeated dispatch of an order Wasla already accepted sends no second accept.</summary>
    [Fact]
    public async Task AutoApprove_RepeatedDispatch_SendsNoSecondAccept()
    {
        await StartAsync(real: true, autoApprove: true);

        var orderId = Guid.Parse(await RemoteOrderIdAsync(await DispatchAsync(RemoteId, Order("ys-tok-auto2"), Token(Secret))));
        await WaitUntilAsync(async () => (await OrdersAsync(_web.AlphaId)).Single(o => o.Id == orderId).InternalStatus == OrderStatus.Preparing);
        var again = await DispatchAsync(RemoteId, Order("ys-tok-auto2"), Token(Secret));
        Assert.Equal(orderId.ToString("D"), await RemoteOrderIdAsync(again));
        // The repeated dispatch's own run, after its answer, finds nothing owed.
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);

        Assert.Single(_middleware.Requests, r => r.Path == "/v2/order/status/ys-tok-auto2");
        Assert.Equal(OrderStatus.Preparing, (await OrdersAsync(_web.AlphaId)).Single(o => o.Id == orderId).InternalStatus);
    }

    /// <summary>
    /// Wasla.Api answers the dispatch but does not get to the approval, as when it stops right after the answer. The
    /// order keeps its approval owed. The Worker's next pass for the restaurant (the same <see cref="OrderSyncService"/>
    /// pass the Worker runs) fetches nothing from Yemeksepeti, then its recovery accepts the order once.
    /// </summary>
    [Fact]
    public async Task AutoApprove_LeftByAnApiThatStopped_IsAcceptedOnceByTheWorkersNextPass()
    {
        await StartAsync(real: true, autoApprove: true, apiStopsBeforeTheApproval: true);

        var orderId = Guid.Parse(await RemoteOrderIdAsync(await DispatchAsync(RemoteId, Order("ys-tok-recover"), Token(Secret))));
        await WaitUntilAsync(() => _api.Logs.Entries.Any(e => e.Contains("automation after the answer failed", StringComparison.Ordinal)));

        var left = (await OrdersAsync(_web.AlphaId)).Single(o => o.Id == orderId);
        Assert.Equal(OrderStatus.New, left.InternalStatus);
        Assert.Equal(OrderAutoApproveState.Due, left.AutoApproveState);
        Assert.Empty(_middleware.Requests);

        await using (var scope = _api.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<OrderSyncService>().SyncTenantWithResultAsync(_web.AlphaId, TestContext.Current.CancellationToken);

        var order = (await OrdersAsync(_web.AlphaId)).Single(o => o.Id == orderId);
        Assert.Equal(OrderStatus.Preparing, order.InternalStatus);
        Assert.Null(order.AutoApproveState);
        // The pass asked Yemeksepeti for nothing else: the middleware saw only the login and the one accept.
        Assert.Equal(
            ["POST /v2/login", "POST /v2/order/status/ys-tok-recover"],
            _middleware.Requests.Select(r => $"{r.Method} {r.Path}"));

        // A second pass finds nothing owed.
        await using (var scope = _api.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<OrderSyncService>().SyncTenantWithResultAsync(_web.AlphaId, TestContext.Current.CancellationToken);
        Assert.Single(_middleware.Requests, r => r.Path == "/v2/order/status/ys-tok-recover");
    }

    private static async Task WaitUntilAsync(Func<bool> condition) => await WaitUntilAsync(() => Task.FromResult(condition()));

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The condition was not met within 20 seconds.");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    // ── Pickup ("Gel Al", WAS-320) ──────────────────────────────────────────────

    /// <summary>
    /// A pickup order is stored as a customer pickup with its code and time, and the restaurant completes it from Ready:
    /// Wasla sends <c>order_picked_up</c> to the order's picked-up callback, then records Delivered once.
    /// </summary>
    [Fact]
    public async Task APickupOrder_IsCompletedFromReady_AndTheMiddlewareGetsOrderPickedUp()
    {
        await StartAsync(real: true);
        var orderId = Guid.Parse(await RemoteOrderIdAsync(await DispatchAsync(RemoteId, PickupOrder("ys-tok-gelal"), Token(Secret))));
        var stored = Assert.Single(await OrdersAsync(_web.AlphaId));
        Assert.Equal(OrderFulfillmentMode.CustomerPickup, stored.FulfillmentMode);
        Assert.Equal("P-4821", stored.PickupCode);
        Assert.Equal(new DateTime(2026, 12, 18, 12, 40, 0, DateTimeKind.Utc), stored.PickupAt);
        await SetStatusAsync(orderId, OrderStatus.ReadyForPickup);

        await using var scope = _api.Services.CreateAsyncScope();
        var actions = scope.ServiceProvider.GetRequiredService<IOrderActionService>();
        var completed = await actions.MarkDeliveredAsync(_web.AlphaId, orderId, CancellationToken.None);
        var again = await actions.MarkDeliveredAsync(_web.AlphaId, orderId, CancellationToken.None);

        Assert.True(completed.Succeeded, completed.MessageKey);
        Assert.Equal("Orders.InvalidStatusForAction", again.MessageKey);
        var requests = _middleware.Requests.ToArray();
        Assert.Equal(["POST /v2/login", "POST /v2/order/status/ys-tok-gelal"], requests.Select(r => $"{r.Method} {r.Path}"));
        Assert.Equal("Bearer middleware-token-1", requests[1].Authorization);
        using (var body = JsonDocument.Parse(requests[1].Body))
            Assert.Equal("""{"status":"order_picked_up"}""", JsonSerializer.Serialize(body.RootElement));

        var order = Assert.Single(await OrdersAsync(_web.AlphaId));
        Assert.Equal(OrderStatus.Delivered, order.InternalStatus);
        Assert.NotNull(order.DeliveredAt);
        Assert.Null(order.ProviderCallTarget);
        Assert.Null(order.ProviderCallStartedAt);
    }

    /// <summary>
    /// A handover whose answer is lost may have reached Delivery Hero: Wasla never sends it again. The order waits, and a
    /// later <c>ORDER_PICKED_UP</c> from the middleware settles it.
    /// </summary>
    [Fact]
    public async Task AHandoverWithALostAnswer_IsNeverSentAgain_AndTheMiddlewaresPickedUpSettlesIt()
    {
        await StartAsync(real: true);
        var orderId = Guid.Parse(await RemoteOrderIdAsync(await DispatchAsync(RemoteId, PickupOrder("ys-tok-lost"), Token(Secret))));
        await SetStatusAsync(orderId, OrderStatus.ReadyForPickup);
        _middleware.FailStatusUpdates = true;

        await using var scope = _api.Services.CreateAsyncScope();
        var actions = scope.ServiceProvider.GetRequiredService<IOrderActionService>();
        var first = await actions.MarkDeliveredAsync(_web.AlphaId, orderId, CancellationToken.None);
        _middleware.FailStatusUpdates = false;
        var retry = await actions.MarkDeliveredAsync(_web.AlphaId, orderId, CancellationToken.None);

        Assert.Equal("Orders.ProviderStepUnconfirmed", first.MessageKey);
        Assert.Equal("Orders.ProviderStepUnconfirmed", retry.MessageKey);
        Assert.Single(_middleware.Requests, r => r.Path == "/v2/order/status/ys-tok-lost");
        var waiting = Assert.Single(await OrdersAsync(_web.AlphaId));
        Assert.Equal(OrderStatus.ReadyForPickup, waiting.InternalStatus);
        Assert.Equal(OrderStatus.Delivered, waiting.ProviderCallTarget);

        Assert.Equal(HttpStatusCode.OK, (await StatusAsync(RemoteId, orderId.ToString(), "ORDER_PICKED_UP", Token(Secret))).StatusCode);

        var settled = Assert.Single(await OrdersAsync(_web.AlphaId));
        Assert.Equal(OrderStatus.Delivered, settled.InternalStatus);
        Assert.NotNull(settled.DeliveredAt);
        Assert.Single(_middleware.Requests, r => r.Path == "/v2/order/status/ys-tok-lost");
    }

    /// <summary>
    /// A refused authentication (401) did not change the order on Delivery Hero: the step is cleared and the operator may
    /// try again, which sends it once more with a new token.
    /// </summary>
    [Fact]
    public async Task AHandoverRefusedForItsToken_CanBeTriedAgain()
    {
        await StartAsync(real: true);
        var orderId = Guid.Parse(await RemoteOrderIdAsync(await DispatchAsync(RemoteId, PickupOrder("ys-tok-401"), Token(Secret))));
        await SetStatusAsync(orderId, OrderStatus.ReadyForPickup);
        _middleware.StatusUpdateAnswer = HttpStatusCode.Unauthorized;

        await using var scope = _api.Services.CreateAsyncScope();
        var actions = scope.ServiceProvider.GetRequiredService<IOrderActionService>();
        var refused = await actions.MarkDeliveredAsync(_web.AlphaId, orderId, CancellationToken.None);
        Assert.Null(Assert.Single(await OrdersAsync(_web.AlphaId)).ProviderCallTarget);
        _middleware.StatusUpdateAnswer = HttpStatusCode.OK;
        var retried = await actions.MarkDeliveredAsync(_web.AlphaId, orderId, CancellationToken.None);

        Assert.Equal("Orders.OrderActionFailed", refused.MessageKey);
        Assert.True(retried.Succeeded, retried.MessageKey);
        Assert.Equal(2, _middleware.Requests.Count(r => r.Path == "/v2/order/status/ys-tok-401"));
        Assert.Equal(2, _middleware.Requests.Count(r => r.Path == "/v2/login"));
        Assert.Equal(OrderStatus.Delivered, Assert.Single(await OrdersAsync(_web.AlphaId)).InternalStatus);
    }

    // ── The restaurant's own courier (WAS-319) ──────────────────────────────────

    /// <summary>
    /// A vendor-delivery order is carried by the restaurant's own courier: "on the way" sends <c>order_picked_up</c>, and
    /// "delivered" then ends the order in Wasla alone, because Yemeksepeti takes no delivered report. The end needs no
    /// connection: it works after the connection was closed.
    /// </summary>
    [Fact]
    public async Task AnOwnCourierOrder_LeavesWithOrderPickedUp_AndIsCompletedInWaslaAlone()
    {
        await StartAsync(real: true);
        var orderId = Guid.Parse(await RemoteOrderIdAsync(await DispatchAsync(RemoteId, Order("ys-tok-own"), Token(Secret))));
        Assert.Equal(OrderFulfillmentMode.RestaurantCourier, Assert.Single(await OrdersAsync(_web.AlphaId)).FulfillmentMode);
        await SetStatusAsync(orderId, OrderStatus.ReadyForPickup);

        await using var scope = _api.Services.CreateAsyncScope();
        var actions = scope.ServiceProvider.GetRequiredService<IOrderActionService>();
        var tooEarly = await actions.MarkDeliveredAsync(_web.AlphaId, orderId, CancellationToken.None);
        var left = await actions.MarkOnTheWayAsync(_web.AlphaId, orderId, CancellationToken.None);
        var leftAgain = await actions.MarkOnTheWayAsync(_web.AlphaId, orderId, CancellationToken.None);

        Assert.Equal("Orders.InvalidStatusForAction", tooEarly.MessageKey);
        Assert.Equal(new OrderActionResult(true, "Orders.HandToCourierSuccess"), left);
        Assert.Equal("Orders.InvalidStatusForAction", leftAgain.MessageKey);
        var requests = _middleware.Requests.ToArray();
        Assert.Equal(["POST /v2/login", "POST /v2/order/status/ys-tok-own"], requests.Select(r => $"{r.Method} {r.Path}"));
        using (var body = JsonDocument.Parse(requests[1].Body))
            Assert.Equal("""{"status":"order_picked_up"}""", JsonSerializer.Serialize(body.RootElement));
        var onTheWay = Assert.Single(await OrdersAsync(_web.AlphaId));
        Assert.Equal(OrderStatus.OnTheWay, onTheWay.InternalStatus);
        Assert.Null(onTheWay.DeliveredAt);
        Assert.Null(onTheWay.ProviderCallTarget);
        Assert.Null(onTheWay.ProviderCallStartedAt);

        await using (var db = Tenant(_web.AlphaId))
            await db.PlatformConnections.ExecuteUpdateAsync(s => s.SetProperty(c => c.IsActive, false), TestContext.Current.CancellationToken);
        var delivered = await actions.MarkDeliveredAsync(_web.AlphaId, orderId, CancellationToken.None);
        var deliveredAgain = await actions.MarkDeliveredAsync(_web.AlphaId, orderId, CancellationToken.None);

        Assert.Equal(new OrderActionResult(true, "Orders.MarkDeliveredSuccess"), delivered);
        Assert.Equal("Orders.InvalidStatusForAction", deliveredAgain.MessageKey);
        Assert.Equal(2, _middleware.Requests.Count);
        var order = Assert.Single(await OrdersAsync(_web.AlphaId));
        Assert.Equal(OrderStatus.Delivered, order.InternalStatus);
        Assert.NotNull(order.DeliveredAt);
        Assert.True(order.ChangeVersion > onTheWay.ChangeVersion);
    }

    /// <summary>
    /// A Delivery Hero rider's pickup is reported by the platform, so "on the way" is refused before any request. The
    /// delivery is reported by nobody, so the restaurant may complete the order once it is on the way, in Wasla alone.
    /// </summary>
    [Fact]
    public async Task ARidersOrder_RefusesOnTheWay_AndIsCompletedInWaslaAloneOnceItLeft()
    {
        await StartAsync(real: true);
        var orderId = Guid.Parse(await RemoteOrderIdAsync(await DispatchAsync(RemoteId, OwnDeliveryOrder("ys-tok-rider"), Token(Secret))));
        Assert.Equal(OrderFulfillmentMode.PlatformCourier, Assert.Single(await OrdersAsync(_web.AlphaId)).FulfillmentMode);
        await SetStatusAsync(orderId, OrderStatus.ReadyForPickup);

        await using var scope = _api.Services.CreateAsyncScope();
        var actions = scope.ServiceProvider.GetRequiredService<IOrderActionService>();
        var left = await actions.MarkOnTheWayAsync(_web.AlphaId, orderId, CancellationToken.None);
        var tooEarly = await actions.MarkDeliveredAsync(_web.AlphaId, orderId, CancellationToken.None);
        Assert.Equal(OrderStatus.ReadyForPickup, Assert.Single(await OrdersAsync(_web.AlphaId)).InternalStatus);
        Assert.Equal(HttpStatusCode.OK, (await StatusAsync(RemoteId, orderId.ToString(), "ORDER_PICKED_UP", Token(Secret))).StatusCode);
        var delivered = await actions.MarkDeliveredAsync(_web.AlphaId, orderId, CancellationToken.None);

        Assert.Equal(OrderDeliveryPolicy.UserPickupNotAllowedKey, left.MessageKey);
        Assert.Equal("Orders.InvalidStatusForAction", tooEarly.MessageKey);
        Assert.True(delivered.Succeeded, delivered.MessageKey);
        Assert.Empty(_middleware.Requests);
        Assert.Equal(OrderStatus.Delivered, Assert.Single(await OrdersAsync(_web.AlphaId)).InternalStatus);
    }

    /// <summary>
    /// "On the way" whose answer is lost may have reached Delivery Hero: Wasla never sends it again, and the order stays
    /// Ready until the middleware's own <c>ORDER_PICKED_UP</c> settles it.
    /// </summary>
    [Fact]
    public async Task AnOwnCourierDepartureWithALostAnswer_IsNeverSentAgain_AndTheMiddlewaresPickedUpSettlesIt()
    {
        await StartAsync(real: true);
        var orderId = Guid.Parse(await RemoteOrderIdAsync(await DispatchAsync(RemoteId, Order("ys-tok-ownlost"), Token(Secret))));
        await SetStatusAsync(orderId, OrderStatus.ReadyForPickup);
        _middleware.FailStatusUpdates = true;

        await using var scope = _api.Services.CreateAsyncScope();
        var actions = scope.ServiceProvider.GetRequiredService<IOrderActionService>();
        var first = await actions.MarkOnTheWayAsync(_web.AlphaId, orderId, CancellationToken.None);
        _middleware.FailStatusUpdates = false;
        var retry = await actions.MarkOnTheWayAsync(_web.AlphaId, orderId, CancellationToken.None);

        Assert.Equal("Orders.ProviderStepUnconfirmed", first.MessageKey);
        Assert.Equal("Orders.ProviderStepUnconfirmed", retry.MessageKey);
        Assert.Single(_middleware.Requests, r => r.Path == "/v2/order/status/ys-tok-ownlost");
        var waiting = Assert.Single(await OrdersAsync(_web.AlphaId));
        Assert.Equal(OrderStatus.ReadyForPickup, waiting.InternalStatus);
        Assert.Equal(OrderStatus.OnTheWay, waiting.ProviderCallTarget);

        Assert.Equal(HttpStatusCode.OK, (await StatusAsync(RemoteId, orderId.ToString(), "ORDER_PICKED_UP", Token(Secret))).StatusCode);

        Assert.Equal(OrderStatus.OnTheWay, Assert.Single(await OrdersAsync(_web.AlphaId)).InternalStatus);
        Assert.Single(_middleware.Requests, r => r.Path == "/v2/order/status/ys-tok-ownlost");
    }

    /// <summary>A refused authentication (401) did not report anything: the step is cleared and may be tried again.</summary>
    [Fact]
    public async Task AnOwnCourierDepartureRefusedForItsToken_CanBeTriedAgain()
    {
        await StartAsync(real: true);
        var orderId = Guid.Parse(await RemoteOrderIdAsync(await DispatchAsync(RemoteId, Order("ys-tok-own401"), Token(Secret))));
        await SetStatusAsync(orderId, OrderStatus.ReadyForPickup);
        _middleware.StatusUpdateAnswer = HttpStatusCode.Unauthorized;

        await using var scope = _api.Services.CreateAsyncScope();
        var actions = scope.ServiceProvider.GetRequiredService<IOrderActionService>();
        var refused = await actions.MarkOnTheWayAsync(_web.AlphaId, orderId, CancellationToken.None);
        var afterRefusal = Assert.Single(await OrdersAsync(_web.AlphaId));
        _middleware.StatusUpdateAnswer = HttpStatusCode.OK;
        var retried = await actions.MarkOnTheWayAsync(_web.AlphaId, orderId, CancellationToken.None);

        Assert.Equal("Orders.OrderActionFailed", refused.MessageKey);
        Assert.Equal(OrderStatus.ReadyForPickup, afterRefusal.InternalStatus);
        Assert.Null(afterRefusal.ProviderCallTarget);
        Assert.True(retried.Succeeded, retried.MessageKey);
        Assert.Equal(OrderStatus.OnTheWay, Assert.Single(await OrdersAsync(_web.AlphaId)).InternalStatus);
    }

    /// <summary>
    /// The end of a Yemeksepeti delivery is Wasla's own record, so Yemeksepeti's later cancellation wins over it and the
    /// order stops being a delivered one, whether the restaurant or Wasla ended it. A pickup's end was reported to the
    /// platform and stays. A late <c>ORDER_PICKED_UP</c> moves neither back.
    /// </summary>
    [Fact]
    public async Task ACancellationAfterADeliveryOnlyWaslaRecorded_Wins_AndAPickupStaysDelivered()
    {
        await StartAsync(real: true);
        var delivery = Guid.Parse(await RemoteOrderIdAsync(await DispatchAsync(RemoteId, Order("ys-tok-late"), Token(Secret))));
        var pickup = Guid.Parse(await RemoteOrderIdAsync(await DispatchAsync(RemoteId, PickupOrder("ys-tok-latep"), Token(Secret))));
        await SetStatusAsync(delivery, OrderStatus.OnTheWay);
        await SetStatusAsync(pickup, OrderStatus.ReadyForPickup);
        await using var scope = _api.Services.CreateAsyncScope();
        var actions = scope.ServiceProvider.GetRequiredService<IOrderActionService>();
        Assert.True((await actions.MarkDeliveredAsync(_web.AlphaId, delivery, CancellationToken.None)).Succeeded);
        Assert.True((await actions.MarkDeliveredAsync(_web.AlphaId, pickup, CancellationToken.None)).Succeeded);

        foreach (var id in new[] { delivery, pickup })
        {
            Assert.Equal(HttpStatusCode.OK, (await StatusAsync(RemoteId, id.ToString(), "ORDER_PICKED_UP", Token(Secret))).StatusCode);
            Assert.Equal(OrderStatus.Delivered, (await OrdersAsync(_web.AlphaId)).Single(o => o.Id == id).InternalStatus);
            Assert.Equal(HttpStatusCode.OK, (await StatusAsync(RemoteId, id.ToString(), "ORDER_CANCELLED", Token(Secret))).StatusCode);
        }

        var orders = await OrdersAsync(_web.AlphaId);
        var cancelled = orders.Single(o => o.Id == delivery);
        Assert.Equal(OrderStatus.Cancelled, cancelled.InternalStatus);
        Assert.NotNull(cancelled.CancelledAt);
        Assert.Null(cancelled.DeliveredAt);
        Assert.Null(cancelled.DeliveredAtSource);
        var kept = orders.Single(o => o.Id == pickup);
        Assert.Equal(OrderStatus.Delivered, kept.InternalStatus);
        Assert.NotNull(kept.DeliveredAt);
        Assert.Null(kept.CancelledAt);
    }

    /// <summary>
    /// <c>ORDER_PICKED_UP</c> means the order left the restaurant: a pickup is then Delivered, every other order on the way.
    /// It never moves an order back from a later or final status.
    /// </summary>
    [Fact]
    public async Task PickedUpFromTheMiddleware_CompletesAPickup_AndNeverMovesAnOrderBack()
    {
        await StartAsync();
        var pickup = await RemoteOrderIdAsync(await DispatchAsync(RemoteId, PickupOrder("ys-tok-p1"), Token(Secret)));
        var cancelledPickup = await RemoteOrderIdAsync(await DispatchAsync(RemoteId, PickupOrder("ys-tok-p2"), Token(Secret)));
        var courier = await RemoteOrderIdAsync(await DispatchAsync(RemoteId, Order("ys-tok-c1"), Token(Secret)));
        Assert.Equal(HttpStatusCode.OK, (await StatusAsync(RemoteId, cancelledPickup, "ORDER_CANCELLED", Token(Secret))).StatusCode);

        foreach (var id in new[] { pickup, cancelledPickup, courier, pickup })
            Assert.Equal(HttpStatusCode.OK, (await StatusAsync(RemoteId, id, "ORDER_PICKED_UP", Token(Secret))).StatusCode);

        var orders = await OrdersAsync(_web.AlphaId);
        var delivered = orders.Single(o => o.Id == Guid.Parse(pickup));
        Assert.Equal(OrderStatus.Delivered, delivered.InternalStatus);
        Assert.Equal("DELIVERED", delivered.PlatformStatus);
        Assert.NotNull(delivered.DeliveredAt);
        Assert.Equal(OrderStatus.Cancelled, orders.Single(o => o.Id == Guid.Parse(cancelledPickup)).InternalStatus);
        Assert.Equal(OrderStatus.OnTheWay, orders.Single(o => o.Id == Guid.Parse(courier)).InternalStatus);
    }

    // ── The courier at the restaurant (WAS-376) ─────────────────────────────────

    /// <summary>
    /// The rider's notices change what is said about the courier and nothing else: not the status, no receipt. A warning
    /// that comes late does not undo a newer one, and after the pickup none brings anything back.
    /// </summary>
    [Fact]
    public async Task RiderNotices_SayWhereTheCourierIs_UntilTheOrderLeaves()
    {
        await StartAsync();
        var order = OwnDeliveryOrder("ys-tok-rider-notice");
        var id = await RemoteOrderIdAsync(await DispatchAsync(RemoteId, order, Token(Secret)));
        var now = DateTime.UtcNow;

        await NoticeAsync("COURIER_ARRIVED_AT_VENDOR", null, OrderCourierArrivalState.AtRestaurant);
        await NoticeAsync("SHOW_RIDER_WAITING_WARNING", now.AddMinutes(-5), OrderCourierArrivalState.Waiting);
        var version = (await StoredAsync()).ChangeVersion;
        await NoticeAsync("SHOW_RIDER_WAITING_WARNING", now.AddMinutes(-5), OrderCourierArrivalState.Waiting);
        await NoticeAsync("COURIER_ARRIVED_AT_VENDOR", null, OrderCourierArrivalState.Waiting);
        Assert.Equal(version, (await StoredAsync()).ChangeVersion);

        // The same order delivered again says nothing about a courier.
        Assert.Equal(HttpStatusCode.OK, (await DispatchAsync(RemoteId, order, Token(Secret))).StatusCode);
        Assert.Equal(OrderCourierArrivalState.Waiting, (await StoredAsync()).CourierArrivalState);

        await NoticeAsync("HIDE_RIDER_WAITING_WARNING", now.AddMinutes(-2), OrderCourierArrivalState.AtRestaurant);
        await NoticeAsync("SHOW_RIDER_WAITING_WARNING", now.AddMinutes(-3), OrderCourierArrivalState.AtRestaurant);
        await NoticeAsync("SHOW_RIDER_WAITING_WARNING", now.AddMinutes(-1), OrderCourierArrivalState.Waiting);
        Assert.Equal(OrderStatus.New, (await StoredAsync()).InternalStatus);

        Assert.Equal(HttpStatusCode.OK, (await StatusAsync(RemoteId, id, "ORDER_PICKED_UP", Token(Secret))).StatusCode);
        var left = await StoredAsync();
        await NoticeAsync("HIDE_RIDER_WAITING_WARNING", now, OrderCourierArrivalState.Waiting);
        await NoticeAsync("COURIER_ARRIVED_AT_VENDOR", null, OrderCourierArrivalState.Waiting);
        var after = await StoredAsync();
        Assert.Equal((OrderStatus.OnTheWay, left.ChangeVersion), (after.InternalStatus, after.ChangeVersion));
        Assert.Null(OrderCourierArrival.For(after.FulfillmentMode, after.InternalStatus, after.CourierArrivalState, null, null, now));

        async Task NoticeAsync(string status, DateTime? occurredAt, OrderCourierArrivalState expected)
        {
            var time = occurredAt is { } at ? $",\"occurredAt\":\"{at:yyyy-MM-ddTHH:mm:ss.fffZ}\"" : string.Empty;
            var answer = await SendAsync(HttpMethod.Put, $"/webhooks/yemeksepeti/remoteId/{RemoteId}/remoteOrder/{id}/posOrderStatus",
                $"{{\"status\":\"{status}\",\"message\":\"\"{time}}}", Token(Secret));
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            Assert.Equal(expected, (await StoredAsync()).CourierArrivalState);
        }

        async Task<Order> StoredAsync() => Assert.Single(await OrdersAsync(_web.AlphaId));
    }

    /// <summary>A pickup and an order the restaurant delivers have no platform courier: the notices are answered and dropped.</summary>
    [Fact]
    public async Task RiderNotices_ForAnOrderWithoutAPlatformCourier_ChangeNothing()
    {
        await StartAsync();
        foreach (var order in new[] { Order("ys-tok-own"), PickupOrder("ys-tok-gelal") })
        {
            var id = await RemoteOrderIdAsync(await DispatchAsync(RemoteId, order, Token(Secret)));
            foreach (var status in new[] { "COURIER_ARRIVED_AT_VENDOR", "SHOW_RIDER_WAITING_WARNING" })
                Assert.Equal(HttpStatusCode.OK, (await StatusAsync(RemoteId, id, status, Token(Secret))).StatusCode);
        }

        Assert.All(await OrdersAsync(_web.AlphaId), o => Assert.Null(o.CourierArrivalState));
    }

    // ── Mark ready (WAS-338) ────────────────────────────────────────────────────

    /// <summary>
    /// "Hazır" tells a Delivery Hero rider that the food is prepared (preparation-completed, an Own Delivery Order only).
    /// A pickup and a vendor-delivery order become ready in Wasla without a request; the pickup is then handed over.
    /// </summary>
    [Fact]
    public async Task MarkReady_TellsARider_AndSendsNothingForAPickupOrAVendorDelivery()
    {
        await StartAsync(real: true);
        var rider = Guid.Parse(await RemoteOrderIdAsync(await DispatchAsync(RemoteId, OwnDeliveryOrder("ys-tok-rider"), Token(Secret))));
        var pickup = Guid.Parse(await RemoteOrderIdAsync(await DispatchAsync(RemoteId, PickupOrder("ys-tok-pickup2"), Token(Secret))));
        var vendor = Guid.Parse(await RemoteOrderIdAsync(await DispatchAsync(RemoteId, Order("ys-tok-vendor2"), Token(Secret))));

        await using var scope = _api.Services.CreateAsyncScope();
        var actions = scope.ServiceProvider.GetRequiredService<IOrderActionService>();
        foreach (var id in new[] { rider, pickup, vendor })
            Assert.True((await actions.TryApproveAsync(_web.AlphaId, id, CancellationToken.None)).Succeeded);
        var ready = new List<OrderActionResult>();
        foreach (var id in new[] { rider, pickup, vendor })
            ready.Add(await actions.MarkReadyForPickupAsync(_web.AlphaId, id, CancellationToken.None));
        var handedOver = await actions.MarkDeliveredAsync(_web.AlphaId, pickup, CancellationToken.None);

        Assert.All(ready, r => Assert.True(r.Succeeded, r.MessageKey));
        Assert.True(handedOver.Succeeded, handedOver.MessageKey);
        var calls = _middleware.Requests.Where(r => r.Path != "/v2/login").Select(r => $"{r.Method} {r.Path}").ToArray();
        Assert.Equal(
            [
                "POST /v2/order/status/ys-tok-rider", "POST /v2/order/status/ys-tok-pickup2", "POST /v2/order/status/ys-tok-vendor2",
                "POST /v2/orders/ys-tok-rider/preparation-completed",
                "POST /v2/order/status/ys-tok-pickup2"
            ],
            calls);
        Assert.Equal(string.Empty, _middleware.Requests.Single(r => r.Path.EndsWith("/preparation-completed", StringComparison.Ordinal)).Body);
        var orders = await OrdersAsync(_web.AlphaId);
        Assert.Equal(OrderStatus.ReadyForPickup, orders.Single(o => o.Id == rider).InternalStatus);
        Assert.Equal(OrderStatus.Delivered, orders.Single(o => o.Id == pickup).InternalStatus);
        Assert.Equal(OrderStatus.ReadyForPickup, orders.Single(o => o.Id == vendor).InternalStatus);
        Assert.All(orders, o => Assert.Null(o.ProviderCallTarget));
    }

    /// <summary>
    /// A preparation-completed call whose answer is lost is never sent again; the rider's pickup (<c>ORDER_PICKED_UP</c>)
    /// settles the order.
    /// </summary>
    [Fact]
    public async Task AMarkReadyWithALostAnswer_IsNeverSentAgain_AndTheRidersPickupSettlesIt()
    {
        await StartAsync(real: true);
        var orderId = Guid.Parse(await RemoteOrderIdAsync(await DispatchAsync(RemoteId, OwnDeliveryOrder("ys-tok-ready-lost"), Token(Secret))));
        await SetStatusAsync(orderId, OrderStatus.Preparing);
        _middleware.FailStatusUpdates = true;

        await using var scope = _api.Services.CreateAsyncScope();
        var actions = scope.ServiceProvider.GetRequiredService<IOrderActionService>();
        var first = await actions.MarkReadyForPickupAsync(_web.AlphaId, orderId, CancellationToken.None);
        _middleware.FailStatusUpdates = false;
        var retry = await actions.MarkReadyForPickupAsync(_web.AlphaId, orderId, CancellationToken.None);

        Assert.Equal("Orders.ProviderStepUnconfirmed", first.MessageKey);
        Assert.Equal("Orders.ProviderStepUnconfirmed", retry.MessageKey);
        Assert.Single(_middleware.Requests, r => r.Path == "/v2/orders/ys-tok-ready-lost/preparation-completed");
        Assert.Equal(OrderStatus.ReadyForPickup, Assert.Single(await OrdersAsync(_web.AlphaId)).ProviderCallTarget);

        Assert.Equal(HttpStatusCode.OK, (await StatusAsync(RemoteId, orderId.ToString(), "ORDER_PICKED_UP", Token(Secret))).StatusCode);
        Assert.Equal(OrderStatus.OnTheWay, Assert.Single(await OrdersAsync(_web.AlphaId)).InternalStatus);
    }

    [Fact]
    public async Task AcceptOfAnOrderWhoseCallbackPointsElsewhere_SendsNothing_AndLeavesTheOrderNew()
    {
        await StartAsync(real: true);
        var orderId = Guid.Parse(await RemoteOrderIdAsync(await DispatchAsync(RemoteId, Order("ys-tok-foreign", callbackHost: "https://attacker.example"), Token(Secret))));

        await using var scope = _api.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IOrderActionService>().TryApproveAsync(_web.AlphaId, orderId, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Empty(_middleware.Requests);
        Assert.Equal(OrderStatus.New, Assert.Single(await OrdersAsync(_web.AlphaId)).InternalStatus);
    }

    [Fact]
    public async Task PathsWithoutAnEndpoint_UnderTheReceiver_AreRefused_NeverRedirectedOrAnswered()
    {
        await StartAsync();

        var root = await SendAsync(HttpMethod.Get, "/webhooks/yemeksepeti", null, Token(Secret));
        var wrongMethod = await SendAsync(HttpMethod.Get, $"/webhooks/yemeksepeti/order/{RemoteId}", null, Token(Secret));

        // The receiver's own routes are the only anonymous ones; anything else falls to the Api's default policy.
        Assert.Equal(HttpStatusCode.Unauthorized, root.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongMethod.StatusCode);
        Assert.Empty(await OrdersAsync(_web.AlphaId));
    }

    [Fact]
    public async Task WithTheProviderCaptureOn_ADispatchIsStoredAsBefore_AndWrittenWithItsBodyAndAnswer_WithoutTheToken()
    {
        await StartAsync(real: true, capture: true);
        var token = Token(Secret);

        var response = await DispatchAsync(RemoteId, Order("ys-capture-1"), token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var order = Assert.Single(await OrdersAsync(_web.AlphaId));
        using var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(order.Id.ToString(), answer.RootElement.GetProperty("remoteResponse").GetProperty("remoteOrderId").GetString());

        var text = await SingleCaptureFileAsync();
        using var record = JsonDocument.Parse(text);
        var json = record.RootElement;
        Assert.Equal("incoming", json.GetProperty("direction").GetString());
        Assert.Equal("webhook-yemeksepeti", json.GetProperty("client").GetString());
        Assert.Equal(200, json.GetProperty("status").GetInt32());
        Assert.Equal("ys-capture-1", json.GetProperty("requestBody").GetProperty("token").GetString());
        Assert.Equal(order.Id.ToString(), json.GetProperty("responseBody").GetProperty("remoteResponse").GetProperty("remoteOrderId").GetString());
        foreach (var canary in new[] { token["Bearer ".Length..], Secret, "Authorization" })
            Assert.DoesNotContain(canary, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WithTheProviderCaptureOn_ARefusedDispatchIsWrittenWithoutItsBody()
    {
        await StartAsync(real: true, capture: true);

        var response = await DispatchAsync(RemoteId, Order("ys-capture-refused"), Token("another-secret-that-is-long-enough"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(await OrdersAsync(_web.AlphaId));
        var text = await SingleCaptureFileAsync();
        using var record = JsonDocument.Parse(text);
        Assert.Equal(401, record.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("[not captured: not read by the endpoint]", record.RootElement.GetProperty("requestBody").GetString());
        Assert.DoesNotContain("ys-capture-refused", text, StringComparison.Ordinal);
    }

    // ── Whether orders arrive, for the Live Screen (WAS-344) ───────────────────

    /// <summary>
    /// Wasla's own check of the public address: an empty 204 while the receiver takes orders, 404 while it is off, on a
    /// host without a tenant, without a secret, and without a capture file or a log line of its own.
    /// </summary>
    [Fact]
    public async Task TheReadyPath_AnswersNoContent_WithoutASecret_AndLeavesNoTrace()
    {
        await StartAsync(real: true, capture: true);

        var ready = await SendAsync(HttpMethod.Get, "/webhooks/yemeksepeti/ready", null, null);
        // A dispatch after it: once that request's own file is there, a file of the check would be too.
        var refused = await DispatchAsync(RemoteId, Order("ys-after-check"), Token("another-secret-that-is-long-enough"));

        Assert.Equal(HttpStatusCode.NoContent, ready.StatusCode);
        Assert.Empty(await ready.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        Assert.True(ready.Headers.CacheControl?.NoStore);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Contains("/webhooks/yemeksepeti/order/", await SingleCaptureFileAsync(), StringComparison.Ordinal);
        // ASP.NET Core's own request lines are below Wasla.Api's log level; its completion line of a check is too.
        Assert.DoesNotContain(_api.Logs.Entries, e => e.Contains(" Wasla.", StringComparison.Ordinal) && e.Contains("yemeksepeti/ready", StringComparison.OrdinalIgnoreCase));
        Assert.True(RequestDiagnosticPaths.LogCompletionAtDebug("/webhooks/yemeksepeti/ready", StatusCodes.Status204NoContent));
        Assert.True(RequestDiagnosticPaths.LogCompletionAtDebug("/webhooks/yemeksepeti/ready", StatusCodes.Status404NotFound));
        Assert.False(RequestDiagnosticPaths.LogCompletionAtDebug("/webhooks/yemeksepeti/ready", StatusCodes.Status500InternalServerError));
        Assert.False(RequestDiagnosticPaths.LogCompletionAtDebug("/webhooks/yemeksepeti/order/wasla-test-hb-54", StatusCodes.Status200OK));
    }

    [Fact]
    public async Task TheReadyPath_AnswersNotFound_WhileTheReceiverIsOff()
    {
        await StartAsync(enabled: false);

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, "/webhooks/yemeksepeti/ready", null, null)).StatusCode);
    }

    /// <summary>
    /// The tenant database refuses the order: the middleware gets the same 500 as before and that restaurant alone is
    /// marked. The next order Wasla takes clears the mark.
    /// </summary>
    [Fact]
    public async Task AnOrderThatCannotBeStored_MarksOnlyItsRestaurant_UntilTheNextOrderIsTaken()
    {
        await StartAsync();
        _web.Tenants.Execute(_web.AlphaId, "CREATE TRIGGER fail_orders BEFORE INSERT ON \"Orders\" BEGIN SELECT RAISE(ABORT, 'synthetic storage failure'); END");

        var before = DateTime.UtcNow;
        var failed = await DispatchAsync(RemoteId, Order("ys-tok-fail"), Token(Secret));
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.DoesNotContain("synthetic storage failure", await failed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        await WaitUntilAsync(() => FailureOf(RemoteId) is not null);

        Assert.InRange(FailureOf(RemoteId)!.Value, before.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1));
        Assert.Null(FailureOf(BetaRemoteId));
        Assert.Null(FailureOf(OtherRemoteId));

        // The middleware retries the same order, this time with success.
        _web.Tenants.Execute(_web.AlphaId, "DROP TRIGGER fail_orders");
        var retried = await DispatchAsync(RemoteId, Order("ys-tok-fail"), Token(Secret));
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        await WaitUntilAsync(() => FailureOf(RemoteId) is null);
        Assert.Single(await OrdersAsync(_web.AlphaId));
    }

    /// <summary>Even with its whole tenant database gone the restaurant is marked: the mark is in CentralDb.</summary>
    [Fact]
    public async Task WithTheTenantDatabaseUnreachable_TheRestaurantIsStillMarked()
    {
        await StartAsync();
        _web.Tenants.Override(_web.AlphaId, _ => throw new InvalidOperationException("Synthetic: the tenant database is unreachable."));

        var response = await DispatchAsync(RemoteId, Order("ys-tok-db-down"), Token(Secret));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        await WaitUntilAsync(() => FailureOf(RemoteId) is not null);
        Assert.Null(FailureOf(BetaRemoteId));
    }

    /// <summary>
    /// A refused order is not taken either: the answers stay what they were (400 with a reason), and the restaurant whose
    /// Remote ID it named is marked. Beta's setup and connection disagree here, so its orders are refused.
    /// </summary>
    [Fact]
    public async Task ARefusedOrder_MarksTheKnownRestaurant()
    {
        await StartAsync();

        var beta = await DispatchAsync(BetaRemoteId, Order("ys-tok-beta-refused"), Token(Secret));
        await WaitUntilAsync(() => FailureOf(BetaRemoteId) is not null);
        Assert.Null(FailureOf(RemoteId));
        var unreadable = await DispatchAsync(RemoteId, "{not json", Token(Secret));
        await WaitUntilAsync(() => FailureOf(RemoteId) is not null);

        foreach (var response in new[] { beta, unreadable })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.Equal("TECHNICAL_PROBLEM", body.RootElement.GetProperty("reason").GetString());
        }
    }

    /// <summary>A refused token and a Remote ID nobody holds say nothing about any restaurant, and nor does a status update.</summary>
    [Fact]
    public async Task AWrongTokenAnUnknownRemoteIdOrAStatusUpdate_MarksNobody()
    {
        await StartAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await DispatchAsync(RemoteId, Order("ys-tok-forged"), Token("another-secret-that-is-long-enough"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await DispatchAsync("wasla-test-unknown", Order("ys-tok-nobody"), Token(Secret))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await DispatchAsync(OtherRemoteId, Order("ys-tok-retired-id"), Token(Secret))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await StatusAsync(RemoteId, Guid.NewGuid().ToString("D"), "ORDER_CANCELLED", Token(Secret))).StatusCode);
        // Records run in order after each answer; a failure that is recorded last shows the earlier ones had their chance.
        await DispatchAsync(BetaRemoteId, Order("ys-tok-last"), Token(Secret));
        await WaitUntilAsync(() => FailureOf(BetaRemoteId) is not null);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);

        Assert.Null(FailureOf(RemoteId));
        Assert.Null(FailureOf(OtherRemoteId));
    }

    /// <summary>A record that cannot be written changes no answer: it is attempted after the answer, and only logged.</summary>
    [Fact]
    public async Task ARecordThatFails_ChangesNoAnswer()
    {
        await StartAsync(recordsFail: true);

        var refused = await DispatchAsync(RemoteId, "{not json", Token(Secret));
        var taken = await DispatchAsync(RemoteId, Order("ys-tok-record-fails"), Token(Secret));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        await RemoteOrderIdAsync(taken);
        await WaitUntilAsync(() => _api.Logs.Entries.Count(e => e.Contains("could not be recorded for the restaurant's Live Screen", StringComparison.Ordinal)) == 2);
        Assert.Null(FailureOf(RemoteId));
    }

    private DateTime? FailureOf(string remoteId) => Setups().Single(s => s.RemoteId == remoteId).LastOrderFailureAtUtc;
    /// <summary>
    /// WAS-378: a payment text with a word Wasla does not know is logged when the order is new, alone and with its digits
    /// hidden, and not again when the order is delivered again. A known text is not logged.
    /// </summary>
    [Fact]
    public async Task AnUnknownPaymentText_IsLoggedOnce_AndAlone()
    {
        await StartAsync();
        string Paid(string token, string type) => Order(token).Replace("{ \"status\": \"paid\", \"type\": \"online\" }", $"{{ \"status\": \"pending\", \"type\": \"{type}\" }}", StringComparison.Ordinal);

        for (var time = 0; time < 2; time++)
        {
            Assert.Equal(HttpStatusCode.OK, (await DispatchAsync(RemoteId, Paid("ys-pay-1", "Örnekpay 5555 4444"), Token(Secret))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await DispatchAsync(RemoteId, Paid("ys-pay-2", "Multinet Kartı"), Token(Secret))).StatusCode);
        }

        var orders = await OrdersAsync(_web.AlphaId);
        Assert.Equal(PaymentMethod.Unknown, orders.Single(o => o.ExternalOrderId == "ys-pay-1").PaymentMethod);
        var card = orders.Single(o => o.ExternalOrderId == "ys-pay-2");
        Assert.Equal((PaymentMethod.MealCard, MealCardBrand.Multinet, MealCardForm.Card), (card.PaymentMethod, card.MealCardBrand, card.MealCardForm));
        var entry = Assert.Single(_api.Logs.Entries, e => e.Contains("payment.type", StringComparison.Ordinal));
        Assert.Contains("PaymentType=Örnekpay #### ####", entry, StringComparison.Ordinal);
        foreach (var other in new[] { "ys-pay-1", "hb54", "Müşteri", "5555", orders[0].Id.ToString() })
            Assert.DoesNotContain(other, entry, StringComparison.Ordinal);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>The single capture file; it is written after the answer has been sent, so it may appear a moment later.</summary>
    private async Task<string> SingleCaptureFileAsync()
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (Directory.Exists(_captureFolder) && Directory.GetFiles(_captureFolder, "*.json", SearchOption.AllDirectories) is [var file])
                return await File.ReadAllTextAsync(file);
            await Task.Delay(100);
        }

        throw new Xunit.Sdk.XunitException("No single capture file was written.");
    }

    private Task<HttpResponseMessage> DispatchAsync(string remoteId, string body, string? authorization, string contentType = "application/json") =>
        SendAsync(HttpMethod.Post, $"/webhooks/yemeksepeti/order/{remoteId}", body, authorization, contentType);

    private Task<HttpResponseMessage> StatusAsync(string remoteId, string remoteOrderId, string status, string? authorization) =>
        SendAsync(HttpMethod.Put, $"/webhooks/yemeksepeti/remoteId/{remoteId}/remoteOrder/{remoteOrderId}/posOrderStatus",
            JsonSerializer.Serialize(new { status, message = "synthetic" }), authorization);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? body, string? authorization, string contentType = "application/json")
    {
        using var client = new HttpClient { BaseAddress = _api.BaseAddress };
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Host = NonTenantHost;
        if (authorization is not null)
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, contentType);
        var response = await client.SendAsync(request);
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    private static async Task<string> RemoteOrderIdAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("remoteResponse").GetProperty("remoteOrderId").GetString()!;
    }

    private void AddSetup(Guid tenantId, string remoteId, YemeksepetiLinkStatus status, bool retired = false)
    {
        using var central = _web.Central.CreateContext();
        var now = DateTime.UtcNow;
        central.YemeksepetiRestaurantLinks.Add(new YemeksepetiRestaurantLink
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            RemoteId = remoteId,
            RestaurantReference = "https://www.yemeksepeti.com/restaurant/hb54/hardal-burger",
            VendorCode = "hb54",
            Status = status,
            RequestedAtUtc = now,
            RetiredAtUtc = retired ? now : null,
            UpdatedAtUtc = now
        });
        central.SaveChanges();
    }

    private List<YemeksepetiRestaurantLink> Setups()
    {
        using var central = _web.Central.CreateContext();
        return central.YemeksepetiRestaurantLinks.AsNoTracking().ToList();
    }

    private List<YemeksepetiUnroutedOrder> UnroutedOrders()
    {
        using var central = _web.Central.CreateContext();
        return central.YemeksepetiUnroutedOrders.AsNoTracking().ToList();
    }
    private async Task SetStatusAsync(Guid orderId, OrderStatus status)
    {
        await using var db = Tenant(_web.AlphaId);
        await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.InternalStatus, status));
    }

    /// <summary>A synthetic pickup order (expeditionType pickup, no delivery object), as the plugin API documents it.</summary>
    private static string PickupOrder(string token) => Order(token)
        .Replace("\"expeditionType\": \"delivery\"", "\"expeditionType\": \"pickup\", \"pickup\": { \"pickupTime\": \"2026-12-18T12:40:00.000Z\", \"pickupCode\": \"P-4821\", \"pickupCity\": \"\", \"pickupAddress\": \"\" }", StringComparison.Ordinal)
        .Replace(DeliveryObject, "\"delivery\": null", StringComparison.Ordinal);

    /// <summary>A synthetic Own Delivery Order: a Delivery Hero rider collects it at <c>riderPickupTime</c>; no address.</summary>
    private static string OwnDeliveryOrder(string token) => Order(token)
        .Replace(DeliveryObject, "\"delivery\": { \"address\": null, \"expectedDeliveryTime\": \"2026-12-18T12:45:00.000Z\", \"riderPickupTime\": \"2026-12-18T12:25:00.000Z\" }", StringComparison.Ordinal);

    private const string DeliveryObject = """
          "delivery": {
            "address": { "street": "Atatürk Cd.", "number": "12", "building": "A", "floor": "3", "flatNumber": "7", "city": "Akyazı", "deliveryArea": "Merkez" },
            "expectedDeliveryTime": "2026-12-18T12:45:00.000Z",
            "riderPickupTime": null
          }
        """;

    private TenantDbContext Tenant(Guid tenantId) =>
        new(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(_web.Tenants.ConnectionStringFor(tenantId)).Options);

    private async Task<List<Order>> OrdersAsync(Guid tenantId)
    {
        await using var db = Tenant(tenantId);
        return await db.Orders.AsNoTracking().ToListAsync();
    }

    /// <summary>A middleware JWT: HS512 over the secret with <c>service: middleware</c>, unless a test changes a part.</summary>
    private static string Token(string secret, string? service = "middleware", string alg = "HS512", int? expiresInSeconds = null)
    {
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { typ = "JWT", alg }));
        var claims = new Dictionary<string, object>();
        if (service is not null)
            claims["service"] = service;
        if (expiresInSeconds is { } seconds)
            claims["exp"] = DateTimeOffset.UtcNow.AddSeconds(seconds).ToUnixTimeSeconds();
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(claims));
        var key = Encoding.UTF8.GetBytes(secret);
        var data = Encoding.ASCII.GetBytes(header + "." + payload);
        var signature = alg == "HS256" ? HMACSHA256.HashData(key, data) : HMACSHA512.HashData(key, data);
        return "Bearer " + header + "." + payload + "." + Base64Url(signature);
    }

    private static string Unsigned(string alg) =>
        Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { typ = "JWT", alg })) + "."
        + Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { service = "middleware" })) + ".AAAA";

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// A synthetic vendor-delivery order for the test restaurant, shaped like the documented dispatch body, with one
    /// property the contract does not name (the plugin must ignore it).
    /// </summary>
    private static string Order(string token, string callbackHost = Middleware, int pad = 0) => $$"""
        {
          "token": "{{token}}",
          "code": "hb54-a1b2",
          "shortCode": "17",
          "createdAt": "2026-12-18T12:00:00.000Z",
          "expiryDate": "2026-12-18T12:10:00.000Z",
          "comments": { "customerComment": "Zile basmayın" },
          "customer": { "firstName": "Deneme", "lastName": "Müşteri", "mobilePhone": "+905550000000", "email": "" },
          "delivery": {
            "address": { "street": "Atatürk Cd.", "number": "12", "building": "A", "floor": "3", "flatNumber": "7", "city": "Akyazı", "deliveryArea": "Merkez" },
            "expectedDeliveryTime": "2026-12-18T12:45:00.000Z",
            "riderPickupTime": null
          },
          "discounts": [],
          "expeditionType": "delivery",
          "localInfo": { "countryCode": "TR", "currencySymbol": "TL", "platform": "Yemeksepeti", "platformKey": "YS_TR" },
          "payment": { "status": "paid", "type": "online" },
          "test": true,
          "preOrder": false,
          "platformRestaurant": { "id": "hb54" },
          "price": {
            "deliveryFees": [ { "name": "delivery", "value": 15 } ],
            "grandTotal": "265.00", "subTotal": "250.00", "totalNet": "230.00", "vatTotal": "20.00",
            "payRestaurant": "250.00", "minimumDeliveryValue": ""
          },
          "products": [
            { "id": "p1", "name": "Hardal Burger", "quantity": "2", "unitPrice": "100.00", "paidPrice": "200.00", "comment": "Soğansız",
              "selectedToppings": [ { "id": "t1", "name": "Ekstra peynir", "price": "10.00", "quantity": 1, "type": "EXTRA", "children": [] } ] },
            { "id": "p2", "name": "Ayran", "quantity": "1", "unitPrice": "50.00", "paidPrice": "50.00", "selectedToppings": [] }
          ],
          "vouchers": [],
          "corporateTaxId": "",
          "callbackUrls": {
            "orderAcceptedUrl": "{{callbackHost}}/v2/order/status/{{token}}",
            "orderRejectedUrl": "{{callbackHost}}/v2/order/status/{{token}}",
            "orderPickedUpUrl": "{{callbackHost}}/v2/order/status/{{token}}",
            "orderPreparedUrl": "{{callbackHost}}/v2/orders/{{token}}/preparation-completed"
          },
          "somePropertyAddedLater": { "pad": "{{new string('x', pad)}}" }
        }
        """;

    private sealed record MiddlewareRequest(string Method, string Path, string? Authorization, string Body);

    /// <summary>The Delivery Hero middleware: the login issues one token; status updates answer the documented 200.</summary>
    private sealed class FakeMiddleware
    {
        public ConcurrentQueue<MiddlewareRequest> Requests { get; } = new();

        /// <summary>Status updates fail like a lost connection: the request may or may not have reached the middleware.</summary>
        public bool FailStatusUpdates { get; set; }

        /// <summary>The answer to a status update; the documented 200 by default.</summary>
        public HttpStatusCode StatusUpdateAnswer { get; set; } = HttpStatusCode.OK;

        /// <summary>When set, a status update is answered only after this completes.</summary>
        public TaskCompletionSource? HoldStatusUpdates { get; set; }
    }

    /// <summary>A scope factory of a process that has stopped: every scope fails.</summary>
    private sealed class StoppedScopeFactory : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException("Synthetic stop before the approval.");
    }

    private sealed class FakeMiddlewareHandler(FakeMiddleware middleware) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            middleware.Requests.Enqueue(new MiddlewareRequest(request.Method.Method, request.RequestUri!.AbsolutePath, request.Headers.Authorization?.ToString(), body));
            if (request.RequestUri.Host != "middleware.example")
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            var login = request.RequestUri.AbsolutePath == "/v2/login";
            if (!login && middleware.HoldStatusUpdates is { } hold)
                await hold.Task.WaitAsync(cancellationToken);
            if (!login && middleware.FailStatusUpdates)
                throw new HttpRequestException("Synthetic connection reset after the request was sent.");
            if (!login && middleware.StatusUpdateAnswer != HttpStatusCode.OK)
                return new HttpResponseMessage(middleware.StatusUpdateAnswer) { Content = new StringContent("""{"code":"POS_ERROR","message":"synthetic"}""", Encoding.UTF8, "application/json") };
            var logins = middleware.Requests.Count(r => r.Path == "/v2/login");
            var json = login
                ? $$"""{"access_token":"middleware-token-{{logins}}","expires_in":1800,"token_type":"bearer"}"""
                : """{"message":"Order status successfully changed."}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
