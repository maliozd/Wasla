using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;
using Wasla.Web.Areas.Tenant.Controllers;
using Wasla.Web.Security;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// Behavioral coverage for the Live Screen snapshot.
/// The SQLite model exercises the query; it does not prove SQL Server translation or the HTTP pipeline.
/// </summary>
public sealed class LiveScreenSnapshotTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 9, 23, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTime NowUtc = Now.UtcDateTime;

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly TenantSqlite _databases = new();
    private readonly FixedTimeProvider _clock = new(Now);

    [Fact]
    public async Task ActiveOrder_ReceivedYesterday_IsIncluded()
    {
        var id = await SeedAsync(_tenantId, OrderStatus.Preparing, NowUtc.AddDays(-1));

        var snapshot = await ReadAsync(_tenantId);

        Assert.Equal(NowUtc, snapshot.ServerTimeUtc);
        Assert.Contains(snapshot.Orders, order => order.Id == id);
    }

    [Fact]
    public async Task MoreThanOneHundredActiveOrders_AreReturnedWithoutTruncation()
    {
        var ids = new List<Guid>();
        for (var i = 0; i < 101; i++)
            ids.Add(await SeedAsync(_tenantId, OrderStatus.New, NowUtc.AddMinutes(-i), code: $"TY-{i:000}"));

        await SeedAsync(_tenantId, OrderStatus.Cancelled, NowUtc, code: "TY-CANCELLED");

        var snapshot = await ReadAsync(_tenantId);

        Assert.Equal(101, snapshot.Orders.Count);
        Assert.Equal(ids.OrderBy(id => id).ToArray(), snapshot.Orders.Select(order => order.Id).OrderBy(id => id).ToArray());
        Assert.DoesNotContain(snapshot.Orders, order => order.DisplayNumber == "TY-CANCELLED");
    }

    [Fact]
    public async Task DeliveredOrders_RespectTheInclusiveTwoMinuteBoundary()
    {
        var inside = await SeedAsync(_tenantId, OrderStatus.Delivered, NowUtc.AddHours(-3), NowUtc.AddSeconds(-90), "TY-INSIDE");
        var exact = await SeedAsync(_tenantId, OrderStatus.Delivered, NowUtc.AddHours(-3), NowUtc.AddMinutes(-2), "TY-EXACT");
        var outside = await SeedAsync(_tenantId, OrderStatus.Delivered, NowUtc.AddHours(-3), NowUtc.AddMinutes(-2).AddSeconds(-1), "TY-OUTSIDE");
        var future = await SeedAsync(_tenantId, OrderStatus.Delivered, NowUtc.AddHours(-3), NowUtc.AddMinutes(1), "TY-FUTURE");
        var atNow = await SeedAsync(_tenantId, OrderStatus.Delivered, NowUtc.AddHours(-3), NowUtc, "TY-NOW");

        var snapshot = await ReadAsync(_tenantId);
        var ids = snapshot.Orders.Select(order => order.Id).ToHashSet();

        Assert.Equal(NowUtc, snapshot.ServerTimeUtc);
        Assert.Contains(inside, ids);
        Assert.Contains(exact, ids);
        Assert.Contains(atNow, ids);
        Assert.DoesNotContain(outside, ids);
        Assert.DoesNotContain(future, ids);
    }

    [Fact]
    public async Task DeliveredOrder_WithMissingDeliveredAt_IsExcluded()
    {
        var missing = await SeedAsync(_tenantId, OrderStatus.Delivered, NowUtc.AddMinutes(-1), deliveredAt: null, code: "TY-NO-TIME");
        var known = await SeedAsync(_tenantId, OrderStatus.Delivered, NowUtc.AddMinutes(-1), NowUtc.AddSeconds(-30), "TY-KNOWN");

        var snapshot = await ReadAsync(_tenantId);

        Assert.DoesNotContain(snapshot.Orders, order => order.Id == missing);
        Assert.Contains(snapshot.Orders, order => order.Id == known && order.DeliveredAtUtc == NowUtc.AddSeconds(-30));
    }

    [Fact]
    public async Task CancelledAndFailedOrders_AreExcluded()
    {
        await SeedAsync(_tenantId, OrderStatus.Cancelled, NowUtc, code: "TY-CANCELLED");
        await SeedAsync(_tenantId, OrderStatus.Failed, NowUtc, code: "TY-FAILED");
        var active = await SeedAsync(_tenantId, OrderStatus.OnTheWay, NowUtc.AddDays(-2), code: "TY-ACTIVE");

        var snapshot = await ReadAsync(_tenantId);

        Assert.Equal([active], snapshot.Orders.Select(order => order.Id).ToArray());
    }

    [Fact]
    public async Task Snapshot_ReturnsOnlyTheRequestedTenant()
    {
        var otherTenantId = Guid.NewGuid();
        var own = await SeedAsync(_tenantId, OrderStatus.New, NowUtc, code: "TY-OWN");
        await SeedAsync(otherTenantId, OrderStatus.New, NowUtc, code: "TY-OTHER");

        var snapshot = await ReadAsync(_tenantId);

        Assert.Equal([own], snapshot.Orders.Select(order => order.Id).ToArray());
    }

    [Fact]
    public async Task Snapshot_PreservesItemNotesAndRealStatuses()
    {
        var withItems = await SeedAsync(
            _tenantId,
            OrderStatus.Preparing,
            NowUtc.AddMinutes(-10),
            code: "TY-ITEMS",
            items:
            [
                new ItemSeed(Guid.Parse("00000000-0000-0000-0000-000000000002"), "Ayran", 2, null),
                new ItemSeed(Guid.Parse("00000000-0000-0000-0000-000000000001"), "Lahmacun", 1, "No onion")
            ]);
        await SeedAsync(_tenantId, OrderStatus.New, NowUtc, code: "TY-NEW");
        await SeedAsync(_tenantId, OrderStatus.Preparing, NowUtc, code: "TY-PREPARING");
        await SeedAsync(_tenantId, OrderStatus.ReadyForPickup, NowUtc, code: "TY-READY");
        await SeedAsync(_tenantId, OrderStatus.OnTheWay, NowUtc, code: "TY-WAY");

        var before = await CaptureAsync(_tenantId);
        var snapshot = await ReadAsync(_tenantId);
        var after = await CaptureAsync(_tenantId);

        Assert.Equal(before, after);
        Assert.Equal(
            [OrderStatus.New, OrderStatus.Preparing, OrderStatus.Preparing, OrderStatus.ReadyForPickup, OrderStatus.OnTheWay],
            snapshot.Orders.Select(order => order.Status).ToArray());

        var card = snapshot.Orders.Single(order => order.Id == withItems);
        Assert.Equal(OrderStatus.Preparing, card.Status);
        Assert.Equal(
            [("Lahmacun", 1, "No onion"), ("Ayran", 2, null)],
            card.Items.Select(item => (item.ProductName, item.Quantity, item.Notes)).ToArray());
    }

    [Fact]
    public async Task Snapshot_OrdersByStatusThenReceivedTimeThenId()
    {
        var olderNew = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var newerNew = Guid.Parse("00000000-0000-0000-0000-000000000003");
        var tiedLower = Guid.Parse("00000000-0000-0000-0000-000000000010");
        var tiedHigher = Guid.Parse("00000000-0000-0000-0000-000000000020");
        var preparing = Guid.Parse("00000000-0000-0000-0000-000000000030");

        await SeedAsync(_tenantId, OrderStatus.New, NowUtc.AddHours(-2), code: "TY-OLDER", id: olderNew);
        await SeedAsync(_tenantId, OrderStatus.New, NowUtc.AddHours(-1), code: "TY-NEWER", id: newerNew);
        await SeedAsync(_tenantId, OrderStatus.New, NowUtc.AddHours(-3), code: "TY-TIE-HIGH", id: tiedHigher);
        await SeedAsync(_tenantId, OrderStatus.New, NowUtc.AddHours(-3), code: "TY-TIE-LOW", id: tiedLower);
        await SeedAsync(_tenantId, OrderStatus.Preparing, NowUtc, code: "TY-PREP", id: preparing);

        var snapshot = await ReadAsync(_tenantId);

        Assert.Equal([newerNew, olderNew, tiedLower, tiedHigher, preparing], snapshot.Orders.Select(order => order.Id).ToArray());
    }

    [Fact]
    public async Task SnapshotJson_UsesTheOperationalShapeAndOmitsSensitiveFields()
    {
        await SeedAsync(
            _tenantId,
            OrderStatus.Preparing,
            NowUtc.AddMinutes(-5),
            code: "TY-42",
            phone: "+905551112233",
            address: "Secret Street 7",
            rawPayload: "{\"secret\":\"platform-payload\"}",
            customerNote: "Zili çalmayın, arayın.",
            items: [new ItemSeed(Guid.NewGuid(), "Lahmacun", 1, "No onion")]);

        var snapshot = await ReadAsync(_tenantId);
        var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(json);
        var order = document.RootElement.GetProperty("orders")[0];

        Assert.Equal(1, document.RootElement.GetProperty("todayOrderCount").GetInt32());
        Assert.Equal(0, document.RootElement.GetProperty("cancelledOrderCount").GetInt32());
        Assert.Equal(NowUtc, document.RootElement.GetProperty("serverTimeUtc").GetDateTime().ToUniversalTime());
        Assert.Equal("TY-42", order.GetProperty("displayNumber").GetString());
        Assert.Equal("TrendyolYemek", order.GetProperty("platform").GetString());
        Assert.Equal("Preparing", order.GetProperty("status").GetString());
        Assert.Equal("Lahmacun", order.GetProperty("items")[0].GetProperty("productName").GetString());
        Assert.Equal(1, order.GetProperty("items")[0].GetProperty("quantity").GetInt32());
        Assert.Equal("No onion", order.GetProperty("items")[0].GetProperty("notes").GetString());
        Assert.Equal("Test Customer", order.GetProperty("customerName").GetString());
        Assert.Equal("Secret Street 7", order.GetProperty("customerAddress").GetString());
        Assert.Equal("Zili çalmayın, arayın.", order.GetProperty("customerNote").GetString());
        Assert.NotEqual(
            order.GetProperty("customerNote").GetString(),
            order.GetProperty("items")[0].GetProperty("notes").GetString());
        Assert.False(order.TryGetProperty("customerPhone", out _));
        Assert.False(order.TryGetProperty("rawPayloadJson", out _));
        Assert.False(order.TryGetProperty("printJob", out _));
        Assert.DoesNotContain("+905551112233", json, StringComparison.Ordinal);
        Assert.DoesNotContain("platform-payload", json, StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, order.GetProperty("fulfillmentMode").ValueKind);
    }

    /// <summary>WAS-318: the Live Screen marks a pickup from the snapshot's mode, sent by name.</summary>
    [Fact]
    public async Task SnapshotJson_SendsTheFulfillmentModeByName()
    {
        var pickupId = await SeedAsync(_tenantId, OrderStatus.Preparing, NowUtc.AddMinutes(-5), code: "TY-P", fulfillmentMode: OrderFulfillmentMode.CustomerPickup);
        var courierId = await SeedAsync(_tenantId, OrderStatus.Preparing, NowUtc.AddMinutes(-4), code: "TY-C", fulfillmentMode: OrderFulfillmentMode.PlatformCourier);

        var snapshot = await ReadAsync(_tenantId);
        Assert.Equal(OrderFulfillmentMode.CustomerPickup, snapshot.Orders.Single(o => o.Id == pickupId).FulfillmentMode);
        var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(json);
        var orders = document.RootElement.GetProperty("orders").EnumerateArray().ToDictionary(o => o.GetProperty("id").GetGuid());

        Assert.Equal("CustomerPickup", orders[pickupId].GetProperty("fulfillmentMode").GetString());
        Assert.Equal("PlatformCourier", orders[courierId].GetProperty("fulfillmentMode").GetString());
    }

    /// <summary>
    /// WAS-320: the server decides whether the restaurant completes an order (OrderDeliveryPolicy) and the snapshot says
    /// so; the Live Screen only shows the action. Yemeksepeti pickups only: a Trendyol GO pickup's completion is WAS-315.
    /// </summary>
    [Fact]
    public async Task Snapshot_SaysWhichPickupsTheRestaurantCompletes()
    {
        var yemeksepeti = await SeedAsync(_tenantId, OrderStatus.ReadyForPickup, NowUtc.AddMinutes(-5), code: "YS-P", fulfillmentMode: OrderFulfillmentMode.CustomerPickup, platform: FoodPlatform.Yemeksepeti);
        var trendyol = await SeedAsync(_tenantId, OrderStatus.ReadyForPickup, NowUtc.AddMinutes(-4), code: "TY-P", fulfillmentMode: OrderFulfillmentMode.CustomerPickup);
        var courier = await SeedAsync(_tenantId, OrderStatus.ReadyForPickup, NowUtc.AddMinutes(-3), code: "YS-C", fulfillmentMode: OrderFulfillmentMode.PlatformCourier, platform: FoodPlatform.Yemeksepeti);

        var snapshot = await ReadAsync(_tenantId);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var orders = document.RootElement.GetProperty("orders").EnumerateArray().ToDictionary(o => o.GetProperty("id").GetGuid());

        Assert.True(orders[yemeksepeti].GetProperty("restaurantCompletesPickup").GetBoolean());
        // WAS-315: Trendyol GO pickups too.
        Assert.True(orders[trendyol].GetProperty("restaurantCompletesPickup").GetBoolean());
        Assert.False(orders[courier].GetProperty("restaurantCompletesPickup").GetBoolean());
    }

    /// <summary>
    /// WAS-367: the times the page warns and rings at come with the order, from the values the order was stored with
    /// (<see cref="OrderAcceptDeadlineTests"/> has the rule itself).
    /// </summary>
    [Fact]
    public async Task Snapshot_CarriesTheAcceptDeadline_OfOrdersThatWaitForAnAnswer()
    {
        var waiting = await SeedAsync(_tenantId, OrderStatus.New, NowUtc.AddMinutes(-5), code: "YS-W", platform: FoodPlatform.Yemeksepeti);
        var unconfirmed = await SeedAsync(_tenantId, OrderStatus.New, NowUtc.AddMinutes(-5), code: "YS-U", platform: FoodPlatform.Yemeksepeti);
        var preOrder = await SeedAsync(_tenantId, OrderStatus.New, NowUtc.AddMinutes(-1), code: "YS-O", platform: FoodPlatform.Yemeksepeti);
        var accepted = await SeedAsync(_tenantId, OrderStatus.Preparing, NowUtc.AddMinutes(-5), code: "YS-A", platform: FoodPlatform.Yemeksepeti);
        var trendyol = await SeedAsync(_tenantId, OrderStatus.New, NowUtc.AddMinutes(-5), code: "TY-W");
        await using (var db = await _databases.CreateAsync(_tenantId, CancellationToken.None))
        {
            await db.Orders.Where(o => o.Id == unconfirmed).ExecuteUpdateAsync(s => s.SetProperty(o => o.AutoApproveState, OrderAutoApproveState.Unconfirmed));
            await db.Orders.Where(o => o.Id == preOrder).ExecuteUpdateAsync(s => s.SetProperty(o => o.IsPreOrder, true).SetProperty(o => o.CreatedAtPlatform, NowUtc.AddHours(-3)));
        }

        var snapshot = await ReadAsync(_tenantId);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var deadlines = document.RootElement.GetProperty("orders").EnumerateArray().ToDictionary(o => o.GetProperty("id").GetGuid(), o => o.GetProperty("acceptDeadline"));

        Assert.Equal("""{"dueAtUtc":"2026-09-23T08:05:00Z","warnAtUtc":"2026-09-23T08:01:00Z","ringAtUtc":"2026-09-23T08:03:00Z"}""", deadlines[waiting].GetRawText());
        Assert.Equal("2026-09-23T08:09:00Z", deadlines[preOrder].GetProperty("dueAtUtc").GetString());
        Assert.All([unconfirmed, accepted, trendyol], id => Assert.Equal(JsonValueKind.Null, deadlines[id].ValueKind));
    }

    /// <summary>
    /// WAS-319: who reports the courier's departure and the delivery is decided on the server for each order, and the Live
    /// Screen only shows it. An unknown mode never counts as the restaurant's own courier.
    /// </summary>
    [Theory]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.RestaurantCourier, true, true, true)]
    [InlineData(FoodPlatform.TrendyolYemek, OrderFulfillmentMode.RestaurantCourier, true, true, false)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.PlatformCourier, false, true, true)]
    [InlineData(FoodPlatform.TrendyolYemek, OrderFulfillmentMode.PlatformCourier, false, false, false)]
    [InlineData(FoodPlatform.Yemeksepeti, null, false, true, true)]
    [InlineData(FoodPlatform.TrendyolYemek, null, false, false, false)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.CustomerPickup, false, false, false)]
    [InlineData(FoodPlatform.TrendyolYemek, OrderFulfillmentMode.CustomerPickup, false, false, false)]
    public async Task Snapshot_SaysWhichCourierStepsTheRestaurantReports(FoodPlatform platform, OrderFulfillmentMode? mode, bool departure, bool delivery, bool onlyInWasla)
    {
        var id = await SeedAsync(_tenantId, OrderStatus.ReadyForPickup, NowUtc.AddMinutes(-5), code: "K-1", fulfillmentMode: mode, platform: platform);

        var snapshot = await ReadAsync(_tenantId);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var order = document.RootElement.GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("id").GetGuid() == id);

        Assert.Equal(
            (departure, delivery, onlyInWasla),
            (order.GetProperty("restaurantReportsCourierSteps").GetBoolean(), order.GetProperty("restaurantCompletesDelivery").GetBoolean(), order.GetProperty("deliveryIsKnownOnlyToWasla").GetBoolean()));
    }

    /// <summary>
    /// WAS-330: the List card shows the address directions under the address, so the snapshot carries them; like the
    /// phone, the call code stays off the Live Screen snapshot. The order detail reads both.
    /// </summary>
    [Fact]
    public async Task Snapshot_CarriesTheDirections_NotTheCallCode_AndTheDetailReadsBoth()
    {
        var withDirections = await SeedAsync(
            _tenantId, OrderStatus.New, NowUtc.AddMinutes(-3), code: "TY-D", phone: "0212 000 00 00",
            address: "Kontrat Sokak 1", directions: "  Arka kapı, 3. kat ", callCode: "900000557");
        var without = await SeedAsync(_tenantId, OrderStatus.New, NowUtc.AddMinutes(-4), code: "TY-N");

        var snapshot = await ReadAsync(_tenantId);
        Assert.Equal("Arka kapı, 3. kat", snapshot.Orders.Single(o => o.Id == withDirections).CustomerAddressDirections);
        Assert.Null(snapshot.Orders.Single(o => o.Id == without).CustomerAddressDirections);

        var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(json);
        var order = document.RootElement.GetProperty("orders").EnumerateArray()
            .Single(o => o.GetProperty("displayNumber").GetString() == "TY-D");
        Assert.Equal("Arka kapı, 3. kat", order.GetProperty("customerAddressDirections").GetString());
        Assert.False(order.TryGetProperty("customerCallCode", out _));
        Assert.DoesNotContain("900000557", json, StringComparison.Ordinal);

        var reader = new OrderReadService(_databases, _clock, NullLogger<OrderReadService>.Instance);
        var detail = await reader.GetByIdAsync(_tenantId, withDirections, CancellationToken.None);
        Assert.NotNull(detail);
        Assert.Equal("Arka kapı, 3. kat", detail.CustomerAddressDirections);
        Assert.Equal("900000557", detail.CustomerCallCode);
        Assert.Equal("0212 000 00 00", detail.CustomerPhone);
        var plain = await reader.GetByIdAsync(_tenantId, without, CancellationToken.None);
        Assert.Null(plain!.CustomerAddressDirections);
        Assert.Null(plain.CustomerCallCode);
    }

    [Fact]
    public async Task DayCounts_UseTurkeyLocalReceivedAtAndStayOutOfTheActiveList()
    {
        var yesterdayActive = await SeedAsync(_tenantId, OrderStatus.New, NowUtc.AddDays(-1), code: "TY-YESTERDAY");
        var todayActive = await SeedAsync(_tenantId, OrderStatus.Preparing, new DateTime(2026, 9, 22, 21, 0, 0, DateTimeKind.Utc), code: "TY-TODAY");
        await SeedAsync(_tenantId, OrderStatus.Cancelled, NowUtc.AddHours(-1), code: "TY-CANCEL-TODAY");
        await SeedAsync(_tenantId, OrderStatus.Cancelled, NowUtc.AddDays(-1), code: "TY-CANCEL-YESTERDAY");
        await SeedAsync(
            _tenantId,
            OrderStatus.Delivered,
            new DateTime(2026, 9, 23, 1, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 9, 23, 1, 0, 0, DateTimeKind.Utc),
            "TY-DELIVERED-TODAY");

        var snapshot = await ReadAsync(_tenantId);
        var ids = snapshot.Orders.Select(order => order.Id).ToHashSet();

        Assert.Equal(3, snapshot.TodayOrderCount);
        Assert.Equal(1, snapshot.CancelledOrderCount);
        Assert.Contains(yesterdayActive, ids);
        Assert.Contains(todayActive, ids);
        Assert.DoesNotContain(snapshot.Orders, order => order.DisplayNumber.StartsWith("TY-CANCEL", StringComparison.Ordinal));
        Assert.DoesNotContain(snapshot.Orders, order => order.DisplayNumber == "TY-DELIVERED-TODAY");
    }

    [Fact]
    public async Task LiveData_ReadsTheAuthenticatedTenantAndPropagatesReadFailures()
    {
        var tenantId = Guid.NewGuid();
        var orders = new RecordingOrders();
        var controller = CreateController(new FixedTenant(new ResolvedTenantDto(tenantId, "Sushi M", "sushi-m", "sushi-m.app.wasla.local")), orders);

        var modes = new Wasla.UnitTests.Web.TenantWebFakes.FakeTenantModes();
        var result = await controller.LiveData(operationalModes: modes, platformConnections: new FakePlatformConnections(), yemeksepetiIntake: new FakeYemeksepetiOrderIntake(), printStatus: new FakeLiveScreenPrintStatus(), refunds: new FakeOrderRefunds(), ownChannel: new OwnChannel.NoOwnChannel(), ownPublishing: new OwnChannel.NoOwnChannelPublishing(), CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var snapshot = Assert.IsType<LiveScreenSnapshotResult>(ok.Value);
        Assert.Same(orders.Snapshot.Orders, snapshot.Orders);
        Assert.NotNull(snapshot.Automation);
        Assert.Equal(tenantId, orders.RequestedTenantId);
        Assert.Equal([tenantId], modes.ReadTenants);

        var missingTenant = CreateController(new FixedTenant(null), orders);
        Assert.IsType<NotFoundResult>(await missingTenant.LiveData(operationalModes: modes, platformConnections: new FakePlatformConnections(), yemeksepetiIntake: new FakeYemeksepetiOrderIntake(), printStatus: new FakeLiveScreenPrintStatus(), refunds: new FakeOrderRefunds(), ownChannel: new OwnChannel.NoOwnChannel(), ownPublishing: new OwnChannel.NoOwnChannelPublishing(), CancellationToken.None));

        orders.Failure = new InvalidOperationException("database unavailable");
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.LiveData(operationalModes: modes, platformConnections: new FakePlatformConnections(), yemeksepetiIntake: new FakeYemeksepetiOrderIntake(), printStatus: new FakeLiveScreenPrintStatus(), refunds: new FakeOrderRefunds(), ownChannel: new OwnChannel.NoOwnChannel(), ownPublishing: new OwnChannel.NoOwnChannelPublishing(), CancellationToken.None));
        Assert.Equal([tenantId], modes.ReadTenants);
    }

    [Fact]
    public void LiveData_DeclaresLiveScreenAuthorizationAndNoStore()
    {
        // This inspects attributes only. It does not execute the authorization middleware.
        // Role mapping for CanViewLiveScreen is covered by TenantRolesAuthorizationTests.
        var method = typeof(OrdersController).GetMethod(nameof(OrdersController.LiveData));
        Assert.NotNull(method);

        var authorize = method!.GetCustomAttribute<AuthorizeAttribute>();
        Assert.Equal(TenantPolicies.CanViewLiveScreen, authorize?.Policy);

        var route = typeof(OrdersController).GetCustomAttribute<RouteAttribute>();
        var get = method.GetCustomAttribute<HttpGetAttribute>();
        Assert.Equal("orders", route?.Template);
        Assert.Equal("live-data", get?.Template);

        var cache = method.GetCustomAttribute<ResponseCacheAttribute>();
        Assert.NotNull(cache);
        Assert.True(cache!.NoStore);
        Assert.Equal(ResponseCacheLocation.None, cache.Location);

        Assert.DoesNotContain(
            method.GetParameters(),
            parameter => parameter.Name?.Contains("tenant", StringComparison.OrdinalIgnoreCase) == true);
    }

    public void Dispose() => _databases.Dispose();

    private Task<LiveScreenSnapshotResult> ReadAsync(Guid tenantId)
    {
        var reader = new OrderReadService(_databases, _clock, NullLogger<OrderReadService>.Instance);
        return reader.GetLiveScreenSnapshotAsync(tenantId, CancellationToken.None);
    }

    private async Task<Guid> SeedAsync(
        Guid tenantId,
        OrderStatus status,
        DateTime receivedAt,
        DateTime? deliveredAt = null,
        string code = "TY-1",
        Guid? id = null,
        string phone = "+905550000000",
        string address = "Test Address",
        string rawPayload = "{}",
        string? customerNote = null,
        IReadOnlyList<ItemSeed>? items = null,
        string? directions = null,
        string? callCode = null,
        OrderFulfillmentMode? fulfillmentMode = null,
        FoodPlatform platform = FoodPlatform.TrendyolYemek)
    {
        var orderId = id ?? Guid.NewGuid();
        await using var db = await _databases.CreateAsync(tenantId, CancellationToken.None);
        db.Orders.Add(new Order
        {
            Id = orderId,
            Platform = platform,
            ExternalOrderId = code,
            ExternalOrderCode = code,
            IdempotencyKey = $"{code}:{tenantId:N}",
            InternalStatus = status,
            FulfillmentMode = fulfillmentMode,
            PlatformStatus = "Created",
            CustomerName = "Test Customer",
            CustomerPhone = phone,
            CustomerAddress = address,
            CustomerNote = customerNote,
            CustomerAddressDirections = directions,
            CustomerCallCode = callCode,
            TotalAmount = 100m,
            PaymentMethod = PaymentMethod.CreditCard,
            PaymentStatus = PaymentStatus.Paid,
            CreatedAtPlatform = receivedAt,
            ReceivedAt = receivedAt,
            DeliveredAt = deliveredAt,
            RawPayloadJson = rawPayload,
            CreatedAt = NowUtc,
            UpdatedAt = NowUtc,
            Items = (items ?? [new ItemSeed(Guid.NewGuid(), "Lahmacun", 1, null)])
                .Select(item => new OrderItem
                {
                    Id = item.Id,
                    ProductName = item.ProductName,
                    Quantity = item.Quantity,
                    UnitPrice = 100m,
                    TotalPrice = 100m,
                    Notes = item.Notes,
                    CreatedAt = NowUtc,
                    UpdatedAt = NowUtc
                })
                .ToList()
        });
        await db.SaveChangesAsync();
        return orderId;
    }

    private async Task<string> CaptureAsync(Guid tenantId)
    {
        await using var db = await _databases.CreateAsync(tenantId, CancellationToken.None);
        var rows = await db.Orders.AsNoTracking()
            .OrderBy(order => order.Id)
            .Select(order => new { order.Id, order.InternalStatus, order.UpdatedAt, order.DeliveredAt })
            .ToListAsync();
        return JsonSerializer.Serialize(rows);
    }

    private static OrdersController CreateController(ICurrentTenantService tenant, IOrderReadService orders) =>
        new(
            tenant,
            orders,
            actions: null!,
            orderSettings: null!,
            receiptCreation: null!,
            manualPrint: null!,
            receiptTemplateSettings: null!,
            authorization: null!,
            orderSettingsValidator: null!,
            logger: null!,
            localizer: null!);

    private sealed record ItemSeed(Guid Id, string ProductName, int Quantity, string? Notes);

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _utcNow;

        public FixedTimeProvider(DateTimeOffset utcNow) => _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }

    private sealed class FixedTenant : ICurrentTenantService
    {
        public FixedTenant(ResolvedTenantDto? tenant) => CurrentTenant = tenant;

        public ResolvedTenantDto? CurrentTenant { get; }
    }

    private sealed class RecordingOrders : IOrderReadService
    {
        public Guid? RequestedTenantId { get; private set; }
        public Exception? Failure { get; set; }
        public LiveScreenSnapshotResult Snapshot { get; } = new(NowUtc, [], 0, 0);

        public Task<LiveScreenSnapshotResult> GetLiveScreenSnapshotAsync(Guid tenantId, CancellationToken ct)
        {
            RequestedTenantId = tenantId;
            if (Failure is not null)
                throw Failure;

            return Task.FromResult(Snapshot);
        }

        public Task<OrderListResult> GetListAsync(
            Guid tenantId,
            FoodPlatform? platform,
            OrderStatus? status,
            DateTime? startDateUtc,
            DateTime? endDateUtc,
            string? sortBy,
            string? sortDirection,
            int page,
            int pageSize,
            string? search,
            CancellationToken ct,
            bool includeLineItems = false,
            bool searchCustomerFields = true) =>
            throw new NotSupportedException();

        public Task<IReadOnlyDictionary<OrderStatus, int>> GetStatusCountsAsync(Guid tenantId, FoodPlatform? platform,
            DateTime? startDateUtc, DateTime? endDateUtc, string? search, CancellationToken ct, bool searchCustomerFields = true) =>
            throw new NotSupportedException();

        public Task<OrderDetailResult?> GetByIdAsync(Guid tenantId, Guid id, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class TenantSqlite : ITenantDbContextFactory, IDisposable
    {
        private readonly Dictionary<Guid, SqliteConnection> _connections = new();

        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct)
        {
            if (!_connections.TryGetValue(tenantId, out var connection))
            {
                connection = new SqliteConnection("Data Source=:memory:");
                connection.Open();
                _connections.Add(tenantId, connection);
                using var setup = new TestTenantDbContext(Options(connection));
                setup.Database.EnsureCreated();
            }

            return Task.FromResult<TenantDbContext>(new TestTenantDbContext(Options(connection)));
        }

        public void Dispose()
        {
            foreach (var connection in _connections.Values)
                connection.Dispose();
        }

        private static DbContextOptions<TenantDbContext> Options(SqliteConnection connection) =>
            new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(connection).Options;
    }

    private sealed class TestTenantDbContext : TenantDbContext
    {
        public TestTenantDbContext(DbContextOptions<TenantDbContext> options) : base(options)
        {
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            // Its key is no "Id" convention, and every new order takes a number from it (WAS-358).
            modelBuilder.ApplyConfiguration(new Wasla.Infrastructure.Persistence.Tenant.Configurations.OrderNumberCounterConfiguration());
            modelBuilder.ApplyConfiguration(new Wasla.Infrastructure.Persistence.Tenant.Configurations.OrderPreviousPackageConfiguration());
            modelBuilder.Entity<Order>(builder =>
            {
                builder.ToTable("Orders");
                builder.HasKey(x => x.Id);
                builder.HasIndex(x => x.IdempotencyKey).IsUnique();
                builder.Property(x => x.OrderedAt).HasComputedColumnSql(Wasla.Infrastructure.Persistence.Tenant.Configurations.OrderConfiguration.OrderedAtSql, stored: true);
                builder.HasMany(x => x.Items).WithOne(x => x.Order).HasForeignKey(x => x.OrderId);
            });

            modelBuilder.Entity<OrderItem>(builder =>
            {
                builder.ToTable("OrderItems");
                builder.HasKey(x => x.Id);
            });
        }
    }
}
