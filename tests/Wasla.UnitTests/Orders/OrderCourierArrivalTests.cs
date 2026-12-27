using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// Which orders show the platform courier's expected arrival and until when (WAS-357), as a rule and in the reads of the
/// order details and the Live Screen's snapshot, on the server's clock. The tenant model on SQLite.
/// </summary>
public sealed class OrderCourierArrivalTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 27, 16, 16, 0, DateTimeKind.Utc);
    private readonly RecordingTenantDbFactory _db = new();
    private readonly Guid _tenantId = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public OrderCourierArrivalTests() => _db.CreateTenantDatabase(_tenantId);

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData(OrderFulfillmentMode.PlatformCourier, OrderStatus.Preparing, true)]
    [InlineData(OrderFulfillmentMode.PlatformCourier, OrderStatus.ReadyForPickup, true)]
    [InlineData(OrderFulfillmentMode.PlatformCourier, OrderStatus.New, false)]
    [InlineData(OrderFulfillmentMode.PlatformCourier, OrderStatus.OnTheWay, false)]
    [InlineData(OrderFulfillmentMode.PlatformCourier, OrderStatus.Delivered, false)]
    [InlineData(OrderFulfillmentMode.PlatformCourier, OrderStatus.Cancelled, false)]
    [InlineData(OrderFulfillmentMode.RestaurantCourier, OrderStatus.Preparing, false)]
    [InlineData(OrderFulfillmentMode.CustomerPickup, OrderStatus.ReadyForPickup, false)]
    [InlineData(null, OrderStatus.Preparing, false)]
    public void OnlyAnOrderThePlatformsCourierCollects_WhileTheKitchenHasIt(OrderFulfillmentMode? mode, OrderStatus status, bool shown)
    {
        Assert.Equal(shown, OrderCourierArrival.For(mode, status, OrderCourierArrivalState.Estimated, Now.AddMinutes(8), Now.AddMinutes(13), Now) is not null);
        Assert.Equal(shown, OrderCourierArrival.For(mode, status, OrderCourierArrivalState.NotAssigned, null, null, Now) is not null);
    }

    /// <summary>Minutes are rounded up and end at the earliest time; the latest time ends the estimate.</summary>
    [Theory]
    [InlineData(480, 780, 8)]
    [InlineData(421, 780, 8)]
    [InlineData(420, 780, 7)]
    [InlineData(1, 300, 1)]
    [InlineData(0, 300, 0)]
    [InlineData(-299, 1, 0)]
    [InlineData(-300, 0, null)]
    [InlineData(-900, -600, null)]
    public void TheMinutesRunToTheEarliestTime_AndNothingIsLeftAfterTheLatest(int fromSeconds, int toSeconds, int? minutes)
    {
        var arrival = Estimate(Now.AddSeconds(fromSeconds), Now.AddSeconds(toSeconds));

        Assert.Equal(minutes, arrival?.MinutesLeft(Now));
        if (arrival is not null)
            Assert.Equal((DateTimeKind.Utc, DateTimeKind.Utc), (arrival.EarliestAtUtc!.Value.Kind, arrival.LatestAtUtc!.Value.Kind));
    }

    [Fact]
    public void AnUnknownOrIncompleteEstimate_ShowsNothing()
    {
        Assert.Null(OrderCourierArrival.For(OrderFulfillmentMode.PlatformCourier, OrderStatus.Preparing, null, Now, Now.AddMinutes(5), Now));
        Assert.Null(OrderCourierArrival.For(OrderFulfillmentMode.PlatformCourier, OrderStatus.Preparing, (OrderCourierArrivalState)9, Now, Now.AddMinutes(5), Now));
        Assert.Null(Estimate(null, Now.AddMinutes(5)));
        Assert.Null(Estimate(Now.AddMinutes(5), null));
    }

    /// <summary>WAS-376: said without a time, for as long as the order is in the kitchen.</summary>
    [Theory]
    [InlineData(OrderCourierArrivalState.Nearby)]
    [InlineData(OrderCourierArrivalState.AtRestaurant)]
    [InlineData(OrderCourierArrivalState.Waiting)]
    public void ACourierThatIsNearOrThere_IsSaidUntilTheOrderLeaves(OrderCourierArrivalState state)
    {
        OrderCourierArrival? Shown(OrderStatus status) => OrderCourierArrival.For(OrderFulfillmentMode.PlatformCourier, status, state, Now, Now.AddMinutes(-1), Now);

        Assert.Equal(new OrderCourierArrival(state), Shown(OrderStatus.Preparing));
        Assert.Equal(new OrderCourierArrival(state), Shown(OrderStatus.ReadyForPickup));
        Assert.All([OrderStatus.New, OrderStatus.OnTheWay, OrderStatus.Delivered, OrderStatus.Cancelled], s => Assert.Null(Shown(s)));
    }

    /// <summary>The newest waiting notice counts, by when it happened; a notice without a time counts when it comes.</summary>
    [Fact]
    public void WaitingNotices_CountByWhenTheyHappened()
    {
        var (there, waiting) = (OrderCourierArrivalState.AtRestaurant, OrderCourierArrivalState.Waiting);
        (OrderCourierArrivalState?, DateTime?) After(OrderCourierArrivalState? state, DateTime? newest, CourierNotice notice, DateTime? at) => OrderIngestion.AfterCourierNotice(state, newest, notice, at);

        Assert.Equal((there, null), After(null, null, CourierNotice.Arrived, null));
        Assert.Equal((there, null), After(OrderCourierArrivalState.Estimated, null, CourierNotice.Arrived, null));
        Assert.Equal((waiting, Now), After(there, null, CourierNotice.WaitingStarted, Now));
        Assert.Equal((waiting, Now), After(waiting, Now, CourierNotice.WaitingEnded, Now.AddSeconds(-1)));
        Assert.Equal((there, Now.AddMinutes(1)), After(waiting, Now, CourierNotice.WaitingEnded, Now.AddMinutes(1)));
        Assert.Equal((there, Now), After(waiting, Now, CourierNotice.WaitingEnded, null));
        // The end came first: nobody has said yet that the courier is there. Its start then only says that it is.
        Assert.Equal(((OrderCourierArrivalState?)null, (DateTime?)Now), After(null, null, CourierNotice.WaitingEnded, Now));
        Assert.Equal((there, Now), After(null, Now, CourierNotice.WaitingStarted, Now.AddMinutes(-1)));
    }

    [Fact]
    public async Task TheReads_CarryIt_AndNothingForAnOrderWithoutIt()
    {
        var expected = NewOrder("expected", OrderCourierArrivalState.Estimated, Now.AddMinutes(8), Now.AddMinutes(13));
        var none = NewOrder("none", OrderCourierArrivalState.NotAssigned, null, null);
        var passed = NewOrder("passed", OrderCourierArrivalState.Estimated, Now.AddMinutes(-10), Now.AddMinutes(-5));
        var silent = NewOrder("silent", null, null, null);
        await using (var db = await _db.CreateAsync(_tenantId, Ct))
        {
            db.Orders.AddRange(expected, none, passed, silent);
            await db.SaveChangesAsync(Ct);
        }

        var reader = new OrderReadService(_db, new FixedClock(), NullLogger<OrderReadService>.Instance);

        Assert.Equal(new OrderCourierArrival(OrderCourierArrivalState.Estimated, Now.AddMinutes(8), Now.AddMinutes(13)), (await reader.GetByIdAsync(_tenantId, expected.Id, Ct))!.CourierArrival);
        Assert.Equal(new OrderCourierArrival(OrderCourierArrivalState.NotAssigned), (await reader.GetByIdAsync(_tenantId, none.Id, Ct))!.CourierArrival);
        Assert.Null((await reader.GetByIdAsync(_tenantId, passed.Id, Ct))!.CourierArrival);
        Assert.Null((await reader.GetByIdAsync(_tenantId, silent.Id, Ct))!.CourierArrival);

        var snapshot = await reader.GetLiveScreenSnapshotAsync(_tenantId, Ct);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var arrivals = json.RootElement.GetProperty("orders").EnumerateArray().ToDictionary(o => o.GetProperty("id").GetGuid(), o => o.GetProperty("courierArrival"));
        Assert.Equal("""{"state":"Estimated","earliestAtUtc":"2026-12-27T16:24:00Z","latestAtUtc":"2026-12-27T16:29:00Z"}""", arrivals[expected.Id].GetRawText());
        Assert.Equal("""{"state":"NotAssigned","earliestAtUtc":null,"latestAtUtc":null}""", arrivals[none.Id].GetRawText());
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (arrivals[passed.Id].ValueKind, arrivals[silent.Id].ValueKind));
    }

    private static OrderCourierArrival? Estimate(DateTime? earliest, DateTime? latest) => OrderCourierArrival.For(
        OrderFulfillmentMode.PlatformCourier, OrderStatus.Preparing, OrderCourierArrivalState.Estimated,
        earliest is null ? null : DateTime.SpecifyKind(earliest.Value, DateTimeKind.Unspecified),
        latest is null ? null : DateTime.SpecifyKind(latest.Value, DateTimeKind.Unspecified), Now);

    private static Order NewOrder(string id, OrderCourierArrivalState? state, DateTime? earliest, DateTime? latest) => new()
    {
        Id = Guid.NewGuid(),
        Platform = FoodPlatform.TrendyolYemek,
        ExternalOrderId = id,
        ExternalOrderCode = "9876543210",
        IdempotencyKey = "TrendyolYemek:" + id,
        InternalStatus = OrderStatus.Preparing,
        PlatformStatus = "Picking",
        FulfillmentMode = OrderFulfillmentMode.PlatformCourier,
        CourierArrivalState = state,
        CourierArrivalEarliestAt = earliest,
        CourierArrivalLatestAt = latest,
        CustomerName = "Örnek Müşteri",
        CustomerPhone = string.Empty,
        CustomerAddress = string.Empty,
        TotalAmount = 100m,
        CreatedAtPlatform = Now.AddMinutes(-9),
        ReceivedAt = Now.AddMinutes(-9),
        RawPayloadJson = "{}",
        Items = [new OrderItem { Id = Guid.NewGuid(), ProductName = "Pide", Quantity = 1, UnitPrice = 100m, TotalPrice = 100m }]
    };

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(Now);
    }
}
