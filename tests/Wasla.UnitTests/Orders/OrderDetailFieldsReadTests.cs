using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// The pre-order flag, the requested time, the door code, the discount and VAT rows and the items' wishes in the reads of the Orders
/// list, the order details and the Live Screen; an order without them reads as before. The tenant model on SQLite.
/// </summary>
public sealed class OrderDetailFieldsReadTests : IDisposable
{
    private static readonly DateTime Placed = new(2026, 12, 26, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Wanted = new(2026, 12, 27, 16, 30, 0, DateTimeKind.Utc);

    private readonly RecordingTenantDbFactory _db = new();
    private readonly Guid _tenantId = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public OrderDetailFieldsReadTests() => _db.CreateTenantDatabase(_tenantId);

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task EveryRead_CarriesTheFields_AndAnOrderWithoutThemReadsAsBefore()
    {
        var full = NewOrder("full");
        full.ShortOrderCode = "417";
        full.FulfillmentMode = OrderFulfillmentMode.RestaurantCourier;
        full.IsPreOrder = true;
        full.ExpectedDeliveryAt = Wanted;
        full.CustomerDoorCode = "1907#";
        full.VatAmount = 10m;
        full.Items[0].UnavailabilityHandling = OrderItemUnavailabilityHandling.ReduceQuantity;
        var plain = NewOrder("plain");
        await SeedAsync(full, plain);
        var wanted = new OrderRequestedTime(Wanted, OrderRequestedTimeKind.Delivery);

        var detail = (await Reader().GetByIdAsync(_tenantId, full.Id, Ct))!;
        Assert.True(detail.IsPreOrder);
        Assert.Equal(wanted, detail.RequestedTime);
        Assert.Equal(DateTimeKind.Utc, detail.RequestedTime!.AtUtc.Kind);
        Assert.Equal(("417", "1907#", 10m), (detail.ShortOrderCode, detail.CustomerDoorCode, detail.VatRowAmount));
        Assert.Equal(OrderItemUnavailabilityHandling.ReduceQuantity, detail.Items.Single().UnavailabilityHandling);

        var bare = (await Reader().GetByIdAsync(_tenantId, plain.Id, Ct))!;
        Assert.False(bare.IsPreOrder);
        Assert.Null(bare.RequestedTime);
        Assert.Null(bare.CustomerDoorCode);
        Assert.Null(bare.VatRowAmount);
        Assert.Null(bare.DiscountRowAmount);
        Assert.Null(bare.Items.Single().UnavailabilityHandling);

        foreach (var includeLineItems in new[] { true, false })
        {
            var rows = (await Reader().GetListAsync(_tenantId, null, null, null, null, null, null, 1, 25, null, Ct, includeLineItems)).Items;
            Assert.Equal((true, wanted), rows.Where(r => r.Id == full.Id).Select(r => (r.IsPreOrder, r.RequestedTime)).Single());
            Assert.Equal((false, null), rows.Where(r => r.Id == plain.Id).Select(r => (r.IsPreOrder, r.RequestedTime)).Single());
        }

        // The Yemeksepeti short code finds its order, and only that one.
        var found = (await Reader().GetListAsync(_tenantId, null, null, null, null, null, null, 1, 25, "417", Ct)).Items;
        Assert.Equal((full.Id, "417"), found.Select(r => (r.Id, r.ShortOrderCode)).Single());

        var snapshot = await Reader().GetLiveScreenSnapshotAsync(_tenantId, Ct);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var orders = json.RootElement.GetProperty("orders").EnumerateArray().ToDictionary(o => o.GetProperty("id").GetGuid());
        Assert.True(orders[full.Id].GetProperty("isPreOrder").GetBoolean());
        Assert.Equal("2026-12-27T16:30:00Z", orders[full.Id].GetProperty("requestedTime").GetProperty("atUtc").GetString());
        Assert.Equal("Delivery", orders[full.Id].GetProperty("requestedTime").GetProperty("kind").GetString());
        Assert.Equal("1907#", orders[full.Id].GetProperty("customerDoorCode").GetString());
        Assert.False(orders[plain.Id].GetProperty("isPreOrder").GetBoolean());
        Assert.Equal(JsonValueKind.Null, orders[plain.Id].GetProperty("requestedTime").ValueKind);
        Assert.Equal(JsonValueKind.Null, orders[plain.Id].GetProperty("customerDoorCode").ValueKind);
    }

    /// <summary>100 for the line, 20 off and 8 VAT are 88; a discount that does not explain the total has no row.</summary>
    [Theory]
    [InlineData(88.0, 20.0, 8.0)]
    [InlineData(80.0, 20.0, null)]
    [InlineData(108.0, null, 8.0)]
    [InlineData(70.0, null, null)]
    public async Task ADiscountedOrder_HasTheRowsThatExplainItsTotal(double total, double? discountRow, double? vatRow)
    {
        var order = NewOrder("discounted");
        order.TotalAmount = (decimal)total;
        order.DiscountAmount = 20m;
        order.VatAmount = 8m;
        await SeedAsync(order);

        var detail = (await Reader().GetByIdAsync(_tenantId, order.Id, Ct))!;

        Assert.Equal(((decimal?)discountRow, (decimal?)vatRow, (decimal)total), (detail.DiscountRowAmount, detail.VatRowAmount, detail.TotalAmount));
    }

    /// <summary>
    /// A stored Yemeksepeti order with a paid extra gets its rows when it is read; nothing has to be written again. The
    /// amount beside the product stays the platform's, without the extra.
    /// </summary>
    [Fact]
    public async Task AStoredYemeksepetiOrderWithAPaidExtra_HasItsRows()
    {
        var order = NewOrder("extra");
        order.Items[0].Options = [new OrderItemOption { Id = Guid.NewGuid(), Name = "Ekstra peynir", Price = 30m }];
        order.TotalAmount = 121m;
        order.DiscountAmount = 20m;
        order.VatAmount = 11m;
        await SeedAsync(order);

        var detail = (await Reader().GetByIdAsync(_tenantId, order.Id, Ct))!;

        Assert.Equal((20m, 11m, 121m), (detail.DiscountRowAmount, detail.VatRowAmount, detail.TotalAmount));
        var item = Assert.Single(detail.Items);
        Assert.Equal((100m, 30m), (item.TotalPrice, Assert.Single(item.Options).Price));
    }

    /// <summary>
    /// Whether the total contains the delivery fee follows from the amounts, on both platforms (WAS-355). The amounts
    /// themselves are the platform's.
    /// </summary>
    [Theory]
    [InlineData(FoodPlatform.TrendyolYemek, 115.0, false)]
    [InlineData(FoodPlatform.TrendyolYemek, 100.0, true)]
    [InlineData(FoodPlatform.Yemeksepeti, 115.0, false)]
    public async Task ADeliveryFee_SaysWhetherTheTotalContainsIt(FoodPlatform platform, double total, bool outside)
    {
        var order = NewOrder("fee");
        order.Platform = platform;
        order.TotalAmount = (decimal)total;
        order.DeliveryFee = 15m;
        await SeedAsync(order);

        var detail = (await Reader().GetByIdAsync(_tenantId, order.Id, Ct))!;

        Assert.Equal((15m, outside, (decimal)total), (detail.DeliveryFee, detail.DeliveryFeeOutsideTotal, detail.TotalAmount));
    }

    /// <summary>A pickup keeps its one time in PickupAt (WAS-320): the marker reads it there, whatever else is stored.</summary>
    [Fact]
    public async Task APickupPreOrder_ShowsItsPickupTime()
    {
        var pickup = NewOrder("pickup");
        pickup.FulfillmentMode = OrderFulfillmentMode.CustomerPickup;
        pickup.IsPreOrder = true;
        pickup.PickupAt = Wanted;
        pickup.ExpectedDeliveryAt = Wanted.AddHours(1);
        await SeedAsync(pickup);

        var detail = (await Reader().GetByIdAsync(_tenantId, pickup.Id, Ct))!;

        Assert.Equal(new OrderRequestedTime(Wanted, OrderRequestedTimeKind.CustomerPickup), detail.RequestedTime);
    }

    private OrderReadService Reader() => new(_db, new FixedClock(), NullLogger<OrderReadService>.Instance);

    private async Task SeedAsync(params Order[] orders)
    {
        await using var db = await _db.CreateAsync(_tenantId, Ct);
        db.Orders.AddRange(orders);
        await db.SaveChangesAsync(Ct);
    }

    private static Order NewOrder(string id) => new()
    {
        Id = Guid.NewGuid(),
        Platform = FoodPlatform.Yemeksepeti,
        ExternalOrderId = id,
        ExternalOrderCode = "ys-" + id,
        IdempotencyKey = "Yemeksepeti:" + id,
        InternalStatus = OrderStatus.New,
        PlatformStatus = "RECEIVED",
        CustomerName = "Örnek Müşteri",
        CustomerPhone = "5550000000",
        CustomerAddress = "Örnek Cd. 5",
        TotalAmount = 110m,
        CreatedAtPlatform = Placed,
        ReceivedAt = Placed,
        RawPayloadJson = "{}",
        CreatedAt = Placed,
        UpdatedAt = Placed,
        Items = [new OrderItem { Id = Guid.NewGuid(), ProductName = "Pide", Quantity = 1, UnitPrice = 100m, TotalPrice = 100m }]
    };

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(Placed.AddHours(1));
    }
}
