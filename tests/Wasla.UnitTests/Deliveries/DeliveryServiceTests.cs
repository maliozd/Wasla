using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.DependencyInjection;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Setup;

namespace Wasla.UnitTests.Deliveries;

/// <summary>
/// WAS-373: the rules of orders the restaurant's own couriers carry, on SQLite with the production model. The races run on
/// SQL Server in <see cref="DeliveryConcurrencySqlServerTests"/>.
/// </summary>
public sealed class DeliveryServiceTests : IDisposable
{
    private readonly OperationalModeTestDatabases _databases = new();
    private readonly DeliveryTestKit _kit;

    public DeliveryServiceTests() => _kit = new DeliveryTestKit(_databases);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _databases.Dispose();

    // ---- Giving, leaving and delivering ---------------------------------------------------------------------------

    /// <summary>Trendyol GO hears about the departure and the delivery once each; giving the order tells nobody.</summary>
    [Fact]
    public async Task ATrendyolGoOrder_IsGiven_Leaves_AndIsDelivered()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync();

        var deliveryId = await _kit.AssignAsync(courier, orderId);
        var given = await _kit.ReadOrderAsync(orderId);
        Assert.Equal((OrderStatus.ReadyForPickup, 2L, null), (given.InternalStatus, given.ChangeVersion, given.OnTheWayAt));
        Assert.Empty(_kit.TrendyolGo.CallsFor(orderId));
        Assert.Empty(await _kit.TripsAsync(courier));

        Assert.Equal(DeliveryOutcome.Done, await _kit.LeaveAsync(courier, deliveryId));
        var left = await _kit.ReadOrderAsync(orderId);
        Assert.Equal((OrderStatus.OnTheWay, OrderMilestoneSource.OperatorAction), (left.InternalStatus, left.OnTheWayAtSource));
        var onTheWay = await _kit.ReadDeliveryAsync(deliveryId);
        Assert.Equal((DeliveryStatus.OnTheWay, left.OnTheWayAt), (onTheWay.Status, onTheWay.DepartedAt));
        var trip = Assert.Single(await _kit.TripsAsync(courier));
        Assert.Equal((trip.Id, null), (onTheWay.TripId!.Value, trip.EndedAt));

        Assert.Equal(DeliveryOutcome.Done, await CompleteAsync(courier, deliveryId, DeliveryRecipient.LeftAtDoor));
        var delivered = await _kit.ReadDeliveryAsync(deliveryId);
        Assert.Equal((DeliveryStatus.Delivered, DeliveryRecipient.LeftAtDoor), (delivered.Status, delivered.Recipient));
        Assert.NotNull(delivered.DeliveredAt);
        var order = await _kit.ReadOrderAsync(orderId);
        Assert.Equal((OrderStatus.Delivered, OrderMilestoneSource.OperatorAction), (order.InternalStatus, order.DeliveredAtSource));
        Assert.NotNull(Assert.Single(await _kit.TripsAsync(courier)).EndedAt);

        Assert.Equal(["left", "delivered"], _kit.TrendyolGo.CallsFor(orderId));
        Assert.Equal(["Assigned by Restaurant user", "Departed by Courier courier", "Delivered by Courier courier"], await _kit.HistoryAsync(deliveryId));
        Assert.Equal(Enumerable.Range(2, (int)order.ChangeVersion - 1).Select(v => (long)v), _kit.Notifier.VersionsFor(orderId));
    }

    /// <summary>Yemeksepeti has no delivered report, so only the departure is sent.</summary>
    [Fact]
    public async Task AYemeksepetiOrder_IsCompletedInWaslaAlone()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync(FoodPlatform.Yemeksepeti);
        var deliveryId = await _kit.AssignAsync(courier, orderId);
        await _kit.LeaveAsync(courier, deliveryId);

        Assert.Equal(DeliveryOutcome.Done, await CompleteAsync(courier, deliveryId));

        Assert.Equal(OrderStatus.Delivered, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(["left"], _kit.Yemeksepeti.CallsFor(orderId));
    }

    /// <summary>An order of the restaurant's own channel (WAS-420) tells nobody, and its record still names the courier.</summary>
    [Fact]
    public async Task AnOwnChannelOrder_TellsNoPlatform_AndRecordsTheCourier()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync(FoodPlatform.OwnChannel);
        var deliveryId = await _kit.AssignAsync(courier, orderId);
        await _kit.LeaveAsync(courier, deliveryId);

        Assert.Equal(DeliveryOutcome.Done, await CompleteAsync(courier, deliveryId));

        Assert.Equal(OrderStatus.Delivered, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(["Assigned by Restaurant user", "Departed by Courier courier", "Delivered by Courier courier"], await _kit.HistoryAsync(deliveryId));
        Assert.Empty(_kit.Yemeksepeti.CallsFor(orderId));
    }

    /// <summary>Only the marked packages go. The trip ends with its last package.</summary>
    [Fact]
    public async Task PackagesTheCourierDidNotMark_StayAtTheRestaurant()
    {
        var courier = await _kit.CourierAsync();
        var orders = new[] { await _kit.OrderAsync(), await _kit.OrderAsync(FoodPlatform.Yemeksepeti), await _kit.OrderAsync() };
        var given = await _kit.Deliveries().AssignAsync(_kit.TenantId, courier, orders, _kit.UserId, Ct);
        Assert.All(given, g => Assert.Equal(DeliveryOutcome.Done, g.Outcome));
        var deliveries = given.Select(g => g.DeliveryId!.Value).ToArray();

        var left = await _kit.Deliveries().StartTripAsync(_kit.TenantId, courier, deliveries[..2], DeliveryActor.Courier(courier), Ct);

        Assert.Equal([new(deliveries[0], DeliveryOutcome.Done), new(deliveries[1], DeliveryOutcome.Done)], left);
        Assert.Equal(DeliveryStatus.Assigned, (await _kit.ReadDeliveryAsync(deliveries[2])).Status);
        Assert.Equal(OrderStatus.ReadyForPickup, (await _kit.ReadOrderAsync(orders[2])).InternalStatus);
        Assert.Empty(_kit.TrendyolGo.CallsFor(orders[2]));

        await CompleteAsync(courier, deliveries[0]);
        Assert.Null(Assert.Single(await _kit.TripsAsync(courier)).EndedAt);
        await CompleteAsync(courier, deliveries[1]);
        Assert.NotNull(Assert.Single(await _kit.TripsAsync(courier)).EndedAt);

        // The third package goes with a new trip.
        await _kit.LeaveAsync(courier, deliveries[2]);
        Assert.Equal(2, (await _kit.TripsAsync(courier)).Count);
    }

    [Theory]
    [InlineData(OrderStatus.New, OrderFulfillmentMode.RestaurantCourier, DeliveryOutcome.OrderNotReady)]
    [InlineData(OrderStatus.Preparing, OrderFulfillmentMode.RestaurantCourier, DeliveryOutcome.OrderNotReady)]
    [InlineData(OrderStatus.OnTheWay, OrderFulfillmentMode.RestaurantCourier, DeliveryOutcome.OrderNotReady)]
    [InlineData(OrderStatus.Delivered, OrderFulfillmentMode.RestaurantCourier, DeliveryOutcome.OrderNotReady)]
    [InlineData(OrderStatus.Cancelled, OrderFulfillmentMode.RestaurantCourier, DeliveryOutcome.OrderNotReady)]
    [InlineData(OrderStatus.Failed, OrderFulfillmentMode.RestaurantCourier, DeliveryOutcome.OrderNotReady)]
    [InlineData(OrderStatus.ReadyForPickup, OrderFulfillmentMode.PlatformCourier, DeliveryOutcome.NotDeliveredByRestaurant)]
    [InlineData(OrderStatus.ReadyForPickup, OrderFulfillmentMode.CustomerPickup, DeliveryOutcome.NotDeliveredByRestaurant)]
    [InlineData(OrderStatus.ReadyForPickup, null, DeliveryOutcome.NotDeliveredByRestaurant)]
    public async Task OnlyAReadyOrderOfTheRestaurantsOwnCourier_CanBeGiven(OrderStatus status, OrderFulfillmentMode? mode, DeliveryOutcome expected)
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync(status: status, mode: mode);

        Assert.Equal([new OrderAssignment(orderId, expected)], await _kit.Deliveries().AssignAsync(_kit.TenantId, courier, [orderId], _kit.UserId, Ct));

        await AssertUntouchedAsync(orderId, status);
    }

    /// <summary>Each order is decided on its own: the one somebody else gave away does not stop the other.</summary>
    [Fact]
    public async Task AnOrderAlreadyWithACourier_IsRefused_AndTheOthersAreGiven()
    {
        var (emre, kaan) = (await _kit.CourierAsync("Emre Örnek"), await _kit.CourierAsync("Kaan Örnek"));
        var (taken, free, unknown) = (await _kit.OrderAsync(), await _kit.OrderAsync(), Guid.NewGuid());
        var first = await _kit.AssignAsync(emre, taken);

        var results = await _kit.Deliveries().AssignAsync(_kit.TenantId, kaan, [taken, free, unknown], _kit.UserId, Ct);

        Assert.Equal([DeliveryOutcome.AlreadyWithCourier, DeliveryOutcome.Done, DeliveryOutcome.NotFound], results.Select(r => r.Outcome));
        Assert.Equal((emre, DeliveryStatus.Assigned), ((await _kit.ReadDeliveryAsync(first)).CourierId, (await _kit.ReadDeliveryAsync(first)).Status));
        Assert.Equal(2, (await _kit.ReadOrderAsync(taken)).ChangeVersion);
    }

    [Fact]
    public async Task ARemovedOrUnknownCourier_GetsNoPackage()
    {
        var orderId = await _kit.OrderAsync();

        foreach (var courier in new[] { await _kit.CourierAsync(removed: true), Guid.NewGuid() })
        {
            var result = Assert.Single(await _kit.Deliveries().AssignAsync(_kit.TenantId, courier, [orderId], _kit.UserId, Ct));
            Assert.Equal(DeliveryOutcome.CourierNotFound, result.Outcome);
        }

        await AssertUntouchedAsync(orderId, OrderStatus.ReadyForPickup);
    }

    // ---- Taking back and refusing ----------------------------------------------------------------------------------

    [Fact]
    public async Task AnAssignmentTakenBackOrRefused_FreesTheOrder_AndBothStayInItsHistory()
    {
        var (emre, kaan) = (await _kit.CourierAsync("Emre Örnek"), await _kit.CourierAsync("Kaan Örnek"));
        var orderId = await _kit.OrderAsync();

        var first = await _kit.AssignAsync(emre, orderId);
        Assert.Equal(DeliveryOutcome.Done, await _kit.Deliveries().WithdrawAsync(_kit.TenantId, first, _kit.UserId, Ct));
        var second = await _kit.AssignAsync(kaan, orderId);
        Assert.Equal(DeliveryOutcome.Done, await _kit.Deliveries().RefuseAsync(_kit.TenantId, second, kaan, DeliveryRefusalReason.VehicleProblem, Ct));
        var third = await _kit.AssignAsync(emre, orderId);

        var refused = await _kit.ReadDeliveryAsync(second);
        Assert.Equal((DeliveryStatus.Refused, DeliveryRefusalReason.VehicleProblem, 2), (refused.Status, refused.RefusalReason, refused.Attempt));
        Assert.Equal(DeliveryStatus.Withdrawn, (await _kit.ReadDeliveryAsync(first)).Status);
        Assert.Equal((DeliveryStatus.Assigned, 3), ((await _kit.ReadDeliveryAsync(third)).Status, (await _kit.ReadDeliveryAsync(third)).Attempt));
        Assert.Equal(["Assigned by Restaurant user", "Withdrawn by Restaurant user"], await _kit.HistoryAsync(first));
        Assert.Equal(["Assigned by Restaurant user", "Refused by Courier courier"], await _kit.HistoryAsync(second));
        Assert.Equal(OrderStatus.ReadyForPickup, (await _kit.ReadOrderAsync(orderId)).InternalStatus);

        // Neither is repeated, and a package that is out is neither taken back nor refused.
        Assert.Equal(DeliveryOutcome.InvalidStatus, await _kit.Deliveries().WithdrawAsync(_kit.TenantId, first, _kit.UserId, Ct));
        await _kit.LeaveAsync(emre, third);
        Assert.Equal(DeliveryOutcome.InvalidStatus, await _kit.Deliveries().WithdrawAsync(_kit.TenantId, third, _kit.UserId, Ct));
        Assert.Equal(DeliveryOutcome.InvalidStatus, await _kit.Deliveries().RefuseAsync(_kit.TenantId, third, emre, DeliveryRefusalReason.NotAvailableNow, Ct));
        Assert.Equal(DeliveryStatus.OnTheWay, (await _kit.ReadDeliveryAsync(third)).Status);
    }

    /// <summary>A courier sees only their own deliveries, and a removed courier none.</summary>
    [Fact]
    public async Task ACourier_CannotTouchAnotherCouriersDelivery()
    {
        var (emre, kaan) = (await _kit.CourierAsync("Emre Örnek"), await _kit.CourierAsync("Kaan Örnek"));
        var orderId = await _kit.OrderAsync();
        var deliveryId = await _kit.AssignAsync(emre, orderId);

        async Task AssertUnknownToAsync(Guid courier)
        {
            var actor = DeliveryActor.Courier(courier);
            Assert.Equal(DeliveryOutcome.NotFound, await _kit.Deliveries().RefuseAsync(_kit.TenantId, deliveryId, courier, DeliveryRefusalReason.NotAvailableNow, Ct));
            Assert.Equal(DeliveryOutcome.NotFound, await _kit.LeaveAsync(courier, deliveryId));
            Assert.Equal(DeliveryOutcome.NotFound, Assert.Single(await _kit.Deliveries().StartTripAsync(_kit.TenantId, emre, [deliveryId], actor, Ct)).Outcome);
            Assert.Equal(DeliveryOutcome.NotFound, await _kit.Deliveries().CompleteAsync(_kit.TenantId, deliveryId, null, actor, Ct));
            Assert.Equal(DeliveryOutcome.NotFound, await _kit.Deliveries().ReportUndeliveredAsync(_kit.TenantId, deliveryId, UndeliveredReason.AddressNotFound, actor, Ct));
        }

        await AssertUnknownToAsync(kaan);
        await using (var db = await _kit.OpenAsync())
            await db.Couriers.Where(c => c.Id == emre).ExecuteUpdateAsync(s => s.SetProperty(c => c.RemovedAt, DateTime.UtcNow), Ct);
        Assert.Equal(DeliveryOutcome.NotFound, await _kit.LeaveAsync(emre, deliveryId));
        Assert.Equal(DeliveryStatus.Assigned, (await _kit.ReadDeliveryAsync(deliveryId)).Status);
        Assert.Empty(_kit.TrendyolGo.CallsFor(orderId));
    }

    // ---- The platform's answer to the departure ----------------------------------------------------------------------

    /// <summary>A certain refusal: the package stays, the courier tries again or leaves it, and it can be given again.</summary>
    [Theory]
    [InlineData(FoodPlatform.TrendyolYemek)]
    [InlineData(FoodPlatform.Yemeksepeti)]
    public async Task ADepartureThePlatformRefuses_LeavesThePackageAtTheRestaurant(FoodPlatform platform)
    {
        var courier = await _kit.CourierAsync();
        var (orderId, other) = (await _kit.OrderAsync(platform), await _kit.OrderAsync(platform));
        var (deliveryId, otherDelivery) = (await _kit.AssignAsync(courier, orderId), await _kit.AssignAsync(courier, other));
        Assert.Equal(DeliveryOutcome.InvalidReason, await _kit.Deliveries().RefuseAsync(_kit.TenantId, deliveryId, courier, DeliveryRefusalReason.PlatformRefused, Ct));

        _kit.Platform(platform).FailNext(ScriptedPlatform.Refused);
        _kit.Platform(platform).FailNext(null);
        var left = await LeaveTogetherAsync();
        Assert.Equal([DeliveryOutcome.PlatformRefused, DeliveryOutcome.Done], left);
        var order = await _kit.ReadOrderAsync(orderId);
        Assert.Equal((OrderStatus.ReadyForPickup, null), (order.InternalStatus, order.ProviderCallTarget));
        var refused = await _kit.ReadDeliveryAsync(deliveryId);
        Assert.Equal((DeliveryStatus.Assigned, null), (refused.Status, refused.TripId));
        Assert.NotNull(refused.PlatformRefusedAt);

        // Tried again, it is refused again; the courier leaves it behind and somebody else gets it.
        _kit.Platform(platform).FailNext(ScriptedPlatform.Refused);
        Assert.Equal(DeliveryOutcome.PlatformRefused, await _kit.LeaveAsync(courier, deliveryId));
        Assert.Equal(DeliveryOutcome.Done, await _kit.Deliveries().RefuseAsync(_kit.TenantId, deliveryId, courier, DeliveryRefusalReason.PlatformRefused, Ct));
        Assert.Equal(
            ["Assigned by Restaurant user", "DepartureRefusedByPlatform by Platform", "DepartureRefusedByPlatform by Platform", "Refused by Courier courier"],
            await _kit.HistoryAsync(deliveryId));
        var again = await _kit.AssignAsync(await _kit.CourierAsync("Kaan Örnek"), orderId);
        Assert.Equal(DeliveryOutcome.Done, await _kit.LeaveAsync((await _kit.ReadDeliveryAsync(again)).CourierId, again));
        Assert.Equal(["left", "left", "left"], _kit.Platform(platform).CallsFor(orderId));

        async Task<List<DeliveryOutcome>> LeaveTogetherAsync() =>
            (await _kit.Deliveries().StartTripAsync(_kit.TenantId, courier, [deliveryId, otherDelivery], DeliveryActor.Courier(courier), Ct))
            .Select(p => p.Outcome).ToList();
    }

    /// <summary>
    /// No answer: the package goes, the order stays ready with its recorded call, and no later press sends the step again.
    /// The order cannot be given to anybody. When the courier delivers it, the delivery says so and the order waits for the
    /// platform.
    /// </summary>
    [Theory]
    [InlineData(FoodPlatform.TrendyolYemek)]
    [InlineData(FoodPlatform.Yemeksepeti)]
    public async Task ADepartureWithoutAnAnswer_Goes_AndIsNeverSentAgain(FoodPlatform platform)
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync(platform);
        var deliveryId = await _kit.AssignAsync(courier, orderId);
        _kit.Platform(platform).FailNext(ScriptedPlatform.NoAnswer);

        Assert.Equal(DeliveryOutcome.DoneWithoutPlatformAnswer, await _kit.LeaveAsync(courier, deliveryId));

        var order = await _kit.ReadOrderAsync(orderId);
        Assert.Equal((OrderStatus.ReadyForPickup, OrderStatus.OnTheWay), (order.InternalStatus, order.ProviderCallTarget));
        Assert.Equal(DeliveryStatus.OnTheWay, (await _kit.ReadDeliveryAsync(deliveryId)).Status);
        Assert.Null(Assert.Single(await _kit.TripsAsync(courier)).EndedAt);
        Assert.Equal([2L, 3L], _kit.Notifier.VersionsFor(orderId));

        Assert.Equal(DeliveryOutcome.DoneWithoutPlatformAnswer, await _kit.LeaveAsync(courier, deliveryId));
        Assert.Equal("Orders.ProviderStepUnconfirmed", (await _kit.Orders().MarkOnTheWayAsync(_kit.TenantId, orderId, Ct)).MessageKey);
        var given = await _kit.Deliveries().AssignAsync(_kit.TenantId, courier, [orderId], _kit.UserId, Ct);
        Assert.Equal(DeliveryOutcome.AlreadyWithCourier, Assert.Single(given).Outcome);
        Assert.Equal(3, (await _kit.ReadOrderAsync(orderId)).ChangeVersion);

        Assert.Equal(DeliveryOutcome.DoneWithoutPlatformAnswer, await CompleteAsync(courier, deliveryId));
        Assert.Equal(DeliveryStatus.Delivered, (await _kit.ReadDeliveryAsync(deliveryId)).Status);
        Assert.Equal(OrderStatus.ReadyForPickup, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(["left"], _kit.Platform(platform).CallsFor(orderId));

        // The platform confirms the departure later: only the order moves.
        await _kit.PlatformReportsAsync(orderId, OrderStatus.OnTheWay);
        Assert.Equal(OrderStatus.OnTheWay, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(DeliveryStatus.Delivered, (await _kit.ReadDeliveryAsync(deliveryId)).Status);
    }

    /// <summary>
    /// A process that stopped between the call and its result leaves the delivery assigned. The platform may have been
    /// told, so the package is not given up, and the courier's next press records the departure without a second call.
    /// </summary>
    [Fact]
    public async Task ADepartureWhoseProcessStopped_IsRecordedByTheNextPress()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync();
        var deliveryId = await _kit.AssignAsync(courier, orderId);
        await using (var db = await _kit.OpenAsync())
        {
            await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s
                .SetProperty(o => o.ProviderCallTarget, (OrderStatus?)OrderStatus.OnTheWay)
                .SetProperty(o => o.ProviderCallStartedAt, (DateTime?)DateTime.UtcNow), Ct);
        }

        Assert.Equal(DeliveryOutcome.InvalidStatus, await _kit.Deliveries().WithdrawAsync(_kit.TenantId, deliveryId, _kit.UserId, Ct));
        Assert.Equal(DeliveryOutcome.InvalidStatus, await _kit.Deliveries().RefuseAsync(_kit.TenantId, deliveryId, courier, DeliveryRefusalReason.NotAvailableNow, Ct));
        Assert.Equal(DeliveryOutcome.DoneWithoutPlatformAnswer, await _kit.LeaveAsync(courier, deliveryId));

        Assert.Equal(DeliveryStatus.OnTheWay, (await _kit.ReadDeliveryAsync(deliveryId)).Status);
        Assert.Empty(_kit.TrendyolGo.CallsFor(orderId));
    }

    /// <summary>A departure that never reached the platform for another reason leaves everything as it was.</summary>
    [Fact]
    public async Task ADepartureWithoutAConnection_IsRefused_AndIsNotThePlatformsRefusal()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync();
        var deliveryId = await _kit.AssignAsync(courier, orderId);
        await using (var db = await _kit.OpenAsync())
            await db.PlatformConnections.ExecuteDeleteAsync(Ct);

        Assert.Equal(DeliveryOutcome.OrderStepRefused, await _kit.LeaveAsync(courier, deliveryId));

        var delivery = await _kit.ReadDeliveryAsync(deliveryId);
        Assert.Equal((DeliveryStatus.Assigned, null), (delivery.Status, delivery.PlatformRefusedAt));
        Assert.Equal(DeliveryOutcome.Done, await _kit.Deliveries().WithdrawAsync(_kit.TenantId, deliveryId, _kit.UserId, Ct));
    }

    // ---- The platform's answer to the delivery -----------------------------------------------------------------------

    /// <summary>The package was handed over whatever the platform says: a certain refusal can be reported again.</summary>
    [Fact]
    public async Task ADeliveryReportThePlatformRefuses_StaysDelivered_AndCanBeSentAgain()
    {
        var (courier, orderId, deliveryId) = await OnTheWayAsync();
        _kit.TrendyolGo.FailNext(ScriptedPlatform.Refused);

        Assert.Equal(DeliveryOutcome.DoneButOrderNotCompleted, await CompleteAsync(courier, deliveryId, DeliveryRecipient.Customer));

        var delivery = await _kit.ReadDeliveryAsync(deliveryId);
        Assert.Equal((DeliveryStatus.Delivered, DeliveryRecipient.Customer), (delivery.Status, delivery.Recipient));
        Assert.Equal(OrderStatus.OnTheWay, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.NotNull(Assert.Single(await _kit.TripsAsync(courier)).EndedAt);

        // The restaurant's own button sends it again.
        Assert.True((await _kit.Orders().MarkDeliveredAsync(_kit.TenantId, orderId, Ct)).Succeeded);
        Assert.Equal(OrderStatus.Delivered, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(DeliveryOutcome.Done, await CompleteAsync(courier, deliveryId));
        Assert.Equal(["left", "delivered", "delivered"], _kit.TrendyolGo.CallsFor(orderId));
        Assert.Equal(["Assigned by Restaurant user", "Departed by Courier courier", "Delivered by Courier courier"], await _kit.HistoryAsync(deliveryId));
        Assert.Equal(delivery.DeliveredAt, (await _kit.ReadDeliveryAsync(deliveryId)).DeliveredAt);
    }

    [Fact]
    public async Task ADeliveryReportWithoutAnAnswer_StaysDelivered_AndIsNeverSentAgain()
    {
        var (courier, orderId, deliveryId) = await OnTheWayAsync();
        _kit.TrendyolGo.FailNext(ScriptedPlatform.NoAnswer);

        Assert.Equal(DeliveryOutcome.DoneWithoutPlatformAnswer, await CompleteAsync(courier, deliveryId));
        Assert.Equal(DeliveryOutcome.DoneWithoutPlatformAnswer, await CompleteAsync(courier, deliveryId));

        Assert.Equal(DeliveryStatus.Delivered, (await _kit.ReadDeliveryAsync(deliveryId)).Status);
        var order = await _kit.ReadOrderAsync(orderId);
        Assert.Equal((OrderStatus.OnTheWay, OrderStatus.Delivered), (order.InternalStatus, order.ProviderCallTarget));
        Assert.Equal(["left", "delivered"], _kit.TrendyolGo.CallsFor(orderId));
    }

    // ---- Undelivered -------------------------------------------------------------------------------------------------

    /// <summary>
    /// The order stays on the way with its reason. Given again, by another courier, it leaves without telling the platform
    /// a second time, and its delivery is reported once.
    /// </summary>
    [Fact]
    public async Task AnUndeliveredPackage_IsGivenAgain_WithoutASecondDepartureReport()
    {
        var (emre, kaan) = (await _kit.CourierAsync("Emre Örnek"), await _kit.CourierAsync("Kaan Örnek"));
        var (orderId, first) = await _kit.CameBackAsync(emre, FoodPlatform.TrendyolYemek);

        var undelivered = await _kit.ReadDeliveryAsync(first);
        Assert.Equal((DeliveryStatus.Undelivered, UndeliveredReason.CustomerUnreachable), (undelivered.Status, undelivered.UndeliveredReason));
        Assert.NotNull(undelivered.UndeliveredAt);
        var order = await _kit.ReadOrderAsync(orderId);
        Assert.Equal(OrderStatus.OnTheWay, order.InternalStatus);
        Assert.NotNull(Assert.Single(await _kit.TripsAsync(emre)).EndedAt);

        // Taken back or refused, it is still undelivered and can still be given.
        var second = await _kit.AssignAsync(kaan, orderId);
        Assert.Equal(DeliveryOutcome.Done, await _kit.Deliveries().WithdrawAsync(_kit.TenantId, second, _kit.UserId, Ct));
        var third = await _kit.AssignAsync(kaan, orderId);
        Assert.Equal(DeliveryOutcome.Done, await _kit.LeaveAsync(kaan, third));
        Assert.Equal(order.OnTheWayAt, (await _kit.ReadOrderAsync(orderId)).OnTheWayAt);
        Assert.Equal(DeliveryOutcome.Done, await CompleteAsync(kaan, third));

        Assert.Equal(OrderStatus.Delivered, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(DeliveryStatus.Undelivered, (await _kit.ReadDeliveryAsync(first)).Status);
        Assert.Equal(["left", "delivered"], _kit.TrendyolGo.CallsFor(orderId));
        Assert.Equal(["Assigned by Restaurant user", "Departed by Courier courier", "Undelivered by Courier courier"], await _kit.HistoryAsync(first));
    }

    /// <summary>The same after a departure the platform did not answer: the order is ready, and still nothing is sent again.</summary>
    [Fact]
    public async Task AnUndeliveredPackageWhoseDepartureWasNotAnswered_IsGivenAgain_WithoutASecondCall()
    {
        var courier = await _kit.CourierAsync();
        var (orderId, _) = await _kit.CameBackAsync(courier, FoodPlatform.TrendyolYemek, platformSilent: true);
        Assert.Equal(OrderStatus.ReadyForPickup, (await _kit.ReadOrderAsync(orderId)).InternalStatus);

        var taken = await _kit.AssignAsync(courier, orderId);
        Assert.Equal(DeliveryOutcome.Done, await _kit.Deliveries().RefuseAsync(_kit.TenantId, taken, courier, DeliveryRefusalReason.NotAvailableNow, Ct));
        var again = await _kit.AssignAsync(courier, orderId);
        Assert.Equal(DeliveryOutcome.DoneWithoutPlatformAnswer, await _kit.LeaveAsync(courier, again));

        Assert.Equal(DeliveryStatus.OnTheWay, (await _kit.ReadDeliveryAsync(again)).Status);
        Assert.Equal(["left"], _kit.TrendyolGo.CallsFor(orderId));
    }

    /// <summary>
    /// Closing ends the order as failed in Wasla alone. How the platform ends it later still wins, but no other status.
    /// </summary>
    [Theory]
    [InlineData(FoodPlatform.TrendyolYemek, false, OrderStatus.Cancelled)]
    [InlineData(FoodPlatform.TrendyolYemek, true, OrderStatus.Delivered)]
    [InlineData(FoodPlatform.Yemeksepeti, false, OrderStatus.Cancelled)]
    public async Task ClosingAnUndeliveredOrder_TellsNoPlatform_AndThePlatformsOwnEndWins(FoodPlatform platform, bool platformSilent, OrderStatus later)
    {
        var courier = await _kit.CourierAsync();
        var (orderId, deliveryId) = await _kit.CameBackAsync(courier, platform, platformSilent);

        Assert.Equal(DeliveryOutcome.Done, await _kit.Deliveries().CloseUndeliveredAsync(_kit.TenantId, orderId, _kit.UserId, Ct));

        var closed = await _kit.ReadOrderAsync(orderId);
        Assert.Equal((OrderStatus.Failed, null, null), (closed.InternalStatus, closed.ProviderCallTarget, closed.DeliveredAt));
        Assert.Equal(DeliveryStatus.Undelivered, (await _kit.ReadDeliveryAsync(deliveryId)).Status);
        Assert.Equal("Closed by Restaurant user", (await _kit.HistoryAsync(deliveryId))[^1]);
        Assert.Equal(["left"], _kit.Platform(platform).CallsFor(orderId));
        Assert.Equal(DeliveryOutcome.InvalidStatus, await _kit.Deliveries().CloseUndeliveredAsync(_kit.TenantId, orderId, _kit.UserId, Ct));
        Assert.Equal(DeliveryOutcome.OrderNotReady, Assert.Single(await _kit.Deliveries().AssignAsync(_kit.TenantId, courier, [orderId], _kit.UserId, Ct)).Outcome);

        await _kit.PlatformReportsAsync(orderId, OrderStatus.OnTheWay);
        Assert.Equal(OrderStatus.Failed, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        await _kit.PlatformReportsAsync(orderId, later);
        Assert.Equal(later, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(DeliveryStatus.Undelivered, (await _kit.ReadDeliveryAsync(deliveryId)).Status);
    }

    [Fact]
    public async Task OnlyAnOrderWhosePackageCameBack_CanBeClosed()
    {
        var courier = await _kit.CourierAsync();
        var ready = await _kit.OrderAsync();
        var (_, onTheWay, _) = await OnTheWayAsync();
        var (givenAgain, _) = await _kit.CameBackAsync(courier, FoodPlatform.TrendyolYemek);
        await _kit.AssignAsync(courier, givenAgain);

        Assert.Equal(DeliveryOutcome.InvalidStatus, await _kit.Deliveries().CloseUndeliveredAsync(_kit.TenantId, ready, _kit.UserId, Ct));
        Assert.Equal(DeliveryOutcome.AlreadyWithCourier, await _kit.Deliveries().CloseUndeliveredAsync(_kit.TenantId, onTheWay, _kit.UserId, Ct));
        Assert.Equal(DeliveryOutcome.AlreadyWithCourier, await _kit.Deliveries().CloseUndeliveredAsync(_kit.TenantId, givenAgain, _kit.UserId, Ct));
        Assert.Equal(DeliveryOutcome.NotFound, await _kit.Deliveries().CloseUndeliveredAsync(_kit.TenantId, Guid.NewGuid(), _kit.UserId, Ct));
    }

    // ---- The restaurant's own steps, the platform and the Worker -----------------------------------------------------

    /// <summary>The courier's phone does not work: the order's own buttons move the delivery too.</summary>
    [Fact]
    public async Task TheRestaurantsOwnSteps_MoveTheDelivery()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync();
        var deliveryId = await _kit.AssignAsync(courier, orderId);

        Assert.True((await _kit.Orders().MarkOnTheWayAsync(_kit.TenantId, orderId, Ct)).Succeeded);
        var left = await _kit.ReadDeliveryAsync(deliveryId);
        Assert.Equal((DeliveryStatus.OnTheWay, Assert.Single(await _kit.TripsAsync(courier)).Id), (left.Status, left.TripId!.Value));
        Assert.Equal(DeliveryOutcome.Done, await _kit.LeaveAsync(courier, deliveryId));

        Assert.True((await _kit.Orders().MarkDeliveredAsync(_kit.TenantId, orderId, Ct)).Succeeded);
        Assert.Equal(DeliveryStatus.Delivered, (await _kit.ReadDeliveryAsync(deliveryId)).Status);
        Assert.NotNull((await _kit.ReadDeliveryAsync(deliveryId)).DeliveredAt);
        Assert.NotNull(Assert.Single(await _kit.TripsAsync(courier)).EndedAt);
        Assert.Equal(["Assigned by Restaurant user", "Departed by Restaurant", "Delivered by Restaurant"], await _kit.HistoryAsync(deliveryId));
        Assert.Equal(["left", "delivered"], _kit.TrendyolGo.CallsFor(orderId));
    }

    /// <summary>The restaurant can take every courier step in the courier's place.</summary>
    [Fact]
    public async Task TheRestaurant_CanTakeTheCouriersSteps()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync();
        var deliveryId = await _kit.AssignAsync(courier, orderId);
        var user = DeliveryActor.Restaurant(_kit.UserId);

        Assert.Equal(DeliveryOutcome.Done, Assert.Single(await _kit.Deliveries().StartTripAsync(_kit.TenantId, courier, [deliveryId], user, Ct)).Outcome);
        Assert.Equal(DeliveryOutcome.Done, await _kit.Deliveries().ReportUndeliveredAsync(_kit.TenantId, deliveryId, UndeliveredReason.PackageDamaged, user, Ct));

        Assert.Equal(["Assigned by Restaurant user", "Departed by Restaurant user", "Undelivered by Restaurant user"], await _kit.HistoryAsync(deliveryId));
    }

    /// <summary>A platform's status wins and the delivery follows, through a whole order and through a status alone.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ACancellationFromThePlatform_EndsTheDelivery(bool hasLeft, bool wholeOrder)
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync();
        var deliveryId = await _kit.AssignAsync(courier, orderId);
        if (hasLeft)
            await _kit.LeaveAsync(courier, deliveryId);

        await (wholeOrder ? _kit.PlatformSendsAsync(orderId, "Cancelled") : _kit.PlatformReportsAsync(orderId, OrderStatus.Cancelled));

        Assert.Equal(OrderStatus.Cancelled, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(DeliveryStatus.Cancelled, (await _kit.ReadDeliveryAsync(deliveryId)).Status);
        Assert.Equal("Cancelled by Platform", (await _kit.HistoryAsync(deliveryId))[^1]);
        Assert.All(await _kit.TripsAsync(courier), t => Assert.NotNull(t.EndedAt));
        Assert.Equal(DeliveryOutcome.InvalidStatus, await _kit.LeaveAsync(courier, deliveryId));
        Assert.Equal(DeliveryOutcome.InvalidStatus, await CompleteAsync(courier, deliveryId));
        Assert.Equal(DeliveryOutcome.InvalidStatus, await _kit.Deliveries().ReportUndeliveredAsync(_kit.TenantId, deliveryId, UndeliveredReason.CustomerDeclined, DeliveryActor.Courier(courier), Ct));
        Assert.Equal(OrderStatus.Cancelled, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(hasLeft ? ["left"] : [], _kit.TrendyolGo.CallsFor(orderId));
    }

    /// <summary>Yemeksepeti cancels after Wasla alone recorded the delivery (WAS-319): the order and its delivery both go.</summary>
    [Fact]
    public async Task ACancellationAfterADeliveryOnlyWaslaKnows_WinsOverTheDeliveryToo()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync(FoodPlatform.Yemeksepeti);
        var deliveryId = await _kit.AssignAsync(courier, orderId);
        await _kit.LeaveAsync(courier, deliveryId);
        await CompleteAsync(courier, deliveryId, DeliveryRecipient.Customer);

        await _kit.PlatformReportsAsync(orderId, OrderStatus.Cancelled);

        var delivery = await _kit.ReadDeliveryAsync(deliveryId);
        Assert.Equal((DeliveryStatus.Cancelled, null, null), (delivery.Status, delivery.DeliveredAt, delivery.Recipient));
        Assert.Equal(["Delivered by Courier courier", "Cancelled by Platform"], (await _kit.HistoryAsync(deliveryId))[^2..]);
    }

    /// <summary>The restaurant used the platform's own panel. The delivery follows, without a time nobody reported.</summary>
    [Fact]
    public async Task StatusesFromThePlatform_MoveTheDelivery_WithoutTimes()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync();
        var deliveryId = await _kit.AssignAsync(courier, orderId);

        await _kit.PlatformSendsAsync(orderId, "Shipped");
        var left = await _kit.ReadDeliveryAsync(deliveryId);
        Assert.Equal((DeliveryStatus.OnTheWay, null), (left.Status, left.DepartedAt));
        await _kit.PlatformSendsAsync(orderId, "Delivered");

        var delivered = await _kit.ReadDeliveryAsync(deliveryId);
        Assert.Equal((DeliveryStatus.Delivered, null), (delivered.Status, delivered.DeliveredAt));
        Assert.Equal(["Assigned by Restaurant user", "Departed by Platform", "Delivered by Platform"], await _kit.HistoryAsync(deliveryId));
        Assert.Empty(_kit.TrendyolGo.CallsFor(orderId));
    }

    /// <summary>One hour after it left, an order nobody completed closes as before, and its delivery ends without a time.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheWorkersClosing_EndsAnOrdinaryDelivery(bool platformSilent)
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync(FoodPlatform.Yemeksepeti);
        var deliveryId = await _kit.AssignAsync(courier, orderId);
        if (platformSilent)
            _kit.Yemeksepeti.FailNext(ScriptedPlatform.NoAnswer);
        await _kit.LeaveAsync(courier, deliveryId);

        Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(0, await _kit.CloseDueAsync());
        Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await _kit.CloseDueAsync());

        Assert.Equal(OrderStatus.Delivered, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        var delivery = await _kit.ReadDeliveryAsync(deliveryId);
        Assert.Equal((DeliveryStatus.Delivered, null), (delivery.Status, delivery.DeliveredAt));
        Assert.Equal("Delivered by System", (await _kit.HistoryAsync(deliveryId))[^1]);
        Assert.NotNull(Assert.Single(await _kit.TripsAsync(courier)).EndedAt);
        Assert.Equal(DeliveryOutcome.InvalidStatus, await CompleteAsync(courier, deliveryId));
    }

    /// <summary>
    /// An undelivered order never closes on its own: not while it waits, not while it is given again, not after that is
    /// refused. Sent out again, its hour counts from that departure. Other orders close as always.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUndeliveredOrder_DoesNotCloseOnItsOwn_UntilAnHourAfterItLeftAgain(bool platformSilent)
    {
        var courier = await _kit.CourierAsync();
        var (orderId, _) = await _kit.CameBackAsync(courier, FoodPlatform.Yemeksepeti, platformSilent);
        var untouched = await _kit.ReadOrderAsync(orderId);
        var (_, ordinary, _) = await OnTheWayAsync(FoodPlatform.Yemeksepeti);

        Advance(TimeSpan.FromHours(5));
        Assert.Equal(1, await _kit.CloseDueAsync());
        Assert.Equal(OrderStatus.Delivered, (await _kit.ReadOrderAsync(ordinary)).InternalStatus);

        var refused = await _kit.AssignAsync(courier, orderId);
        Assert.Equal(0, await _kit.CloseDueAsync());
        await _kit.Deliveries().RefuseAsync(_kit.TenantId, refused, courier, DeliveryRefusalReason.FarFromRestaurant, Ct);
        Assert.Equal(0, await _kit.CloseDueAsync());
        Assert.Equal(untouched.InternalStatus, (await _kit.ReadOrderAsync(orderId)).InternalStatus);

        var again = await _kit.AssignAsync(courier, orderId);
        await _kit.LeaveAsync(courier, again);
        Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(0, await _kit.CloseDueAsync());
        Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await _kit.CloseDueAsync());

        Assert.Equal(OrderStatus.Delivered, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal((DeliveryStatus.Delivered, null), ((await _kit.ReadDeliveryAsync(again)).Status, (await _kit.ReadDeliveryAsync(again)).DeliveredAt));
        Assert.Equal(["left"], _kit.Yemeksepeti.CallsFor(orderId));
    }

    // ---- Closed for everybody ----------------------------------------------------------------------------------------

    /// <summary>Without the module, or for a tenant Orders does not serve, no operation reads or writes anything.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task WithoutTheModule_NoOperationDoesAnything(bool moduleOpen, bool ordersTenant)
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync();
        var deliveryId = await _kit.AssignAsync(courier, orderId);
        (_kit.ModuleOpen, _kit.OrdersTenant) = (moduleOpen, ordersTenant);
        var statements = _databases.StatementCount;
        var service = _kit.Deliveries();
        var actor = DeliveryActor.Courier(courier);

        DeliveryOutcome[] outcomes =
        [
            Assert.Single(await service.AssignAsync(_kit.TenantId, courier, [orderId], _kit.UserId, Ct)).Outcome,
            await service.WithdrawAsync(_kit.TenantId, deliveryId, _kit.UserId, Ct),
            await service.RefuseAsync(_kit.TenantId, deliveryId, courier, DeliveryRefusalReason.NotAvailableNow, Ct),
            Assert.Single(await service.StartTripAsync(_kit.TenantId, courier, [deliveryId], actor, Ct)).Outcome,
            await service.CompleteAsync(_kit.TenantId, deliveryId, null, actor, Ct),
            await service.ReportUndeliveredAsync(_kit.TenantId, deliveryId, UndeliveredReason.AddressNotFound, actor, Ct)
        ];

        Assert.All(outcomes, outcome => Assert.Equal(DeliveryOutcome.ModuleClosed, outcome));
        Assert.Equal(statements, _databases.StatementCount);
        Assert.Empty(_kit.TrendyolGo.CallsFor(orderId));
    }

    /// <summary>The application's own registration asks the tenant's courier package, which a new tenant does not have (WAS-381).</summary>
    [Fact]
    public async Task TheRegisteredGate_AsksTheTenantsPackage()
    {
        using var central = new CentralTestDatabase();
        var tenantId = central.AddTenant("kurgu").Id;
        var services = new ServiceCollection();
        services.AddWaslaInfrastructure(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Platforms:ProviderMode"] = "Mock" })
            .Build());
        services.AddLogging();
        services.AddScoped(_ => central.CreateContext());
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var gate = scope.ServiceProvider.GetRequiredService<ICourierModuleGate>();

        Assert.False(await gate.IsOpenAsync(tenantId, Ct));
        await using (var db = central.CreateContext())
            await db.Tenants.Where(t => t.Id == tenantId).ExecuteUpdateAsync(s => s.SetProperty(t => t.CourierPackage, CourierPackage.Basic), Ct);
        Assert.True(await gate.IsOpenAsync(tenantId, Ct));
        Assert.Contains(services, s => s.ServiceType == typeof(IDeliveryService));
    }

    /// <summary>
    /// A restaurant without couriers: the order's steps, a lost and a refused departure, the platform's statuses and the
    /// Worker's closing answer, count and announce exactly as before, and nothing is written to the courier tables.
    /// </summary>
    [Fact]
    public async Task ARestaurantWithoutCouriers_WorksAsBefore()
    {
        _kit.ModuleOpen = false;
        var whole = await _kit.OrderAsync();
        Assert.True((await _kit.Orders().MarkOnTheWayAsync(_kit.TenantId, whole, Ct)).Succeeded);
        Assert.True((await _kit.Orders().MarkDeliveredAsync(_kit.TenantId, whole, Ct)).Succeeded);

        var silent = await _kit.OrderAsync(FoodPlatform.Yemeksepeti);
        _kit.Yemeksepeti.FailNext(ScriptedPlatform.NoAnswer);
        Assert.Equal("Orders.ProviderStepUnconfirmed", (await _kit.Orders().MarkOnTheWayAsync(_kit.TenantId, silent, Ct)).MessageKey);
        Assert.Equal("Orders.ProviderStepUnconfirmed", (await _kit.Orders().MarkOnTheWayAsync(_kit.TenantId, silent, Ct)).MessageKey);
        Assert.Equal((1L, 0), ((await _kit.ReadOrderAsync(silent)).ChangeVersion, _kit.Notifier.VersionsFor(silent).Count));

        var refused = await _kit.OrderAsync();
        _kit.TrendyolGo.FailNext(ScriptedPlatform.Refused);
        Assert.Equal("Orders.OrderActionFailed", (await _kit.Orders().MarkOnTheWayAsync(_kit.TenantId, refused, Ct)).MessageKey);
        Assert.Equal((1L, 0), ((await _kit.ReadOrderAsync(refused)).ChangeVersion, _kit.Notifier.VersionsFor(refused).Count));

        var cancelled = await _kit.OrderAsync();
        await _kit.PlatformReportsAsync(cancelled, OrderStatus.Cancelled);

        Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(1, await _kit.CloseDueAsync());

        Assert.Equal([2L, 3L], _kit.Notifier.VersionsFor(whole));
        Assert.Equal([2L], _kit.Notifier.VersionsFor(silent));
        Assert.Equal([2L], _kit.Notifier.VersionsFor(cancelled));
        Assert.Equal((OrderStatus.Delivered, null), ((await _kit.ReadOrderAsync(silent)).InternalStatus, (await _kit.ReadOrderAsync(silent)).DeliveredAt));
        await using var db = await _kit.OpenAsync();
        Assert.Equal(
            (0, 0, 0, 0),
            (await db.Couriers.CountAsync(Ct), await db.DeliveryTrips.CountAsync(Ct), await db.Deliveries.CountAsync(Ct), await db.DeliveryEvents.CountAsync(Ct)));
    }

    private void Advance(TimeSpan time) => _kit.Clock.Now += time;

    private Task<DeliveryOutcome> CompleteAsync(Guid courier, Guid deliveryId, DeliveryRecipient? recipient = null) =>
        _kit.Deliveries().CompleteAsync(_kit.TenantId, deliveryId, recipient, DeliveryActor.Courier(courier), Ct);

    private async Task<(Guid Courier, Guid OrderId, Guid DeliveryId)> OnTheWayAsync(FoodPlatform platform = FoodPlatform.TrendyolYemek)
    {
        var courier = await _kit.CourierAsync("Merve Örnek");
        var orderId = await _kit.OrderAsync(platform);
        var deliveryId = await _kit.AssignAsync(courier, orderId);
        Assert.Equal(DeliveryOutcome.Done, await _kit.LeaveAsync(courier, deliveryId));
        return (courier, orderId, deliveryId);
    }

    private async Task AssertUntouchedAsync(Guid orderId, OrderStatus status)
    {
        var order = await _kit.ReadOrderAsync(orderId);
        Assert.Equal((status, 1L), (order.InternalStatus, order.ChangeVersion));
        Assert.Empty(_kit.Notifier.VersionsFor(orderId));
        await using var db = await _kit.OpenAsync();
        Assert.False(await db.Deliveries.AnyAsync(d => d.OrderId == orderId, Ct));
    }
}
