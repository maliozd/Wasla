using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Couriers;
using Wasla.Infrastructure.Deliveries;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Deliveries;
using Wasla.UnitTests.Setup;

namespace Wasla.UnitTests.Couriers;

/// <summary>
/// WAS-428: what a courier's phone reads and sends, on SQLite with the production model and scripted platforms. The races run
/// on SQL Server in <see cref="CourierStepConcurrencySqlServerTests"/>, the HTTP contract in <see cref="CourierAppApiTests"/>.
/// </summary>
public sealed class CourierStepServiceTests : IDisposable
{
    private readonly OperationalModeTestDatabases _databases = new();
    private readonly DeliveryTestKit _kit;

    public CourierStepServiceTests() => _kit = new DeliveryTestKit(_databases);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _databases.Dispose();

    // ---- The ten seconds ---------------------------------------------------------------------------------------------

    /// <summary>A handover tells nobody anything for ten seconds. Then it counts from the moment the courier reported it.</summary>
    [Fact]
    public async Task ADeliveredReport_WaitsTenSeconds_AndIsThenRecordedAndTold()
    {
        var courier = await _kit.CourierAsync();
        var (orderId, package) = await _kit.OnTheRoadAsync(courier);
        var reportedAt = _kit.Clock.UtcNow;

        var answer = await _kit.Steps().DeliverAsync(_kit.Step(courier), package, DeliveryRecipient.LeftAtDoor, Ct);

        Assert.Equal((CourierStepOutcome.Accepted, reportedAt.AddSeconds(10)), (answer.Outcome, answer.UndoUntilUtc));
        _kit.Clock.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal(0, await _kit.FinishReportsAsync());
        Assert.Equal(DeliveryStatus.OnTheWay, (await _kit.ReadDeliveryAsync(package)).Status);
        Assert.Equal(["left"], _kit.TrendyolGo.CallsFor(orderId));

        _kit.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await _kit.FinishReportsAsync());

        var delivery = await _kit.ReadDeliveryAsync(package);
        Assert.Equal((DeliveryStatus.Delivered, DeliveryRecipient.LeftAtDoor, reportedAt), (delivery.Status, delivery.Recipient, delivery.DeliveredAt));
        Assert.Equal(OrderStatus.Delivered, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(["left", "delivered"], _kit.TrendyolGo.CallsFor(orderId));
        Assert.Equal(reportedAt, Assert.Single(await _kit.TripsAsync(courier)).EndedAt);
        Assert.Equal("Delivered by Courier courier", (await _kit.HistoryAsync(package))[^1]);
        Assert.Equal(0, await _kit.FinishReportsAsync());
    }

    /// <summary>
    /// The order keeps the courier's own time, not the Worker's, however late that is. Only a departure the platform reported
    /// with a later time moves it: an order is never delivered before it left.
    /// </summary>
    [Theory]
    [InlineData(FoodPlatform.TrendyolYemek, false)]
    [InlineData(FoodPlatform.Yemeksepeti, false)]
    [InlineData(FoodPlatform.TrendyolYemek, true)]
    public async Task TheOrder_IsDeliveredWhenTheCourierSaidSo(FoodPlatform platform, bool departureStoredLater)
    {
        var courier = await _kit.CourierAsync();
        var (orderId, package) = await _kit.OnTheRoadAsync(courier, platform);
        _kit.Clock.Now = DateTimeOffset.UtcNow;
        var expected = _kit.Clock.UtcNow;
        await ReportAsync(_kit.Step(courier), package);
        if (departureStoredLater)
        {
            expected = expected.AddMilliseconds(5);
            await ChangeOrderAsync(orderId, o => o.OnTheWayAt = expected);
        }

        _kit.Clock.Advance(TimeSpan.FromMinutes(20));
        await Task.Delay(20, Ct);
        await _kit.FinishReportsAsync();

        var order = await _kit.ReadOrderAsync(orderId);
        Assert.Equal((OrderStatus.Delivered, expected), (order.InternalStatus, order.DeliveredAt));
    }

    /// <summary>
    /// The courier pressed without internet and the report arrived a quarter of an hour later. The press is the time in the
    /// delivery, its history, the trip, the order and on the restaurant's screens. The ten seconds run from the arrival.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReportSentLate_IsRecordedWhenTheCourierPressed(bool delivered)
    {
        var (left, arrived) = (_kit.Clock.UtcNow.AddMinutes(-25), _kit.Clock.UtcNow);
        var pressed = arrived.AddMinutes(-15);
        _kit.Clock.Now = left;
        var courier = await _kit.CourierAsync();
        var (orderId, package) = await _kit.OnTheRoadAsync(courier);
        await _kit.LeftNowAsync(package);
        _kit.Clock.Now = arrived;

        var answer = await ReportAsync(_kit.Step(courier) with { PressedAgo = TimeSpan.FromMinutes(15) }, package, delivered);

        Assert.Equal((CourierStepOutcome.Accepted, arrived.AddSeconds(10)), (answer.Outcome, answer.UndoUntilUtc));
        Assert.Equal((pressed, arrived.AddSeconds(10)), await ReportedAsync());
        var stored = Assert.Single(await _kit.OperationsAsync(courier));
        Assert.Equal((pressed, arrived), (stored.PressedAt, stored.CreatedAt));
        Assert.Equal(0, await _kit.FinishReportsAsync());
        _kit.Clock.Advance(CourierLimits.UndoTime);
        Assert.Equal(1, await _kit.FinishReportsAsync());

        var delivery = await _kit.ReadDeliveryAsync(package);
        Assert.Equal(pressed, delivered ? delivery.DeliveredAt : delivery.UndeliveredAt);
        Assert.Equal(pressed, Assert.Single(await _kit.TripsAsync(courier)).EndedAt);
        Assert.Equal(pressed, (await PackageAsync(courier, package))!.End!.AtUtc);
        Assert.Equal(delivered ? pressed : null, (await _kit.ReadOrderAsync(orderId)).DeliveredAt);
        var shown = (await _kit.Screen().GetForOrderAsync(_kit.TenantId, orderId, Ct))!;
        Assert.Equal(pressed, delivered ? shown.Current.DeliveredAtUtc : shown.Undelivered!.UndeliveredAtUtc);
        Assert.Equal(pressed, shown.History[^1].AtUtc);

        async Task<(DateTime, DateTime)> ReportedAsync() =>
            (await PackageAsync(courier, package))!.Report is { } report ? (report.ReportedAtUtc, report.UndoUntilUtc) : default;
    }

    /// <summary>
    /// The server keeps the press between the departure and the arrival, and takes the arrival when the phone said nothing
    /// or something impossible. The report itself counts every time.
    /// </summary>
    [Theory]
    [InlineData(null, 0)]
    [InlineData(0, 0)]
    [InlineData(-60, 0)]
    [InlineData(600, 600)]
    [InlineData(1200, 1200)]
    // Between being given and leaving: the departure itself arrived late, so the package is reported the moment it left.
    [InlineData(1201, 1200)]
    [InlineData(1800, 1200)]
    // Before it was even given to the courier.
    [InlineData(1801, 0)]
    [InlineData(int.MaxValue, 0)]
    public async Task APress_IsKeptBetweenTheDepartureAndTheArrival(int? pressedSecondsAgo, int countsSecondsAgo)
    {
        var courier = await _kit.CourierAsync();
        var package = await _kit.AssignAsync(courier, await _kit.OrderAsync());
        _kit.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(DeliveryOutcome.Done, await _kit.LeaveAsync(courier, package));
        await _kit.LeftNowAsync(package);
        _kit.Clock.Advance(TimeSpan.FromMinutes(20));
        var arrived = _kit.Clock.UtcNow;

        var answer = await ReportAsync(
            _kit.Step(courier) with { PressedAgo = pressedSecondsAgo is { } seconds ? TimeSpan.FromSeconds(seconds) : null }, package);

        Assert.Equal((CourierStepOutcome.Accepted, arrived.AddSeconds(10)), (answer.Outcome, answer.UndoUntilUtc));
        _kit.Clock.Advance(CourierLimits.UndoTime);
        await _kit.FinishReportsAsync();
        Assert.Equal(arrived.AddSeconds(-countsSecondsAgo), (await _kit.ReadDeliveryAsync(package)).DeliveredAt);
    }

    /// <summary>The platform reported the departure, so its moment is unknown. A press is not put before Wasla heard of it.</summary>
    [Fact]
    public async Task WithoutATimeOfDeparture_ThePressIsNotBeforeThePlatformReportedIt()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync();
        var package = await _kit.AssignAsync(courier, orderId);
        _kit.Clock.Advance(TimeSpan.FromMinutes(10));
        var reported = _kit.Clock.UtcNow;
        await _kit.PlatformReportsAsync(orderId, OrderStatus.OnTheWay);
        await _kit.LeftNowAsync(package);
        Assert.Equal((DeliveryStatus.OnTheWay, null), ((await _kit.ReadDeliveryAsync(package)).Status, (await _kit.ReadDeliveryAsync(package)).DepartedAt));
        _kit.Clock.Advance(TimeSpan.FromMinutes(5));

        await ReportAsync(_kit.Step(courier) with { PressedAgo = TimeSpan.FromMinutes(12) }, package);
        _kit.Clock.Advance(CourierLimits.UndoTime);
        await _kit.FinishReportsAsync();

        var trip = Assert.Single(await _kit.TripsAsync(courier));
        Assert.Equal((reported, reported, reported), ((await _kit.ReadDeliveryAsync(package)).DeliveredAt, trip.StartedAt, trip.EndedAt));
    }

    /// <summary>The handover without internet arrives after the one that was pressed later. The trip ends with the later press.</summary>
    [Fact]
    public async Task ATrip_EndsWithTheLastPress_NotWithTheLastArrival()
    {
        var courier = await _kit.CourierAsync();
        var (_, offline) = await _kit.OnTheRoadAsync(courier);
        var (_, online) = await _kit.OnTheRoadAsync(courier);
        _kit.Clock.Advance(TimeSpan.FromMinutes(20));
        var lastPress = _kit.Clock.UtcNow;
        await ReportAndFinishAsync(courier, online);
        _kit.Clock.Advance(TimeSpan.FromMinutes(5));

        await ReportAsync(_kit.Step(courier) with { PressedAgo = TimeSpan.FromMinutes(15) }, offline, delivered: false);
        _kit.Clock.Advance(CourierLimits.UndoTime);
        await _kit.FinishReportsAsync();

        Assert.True((await _kit.ReadDeliveryAsync(offline)).UndeliveredAt < lastPress);
        Assert.Equal(lastPress, Assert.Single(await _kit.TripsAsync(courier)).EndedAt);
    }

    /// <summary>Every repeat says a longer time since the press. It is no other operation, and the first one that arrived counts.</summary>
    [Theory]
    [InlineData(300)]
    [InlineData(null)]
    public async Task ARepeat_WithAnotherTimeSinceThePress_IsTheSameOperation(int? secondsAgoInTheRepeat)
    {
        var courier = await _kit.CourierAsync();
        var (_, package) = await _kit.OnTheRoadAsync(courier);
        _kit.Clock.Advance(TimeSpan.FromMinutes(10));
        var pressed = _kit.Clock.UtcNow.AddMinutes(-2);
        var step = _kit.Step(courier);
        var first = await ReportAsync(step with { PressedAgo = TimeSpan.FromMinutes(2) }, package);
        _kit.Clock.Advance(TimeSpan.FromSeconds(5));

        var again = await ReportAsync(step with { PressedAgo = secondsAgoInTheRepeat is { } seconds ? TimeSpan.FromSeconds(seconds) : null }, package);

        Assert.Equal((CourierStepOutcome.Accepted, first.UndoUntilUtc), (again.Outcome, again.UndoUntilUtc));
        _kit.Clock.Advance(CourierLimits.UndoTime);
        await _kit.FinishReportsAsync();
        Assert.Equal(pressed, (await _kit.ReadDeliveryAsync(package)).DeliveredAt);
        Assert.Single(await _kit.OperationsAsync(courier));
    }

    /// <summary>Yemeksepeti has no delivered report: the order ends in Wasla alone, after the same ten seconds.</summary>
    [Fact]
    public async Task AYemeksepetiHandover_TellsNobody()
    {
        var courier = await _kit.CourierAsync();
        var (orderId, package) = await _kit.OnTheRoadAsync(courier, FoodPlatform.Yemeksepeti);

        await ReportAndFinishAsync(courier, package);

        Assert.Equal(OrderStatus.Delivered, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(["left"], _kit.Yemeksepeti.CallsFor(orderId));
    }

    [Fact]
    public async Task AnUndeliveredReport_WaitsToo_AndLeavesTheOrderOnTheWay()
    {
        var courier = await _kit.CourierAsync();
        var (orderId, package) = await _kit.OnTheRoadAsync(courier);

        var answer = await _kit.Steps().ReportUndeliveredAsync(_kit.Step(courier), package, UndeliveredReason.CustomerUnreachable, Ct);

        Assert.Equal(_kit.Clock.UtcNow.AddSeconds(10), answer.UndoUntilUtc);
        Assert.Equal(DeliveryStatus.OnTheWay, (await _kit.ReadDeliveryAsync(package)).Status);
        _kit.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(1, await _kit.FinishReportsAsync());
        var delivery = await _kit.ReadDeliveryAsync(package);
        Assert.Equal((DeliveryStatus.Undelivered, UndeliveredReason.CustomerUnreachable), (delivery.Status, delivery.UndeliveredReason));
        Assert.Equal(OrderStatus.OnTheWay, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(["left"], _kit.TrendyolGo.CallsFor(orderId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReportUndoneInTime_LeavesNothingBehind_AndTheNextOneCounts(bool delivered)
    {
        var courier = await _kit.CourierAsync();
        var (orderId, package) = await _kit.OnTheRoadAsync(courier);
        var report = _kit.Step(courier);
        await ReportAsync(report, package, delivered);
        _kit.Clock.Advance(TimeSpan.FromSeconds(9));

        Assert.Equal(CourierStepOutcome.Accepted, (await _kit.Steps().UndoAsync(_kit.Step(courier), package, report.OperationId, Ct)).Outcome);

        _kit.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(0, await _kit.FinishReportsAsync());
        Assert.Equal(DeliveryStatus.OnTheWay, (await _kit.ReadDeliveryAsync(package)).Status);
        Assert.Equal(["left"], _kit.TrendyolGo.CallsFor(orderId));
        Assert.DoesNotContain(await _kit.HistoryAsync(package), line => line.Contains("elivered", StringComparison.Ordinal));

        await ReportAndFinishAsync(courier, package);
        Assert.Equal(DeliveryStatus.Delivered, (await _kit.ReadDeliveryAsync(package)).Status);
    }

    /// <summary>After ten seconds it is too late, whether or not the Worker was there already.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterTenSeconds_AnUndoIsTooLate(bool finished)
    {
        var courier = await _kit.CourierAsync();
        var (_, package) = await _kit.OnTheRoadAsync(courier);
        var report = _kit.Step(courier);
        await ReportAsync(report, package);
        _kit.Clock.Advance(TimeSpan.FromSeconds(10));
        if (finished)
            await _kit.FinishReportsAsync();

        var undo = _kit.Step(courier);
        Assert.Equal(CourierStepOutcome.TooLate, (await _kit.Steps().UndoAsync(undo, package, report.OperationId, Ct)).Outcome);
        Assert.Equal(CourierStepOutcome.TooLate, (await _kit.Steps().UndoAsync(undo, package, report.OperationId, Ct)).Outcome);

        await _kit.FinishReportsAsync();
        Assert.Equal(DeliveryStatus.Delivered, (await _kit.ReadDeliveryAsync(package)).Status);
    }

    /// <summary>The undo overtakes its report on a bad connection. The report that arrives after it must not count.</summary>
    [Fact]
    public async Task AReportUndoneBeforeItArrives_NeverCounts()
    {
        var courier = await _kit.CourierAsync();
        var (_, package) = await _kit.OnTheRoadAsync(courier);
        var report = _kit.Step(courier);

        Assert.Equal(CourierStepOutcome.Accepted, (await _kit.Steps().UndoAsync(_kit.Step(courier), package, report.OperationId, Ct)).Outcome);
        Assert.Equal(CourierStepOutcome.Undone, (await ReportAsync(report, package)).Outcome);

        _kit.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(0, await _kit.FinishReportsAsync());
        Assert.Equal(DeliveryStatus.OnTheWay, (await _kit.ReadDeliveryAsync(package)).Status);
    }

    // ---- One number, one effect ----------------------------------------------------------------------------------------

    /// <summary>Every step sent again hours later, with its number, gets its first answer and changes nothing.</summary>
    [Fact]
    public async Task TheSameNumber_CountsOnce_AndGetsTheSameAnswer_HoursLater()
    {
        var courier = await _kit.CourierAsync();
        var refused = await _kit.AssignAsync(courier, await _kit.OrderAsync());
        var (orderId, second) = (await _kit.OrderAsync(), Guid.Empty);
        second = await _kit.AssignAsync(courier, orderId);
        var (refuse, leave, deliver, undo) = (_kit.Step(courier), _kit.Step(courier), _kit.Step(courier), _kit.Step(courier));
        Func<Task<CourierStepResult>>[] day =
        [
            () => _kit.Steps().RefuseAsync(refuse, refused, DeliveryRefusalReason.VehicleProblem, Ct),
            () => _kit.Steps().StartTripAsync(leave, [second], Ct),
            () => _kit.Steps().DeliverAsync(deliver, second, DeliveryRecipient.Customer, Ct),
            () => _kit.Steps().UndoAsync(undo, second, deliver.OperationId, Ct)
        ];

        var first = new List<CourierStepResult>();
        foreach (var step in day)
            first.Add(await step());
        var history = (await _kit.HistoryAsync(refused)).Concat(await _kit.HistoryAsync(second)).ToList();
        _kit.Clock.Advance(TimeSpan.FromHours(5));
        for (var i = 0; i < day.Length; i++)
        {
            var again = await day[i]();
            Assert.Equal(CourierStepOutcome.Accepted, again.Outcome);
            Assert.Equal((first[i].Outcome, first[i].UndoUntilUtc), (again.Outcome, again.UndoUntilUtc));
            Assert.Equal(first[i].Packages, again.Packages);
        }

        Assert.Equal(history, (await _kit.HistoryAsync(refused)).Concat(await _kit.HistoryAsync(second)));
        Assert.Equal(["left"], _kit.TrendyolGo.CallsFor(orderId));
        Assert.Equal(4, (await _kit.OperationsAsync(courier)).Count);
    }

    /// <summary>A number belongs to one operation. Another package, reason or step under it is refused and not done.</summary>
    [Fact]
    public async Task ANumberUsedForSomethingElse_IsRefused()
    {
        var courier = await _kit.CourierAsync();
        var (_, package) = await _kit.OnTheRoadAsync(courier);
        var (_, other) = await _kit.OnTheRoadAsync(courier);
        var step = _kit.Step(courier);
        await _kit.Steps().DeliverAsync(step, package, DeliveryRecipient.Customer, Ct);

        Assert.Equal(CourierStepOutcome.OperationReused, (await _kit.Steps().DeliverAsync(step, other, DeliveryRecipient.Customer, Ct)).Outcome);
        Assert.Equal(CourierStepOutcome.OperationReused, (await _kit.Steps().DeliverAsync(step, package, DeliveryRecipient.LeftAtDoor, Ct)).Outcome);
        Assert.Equal(CourierStepOutcome.OperationReused, (await _kit.Steps().ReportUndeliveredAsync(step, package, UndeliveredReason.CustomerUnreachable, Ct)).Outcome);
        Assert.Equal(CourierStepOutcome.OperationReused, (await _kit.Steps().StartTripAsync(step, [package], Ct)).Outcome);
        Assert.Single(await _kit.OperationsAsync(courier));
    }

    /// <summary>A second report about the same package, for example from a phone that lost its memory, does not replace the first.</summary>
    [Fact]
    public async Task ASecondReport_WaitsForTheFirstToBeUndone()
    {
        var courier = await _kit.CourierAsync();
        var (_, package) = await _kit.OnTheRoadAsync(courier);
        await ReportAsync(_kit.Step(courier), package);

        Assert.Equal(
            CourierStepOutcome.AlreadyReported,
            (await _kit.Steps().ReportUndeliveredAsync(_kit.Step(courier), package, UndeliveredReason.CustomerDeclined, Ct)).Outcome);

        _kit.Clock.Advance(TimeSpan.FromSeconds(10));
        await _kit.FinishReportsAsync();
        Assert.Equal(DeliveryStatus.Delivered, (await _kit.ReadDeliveryAsync(package)).Status);
    }

    // ---- When the world changed meanwhile ------------------------------------------------------------------------------

    /// <summary>The phone had no internet. What happened meanwhile stands, and the late step is refused for good.</summary>
    [Fact]
    public async Task LateSteps_AfterACancellationOrAWithdrawal_ChangeNothing()
    {
        var courier = await _kit.CourierAsync();
        var (cancelledOrder, onTheRoad) = await _kit.OnTheRoadAsync(courier);
        var takenBack = await _kit.AssignAsync(courier, await _kit.OrderAsync());
        await _kit.PlatformReportsAsync(cancelledOrder, OrderStatus.Cancelled);
        await _kit.Deliveries().WithdrawAsync(_kit.TenantId, takenBack, _kit.UserId, Ct);

        var report = _kit.Step(courier);
        Assert.Equal(CourierStepOutcome.StateChanged, (await ReportAsync(report, onTheRoad)).Outcome);
        Assert.Equal(CourierStepOutcome.StateChanged, (await ReportAsync(report, onTheRoad)).Outcome);
        var trip = await _kit.Steps().StartTripAsync(_kit.Step(courier), [takenBack], Ct);
        Assert.Equal(new PackageDeparture(takenBack, DeliveryOutcome.InvalidStatus), Assert.Single(trip.Packages!));

        Assert.Equal(DeliveryStatus.Cancelled, (await _kit.ReadDeliveryAsync(onTheRoad)).Status);
        Assert.Equal(DeliveryStatus.Withdrawn, (await _kit.ReadDeliveryAsync(takenBack)).Status);
        var end = (await PackageAsync(courier, onTheRoad))!.End!;
        Assert.Equal(DeliveryActorKind.Platform, end.By);
        Assert.Equal(DeliveryActorKind.Restaurant, (await PackageAsync(courier, takenBack))!.End!.By);
    }

    /// <summary>A cancellation in the ten seconds wins, and the waiting handover comes to nothing.</summary>
    [Fact]
    public async Task ACancellationDuringTheWait_Wins()
    {
        var courier = await _kit.CourierAsync();
        var (orderId, package) = await _kit.OnTheRoadAsync(courier);
        await ReportAsync(_kit.Step(courier), package);
        await _kit.PlatformReportsAsync(orderId, OrderStatus.Cancelled);

        _kit.Clock.Advance(TimeSpan.FromSeconds(10));
        await _kit.FinishReportsAsync();

        Assert.Equal(DeliveryStatus.Cancelled, (await _kit.ReadDeliveryAsync(package)).Status);
        Assert.Equal(CourierOperationState.Overtaken, Assert.Single(await _kit.OperationsAsync(courier)).State);
        Assert.Equal(["left"], _kit.TrendyolGo.CallsFor(orderId));
    }

    /// <summary>The restaurant pressed "Mark delivered" itself during the wait: the platform is told once.</summary>
    [Fact]
    public async Task TheRestaurantCompletingItDuringTheWait_TellsThePlatformOnce()
    {
        var courier = await _kit.CourierAsync();
        var (orderId, package) = await _kit.OnTheRoadAsync(courier);
        await ReportAsync(_kit.Step(courier), package);
        Assert.True((await _kit.Orders().MarkDeliveredAsync(_kit.TenantId, orderId, Ct)).Succeeded);

        _kit.Clock.Advance(TimeSpan.FromSeconds(10));
        await _kit.FinishReportsAsync();

        Assert.Equal(["left", "delivered"], _kit.TrendyolGo.CallsFor(orderId));
        Assert.Equal(DeliveryActorKind.Restaurant, (await PackageAsync(courier, package))!.End!.By);
    }

    /// <summary>The package was closed in the ten seconds. The food is at the customer's door all the same.</summary>
    [Fact]
    public async Task APackageClosedDuringTheWait_StillFinishesWhatWasReported()
    {
        var courier = await _kit.CourierAsync();
        var (orderId, package) = await _kit.OnTheRoadAsync(courier);
        var (_, second) = await _kit.OnTheRoadAsync(courier);
        await ReportAsync(_kit.Step(courier), package);
        _kit.ModuleOpen = false;

        Assert.Equal(CourierStepOutcome.ModuleClosed, (await ReportAsync(_kit.Step(courier), second)).Outcome);
        _kit.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(1, await _kit.FinishReportsAsync());
        Assert.Equal(OrderStatus.Delivered, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
    }

    /// <summary>The restaurant removed the courier in the ten seconds: it decides about the package, and no platform is told.</summary>
    [Fact]
    public async Task ACourierRemovedDuringTheWait_LeavesThePackageToTheRestaurant()
    {
        using var centralDatabase = new CentralTestDatabase();
        var panel = new CourierTestKit(_kit, _ => centralDatabase.CreateContext());
        await panel.OpenPackageAsync();
        var courier = await _kit.CourierAsync();
        var (orderId, package) = await _kit.OnTheRoadAsync(courier);
        await ReportAsync(_kit.Step(courier), package);
        Assert.Equal(CourierOutcome.Done, (await panel.Couriers().RemoveAsync(_kit.TenantId, courier, _kit.UserId, Ct)).Outcome);

        _kit.Clock.Advance(TimeSpan.FromSeconds(10));
        await _kit.FinishReportsAsync();

        var delivery = await _kit.ReadDeliveryAsync(package);
        Assert.Equal((DeliveryStatus.Undelivered, UndeliveredReason.CourierRemoved), (delivery.Status, delivery.UndeliveredReason));
        Assert.Equal(CourierOperationState.Overtaken, Assert.Single(await _kit.OperationsAsync(courier)).State);
        Assert.Equal(["left"], _kit.TrendyolGo.CallsFor(orderId));
    }

    // ---- The platform -------------------------------------------------------------------------------------------------

    /// <summary>The platform refused the report: the delivery stands, and Wasla asks again every minute for half an hour.</summary>
    [Fact]
    public async Task APlatformThatRefusesTheDelivery_IsAskedAgain_AndThenLeftToTheRestaurant()
    {
        var courier = await _kit.CourierAsync();
        var (orderId, package) = await _kit.OnTheRoadAsync(courier);
        _kit.TrendyolGo.FailNext(ScriptedPlatform.Refused);

        await ReportAndFinishAsync(courier, package);
        Assert.Equal(DeliveryStatus.Delivered, (await _kit.ReadDeliveryAsync(package)).Status);
        Assert.Equal(OrderStatus.OnTheWay, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(0, await _kit.FinishReportsAsync());
        Assert.Equal(["left", "delivered"], _kit.TrendyolGo.CallsFor(orderId));

        _kit.Clock.Advance(CourierReportFinisher.RetryAfter);
        Assert.Equal(1, await _kit.FinishReportsAsync());
        Assert.Equal(OrderStatus.Delivered, (await _kit.ReadOrderAsync(orderId)).InternalStatus);

        var (never, last) = await _kit.OnTheRoadAsync(courier);
        for (var i = 0; i < 40; i++)
            _kit.TrendyolGo.FailNext(ScriptedPlatform.Refused);
        await ReportAsync(_kit.Step(courier), last);
        for (var minute = 0; minute < 60; minute++)
        {
            _kit.Clock.Advance(TimeSpan.FromMinutes(1));
            await _kit.FinishReportsAsync();
        }

        Assert.InRange(_kit.TrendyolGo.CallsFor(never).Count, 2, 32);
        Assert.Equal(OrderStatus.OnTheWay, (await _kit.ReadOrderAsync(never)).InternalStatus);
        Assert.Equal(CourierOperationState.Finished, (await _kit.OperationsAsync(courier))[^1].State);
    }

    /// <summary>
    /// The half hour counts from the first try that failed: after a long stop of the Worker a refusal is still tried again,
    /// also when recording the report had failed once before the stop.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterALongStopOfTheWorker_ARefusalIsStillTriedAgain(bool recordingFailedBefore)
    {
        var courier = await _kit.CourierAsync();
        var (orderId, package) = await _kit.OnTheRoadAsync(courier);
        await ReportAsync(_kit.Step(courier), package);
        if (recordingFailedBefore)
        {
            _kit.Clock.Advance(TimeSpan.FromMinutes(1));
            _databases.FailNextStatementContaining = "\"DeliveryEvents\"";
            Assert.Equal(0, await _kit.FinishReportsAsync());
            Assert.NotNull(Assert.Single(await _kit.OperationsAsync(courier)).FailingSince);
        }

        _kit.Clock.Advance(TimeSpan.FromHours(2));
        _kit.TrendyolGo.FailNext(ScriptedPlatform.Refused);

        Assert.Equal(0, await _kit.FinishReportsAsync());
        _kit.Clock.Advance(CourierReportFinisher.RetryAfter);
        Assert.Equal(1, await _kit.FinishReportsAsync());

        Assert.Equal(OrderStatus.Delivered, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
        Assert.Equal(["left", "delivered", "delivered"], _kit.TrendyolGo.CallsFor(orderId));
    }

    /// <summary>An error inside Wasla before the call, here a connection that cannot be read, has the same end as a refusal.</summary>
    [Fact]
    public async Task AnErrorThatStays_EndsAfterHalfAnHourToo()
    {
        var courier = await _kit.CourierAsync();
        var (orderId, package) = await _kit.OnTheRoadAsync(courier);
        await ReportAsync(_kit.Step(courier), package);
        var tries = 0;
        _databases.FailWith = () =>
        {
            tries++;
            _databases.FailNextStatementContaining = "FROM \"PlatformConnections\"";
            return new InvalidOperationException("simulated");
        };
        _databases.FailNextStatementContaining = "FROM \"PlatformConnections\"";

        for (var minute = 0; minute < 90; minute++)
        {
            _kit.Clock.Advance(TimeSpan.FromMinutes(1));
            await _kit.FinishReportsAsync();
        }

        _databases.FailNextStatementContaining = null;
        Assert.InRange(tries, 30, 31);
        Assert.Equal(["left"], _kit.TrendyolGo.CallsFor(orderId));
        Assert.Equal((DeliveryStatus.Delivered, OrderStatus.OnTheWay), ((await _kit.ReadDeliveryAsync(package)).Status, (await _kit.ReadOrderAsync(orderId)).InternalStatus));
        Assert.Equal(CourierOperationState.Finished, Assert.Single(await _kit.OperationsAsync(courier)).State);
    }

    /// <summary>A report that cannot be written into its delivery does not keep the package for ever: the courier can report again.</summary>
    [Fact]
    public async Task AReportThatCannotBeRecorded_GivesThePackageBackAfterHalfAnHour()
    {
        var courier = await _kit.CourierAsync();
        var (orderId, package) = await _kit.OnTheRoadAsync(courier);
        await ReportAsync(_kit.Step(courier), package);
        Assert.Equal(CourierStepOutcome.AlreadyReported, (await ReportAsync(_kit.Step(courier), package)).Outcome);

        for (var minute = 0; minute < 32; minute++)
        {
            _kit.Clock.Advance(TimeSpan.FromMinutes(1));
            _databases.FailNextStatementContaining = "\"DeliveryEvents\"";
            await _kit.FinishReportsAsync();
        }

        _databases.FailNextStatementContaining = null;
        Assert.Equal(DeliveryStatus.OnTheWay, (await _kit.ReadDeliveryAsync(package)).Status);
        Assert.Equal(CourierOperationState.Overtaken, (await _kit.OperationsAsync(courier))[0].State);
        await ReportAndFinishAsync(courier, package);
        Assert.Equal(OrderStatus.Delivered, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
    }

    /// <summary>The platform did not answer. It may have taken the report, so nothing is sent again.</summary>
    [Fact]
    public async Task APlatformThatDoesNotAnswer_IsNeverToldTwice()
    {
        var courier = await _kit.CourierAsync();
        var (orderId, package) = await _kit.OnTheRoadAsync(courier);
        _kit.TrendyolGo.FailNext(ScriptedPlatform.NoAnswer);

        await ReportAndFinishAsync(courier, package);
        _kit.Clock.Advance(TimeSpan.FromHours(1));
        await _kit.FinishReportsAsync();

        Assert.Equal(["left", "delivered"], _kit.TrendyolGo.CallsFor(orderId));
        Assert.Equal(CourierOperationState.Finished, Assert.Single(await _kit.OperationsAsync(courier)).State);
    }

    /// <summary>Of three packages one is refused and one unanswered. The courier tries the refused one again, or leaves it behind.</summary>
    [Fact]
    public async Task ATrip_IsDecidedPackageByPackage()
    {
        var courier = await _kit.CourierAsync();
        var packages = new List<Guid>();
        for (var i = 0; i < 3; i++)
            packages.Add(await _kit.AssignAsync(courier, await _kit.OrderAsync()));
        _kit.TrendyolGo.FailNext(null);
        _kit.TrendyolGo.FailNext(ScriptedPlatform.Refused);
        _kit.TrendyolGo.FailNext(ScriptedPlatform.NoAnswer);

        var trip = await _kit.Steps().StartTripAsync(_kit.Step(courier), packages, Ct);

        Assert.Equal(
            [DeliveryOutcome.Done, DeliveryOutcome.PlatformRefused, DeliveryOutcome.DoneWithoutPlatformAnswer],
            trip.Packages!.Select(p => p.Outcome));
        Assert.True((await PackageAsync(courier, packages[1]))!.DepartureRefused);
        Assert.Equal(
            CourierStepOutcome.Accepted,
            (await _kit.Steps().RefuseAsync(_kit.Step(courier), packages[1], DeliveryRefusalReason.PlatformRefused, Ct)).Outcome);
    }

    [Fact]
    public async Task AReasonThatDoesNotApply_IsRefused()
    {
        var courier = await _kit.CourierAsync();
        var given = await _kit.AssignAsync(courier, await _kit.OrderAsync());
        var (_, onTheRoad) = await _kit.OnTheRoadAsync(courier);

        Assert.Equal(CourierStepOutcome.ReasonNotAllowed, (await _kit.Steps().RefuseAsync(_kit.Step(courier), given, DeliveryRefusalReason.PlatformRefused, Ct)).Outcome);
        Assert.Equal(CourierStepOutcome.ReasonNotAllowed, (await _kit.Steps().ReportUndeliveredAsync(_kit.Step(courier), onTheRoad, UndeliveredReason.CourierRemoved, Ct)).Outcome);
    }

    // ---- Whose package -------------------------------------------------------------------------------------------------

    /// <summary>Another courier's package is not there, for reading and for every step, and nothing of it is stored.</summary>
    [Fact]
    public async Task AnotherCouriersPackage_IsNotFound()
    {
        var (courier, stranger) = (await _kit.CourierAsync("Emre Örnek"), await _kit.CourierAsync("Okan Örnek"));
        var given = await _kit.AssignAsync(courier, await _kit.OrderAsync());
        var (_, onTheRoad) = await _kit.OnTheRoadAsync(courier);
        var report = _kit.Step(courier);
        await ReportAsync(report, onTheRoad);

        Assert.Null(await PackageAsync(stranger, given));
        Assert.Empty((await _kit.PhoneReader().GetRoundAsync(_kit.Phone(stranger), Ct)).Packages);
        Assert.Equal(CourierStepOutcome.NotFound, (await _kit.Steps().RefuseAsync(_kit.Step(stranger), given, DeliveryRefusalReason.NotAvailableNow, Ct)).Outcome);
        Assert.Equal(CourierStepOutcome.NotFound, (await ReportAsync(_kit.Step(stranger), onTheRoad)).Outcome);
        Assert.Equal(CourierStepOutcome.NotFound, (await _kit.Steps().UndoAsync(_kit.Step(stranger), onTheRoad, report.OperationId, Ct)).Outcome);
        Assert.Equal(CourierStepOutcome.NotFound, (await _kit.Steps().StartTripAsync(_kit.Step(stranger), [given, Guid.NewGuid()], Ct)).Outcome);
        Assert.Empty(await _kit.OperationsAsync(stranger));

        // Beside a package of their own it is answered as not there, and their own one leaves.
        var own = await _kit.AssignAsync(stranger, await _kit.OrderAsync());
        Assert.Equal(
            [new(own, DeliveryOutcome.Done), new(given, DeliveryOutcome.NotFound)],
            (await _kit.Steps().StartTripAsync(_kit.Step(stranger), [own, given], Ct)).Packages!);

        Assert.Equal(DeliveryStatus.Assigned, (await _kit.ReadDeliveryAsync(given)).Status);
        Assert.Equal(CourierOperationState.Waiting, Assert.Single(await _kit.OperationsAsync(courier)).State);
    }

    /// <summary>Numbers a phone made up are answered and not stored, also beside an old package of the courier's own.</summary>
    [Fact]
    public async Task MadeUpPackages_AreAnswered_AndNotStored()
    {
        var courier = await _kit.CourierAsync();
        var (_, old) = await _kit.OnTheRoadAsync(courier);
        await ReportAndFinishAsync(courier, old);
        var madeUp = Enumerable.Range(0, 49).Select(_ => Guid.NewGuid()).ToList();
        var step = _kit.Step(courier);

        var first = await _kit.Steps().StartTripAsync(step, [madeUp[0], old, .. madeUp.Skip(1)], Ct);

        Assert.Equal(CourierStepOutcome.Accepted, first.Outcome);
        Assert.Equal([madeUp[0], old, .. madeUp.Skip(1)], first.Packages!.Select(p => p.DeliveryId));
        Assert.All(first.Packages!, p => Assert.Equal(p.DeliveryId == old ? DeliveryOutcome.InvalidStatus : DeliveryOutcome.NotFound, p.Outcome));
        var stored = (await _kit.OperationsAsync(courier))[^1].Packages!;
        Assert.Contains(old.ToString(), stored);
        Assert.True(stored.Length < 100, stored);

        _kit.Clock.Advance(TimeSpan.FromHours(5));
        Assert.Equal(first.Packages, (await _kit.Steps().StartTripAsync(step, [madeUp[0], old, .. madeUp.Skip(1)], Ct)).Packages);
    }

    // ---- What the phone shows --------------------------------------------------------------------------------------------

    /// <summary>The address as each platform sends it, and personal data only while the courier holds the package.</summary>
    [Fact]
    public async Task APackage_ShowsTheWayToTheCustomer_OnlyWhileItIsHeld()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync(FoodPlatform.Yemeksepeti);
        await ChangeOrderAsync(orderId, o =>
        {
            o.WaslaOrderNumber = 149;
            o.WaslaOrderNumberSequence = 1;
            o.ExternalOrderCode = "s9kt-2231-abcd";
            o.CustomerName = "  Deniz Ali Örnekoğlu ";
            o.CustomerPhone = "0850 000 00 00";
            o.CustomerCallCode = "418";
            o.CustomerNote = "Zili çalmayın";
            o.CustomerAddressStreet = "Deneme Sokağı";
            o.CustomerAddressHouseNumber = "12";
            o.CustomerAddressArea = "Kurgu Mahallesi";
            o.CustomerAddressLatitude = 36.8m;
            o.CustomerAddressLongitude = 34.6m;
            o.PaymentMethod = PaymentMethod.Cash;
            o.PaymentStatus = PaymentStatus.Pending;
            o.TotalAmount = 340m;
        });
        await using (var db = await _kit.OpenAsync())
        {
            db.OrderItems.AddRange(
                new OrderItem { OrderId = orderId, ProductName = "Lahmacun", Quantity = 4 }, new OrderItem { OrderId = orderId, ProductName = "Ayran", Quantity = 2 });
            await db.SaveChangesAsync(Ct);
        }

        var package = await _kit.AssignAsync(courier, orderId);

        var held = (await PackageAsync(courier, package))!;
        Assert.Equal(("149", 6, FoodPlatform.Yemeksepeti), (held.Number, held.ItemCount, held.Platform));
        Assert.Equal(["s9kt-2231-abcd"], held.PlatformCodes);
        Assert.Equal(new CourierPayment(true, PaymentMethod.Cash, 340m, null, null, null), held.Payment);
        Assert.Equal(("Deniz Ö.", "0850 000 00 00", "418", "Zili çalmayın"), (held.Customer!.Name, held.Customer.Phone, held.Customer.CallCode, held.Customer.Note));
        var address = held.Customer.Address;
        Assert.Equal(("Deneme Sokağı 1", "Deneme Sokağı", "12", "Kurgu Mahallesi"), (address.Text, address.Street, address.HouseNumber, address.Area));
        Assert.Equal((36.8m, 34.6m), (address.Latitude, address.Longitude));
        Assert.Null(held.End);

        await _kit.Steps().StartTripAsync(_kit.Step(courier), [package], Ct);
        var report = _kit.Step(courier);
        await _kit.Steps().DeliverAsync(report, package, DeliveryRecipient.Customer, Ct);
        var waiting = (await PackageAsync(courier, package))!;
        Assert.Equal((DeliveryStatus.OnTheWay, report.OperationId, true), (waiting.Status, waiting.Report!.OperationId, waiting.Report.Delivered));
        Assert.NotNull(waiting.Customer);

        _kit.Clock.Advance(TimeSpan.FromSeconds(10));
        await _kit.FinishReportsAsync();
        var round = await _kit.PhoneReader().GetRoundAsync(_kit.Phone(courier), Ct);
        var ended = Assert.Single(round.Packages);
        Assert.NotNull(round.Trip!.EndedAtUtc);
        Assert.Equal((DeliveryStatus.Delivered, DeliveryActorKind.Courier, DeliveryRecipient.Customer), (ended.Status, ended.End!.By, ended.End.Recipient));
        Assert.Equal(340m, ended.Payment.Amount);
        Assert.Null(ended.Customer);
        Assert.Null(ended.Report);
    }

    /// <summary>The restaurant's own order page: the customer said what they will hand over, and the courier brings the change.</summary>
    [Theory]
    [InlineData(PaymentMethod.Cash, 400, OrderItemRemovalState.Accepted, 340, 60)]
    [InlineData(PaymentMethod.Cash, 340, null, 340, 0)]
    [InlineData(PaymentMethod.Cash, 300, null, 340, null)]
    [InlineData(PaymentMethod.Cash, null, null, 340, null)]
    [InlineData(PaymentMethod.CreditCard, 400, null, 340, null)]
    // The platform took products out and did not say what the order costs now: the receipt has no total either.
    [InlineData(PaymentMethod.Cash, 400, OrderItemRemovalState.AmountsUnknown, null, null)]
    public async Task ThePayment_NamesTheTotalOfTheReceipt_AndTheChangeToBring(
        PaymentMethod method, int? given, OrderItemRemovalState? removal, int? amount, int? change)
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync(FoodPlatform.OwnChannel);
        await ChangeOrderAsync(orderId, o =>
        {
            (o.PaymentMethod, o.PaymentStatus, o.TotalAmount) = (method, PaymentStatus.Pending, 340m);
            (o.CashGiven, o.ItemRemovalState) = (given, removal);
        });
        var package = await _kit.AssignAsync(courier, orderId);

        var held = (await PackageAsync(courier, package))!.Payment;

        Assert.Equal(new CourierPayment(true, method, amount, null, null, change is { } coins ? new CashHandover(given!.Value, coins) : null), held);
    }

    /// <summary>A meal card of the restaurant's own page has a brand, and nobody asked for card or code.</summary>
    [Fact]
    public async Task AMealCardOfTheOwnPage_IsNamed()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync(FoodPlatform.OwnChannel);
        await ChangeOrderAsync(orderId, o =>
        {
            (o.PaymentMethod, o.PaymentStatus, o.MealCardBrand) = (PaymentMethod.MealCard, PaymentStatus.Pending, MealCardBrand.Multinet);
            o.TotalAmount = 340m;
        });

        var payment = (await PackageAsync(courier, await _kit.AssignAsync(courier, orderId)))!.Payment;

        Assert.Equal(new CourierPayment(true, PaymentMethod.MealCard, 340m, MealCardBrand.Multinet, null, null), payment);
    }

    /// <summary>What the customer said about their money goes with their name and address.</summary>
    [Fact]
    public async Task TheCashOfTheCustomer_IsNotShown_AfterTheEnd()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync(FoodPlatform.OwnChannel);
        await ChangeOrderAsync(orderId, o => (o.PaymentMethod, o.PaymentStatus, o.TotalAmount, o.CashGiven) = (PaymentMethod.Cash, PaymentStatus.Pending, 340m, 400m));
        var package = await _kit.AssignAsync(courier, orderId);
        Assert.NotNull((await PackageAsync(courier, package))!.Payment.Cash);

        await _kit.Steps().RefuseAsync(_kit.Step(courier), package, DeliveryRefusalReason.OnAnotherDelivery, Ct);

        Assert.Equal(new CourierPayment(true, PaymentMethod.Cash, 340m, null, null, null), (await PackageAsync(courier, package))!.Payment);
    }

    /// <summary>Trendyol Go sends one text. It is passed on as it is and never split.</summary>
    [Fact]
    public async Task AnAddressSentAsOneText_IsNotSplit()
    {
        var courier = await _kit.CourierAsync();
        var orderId = await _kit.OrderAsync();
        await ChangeOrderAsync(orderId, o => o.CustomerAddress = " Deneme Cad. No:12 D:4 Kurgu ");

        var address = (await PackageAsync(courier, await _kit.AssignAsync(courier, orderId)))!.Customer!.Address;

        Assert.Equal("Deneme Cad. No:12 D:4 Kurgu", address.Text);
        Assert.Equal((null, null, null, null), (address.Street, address.HouseNumber, address.Floor, address.Flat));
    }

    /// <summary>Given, then on the road, then ended. The last trip leaves the phone after twelve hours.</summary>
    [Fact]
    public async Task TheRound_HoldsTheCurrentTrip()
    {
        var courier = await _kit.CourierAsync();
        var (_, delivered) = await _kit.OnTheRoadAsync(courier);
        var (_, onTheRoad) = await _kit.OnTheRoadAsync(courier);
        var given = await _kit.AssignAsync(courier, await _kit.OrderAsync());
        await ReportAndFinishAsync(courier, delivered);

        var round = await _kit.PhoneReader().GetRoundAsync(_kit.Phone(courier), Ct);
        Assert.Equal([given, onTheRoad, delivered], round.Packages.Select(p => p.Id));
        Assert.Null(round.Trip!.EndedAtUtc);

        await ReportAndFinishAsync(courier, onTheRoad);
        round = await _kit.PhoneReader().GetRoundAsync(_kit.Phone(courier), Ct);
        Assert.Equal([given, delivered, onTheRoad], round.Packages.Select(p => p.Id));
        Assert.NotNull(round.Trip!.EndedAtUtc);

        _kit.Clock.Advance(CourierLimits.EndedTripShownFor + TimeSpan.FromMinutes(1));
        round = await _kit.PhoneReader().GetRoundAsync(_kit.Phone(courier), Ct);
        Assert.Equal((null, given), (round.Trip, Assert.Single(round.Packages).Id));
    }

    [Theory]
    [InlineData("Deniz Örnek", "Deniz Ö.")]
    [InlineData("Deniz", "Deniz")]
    [InlineData("  Ada  Su   İnci ", "Ada İ.")]
    [InlineData("D*** Ö***", "D*** Ö.")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void TheShortName_KeepsTheFirstNameAndOneLetter(string? name, string expected) =>
        Assert.Equal(expected, CustomerShortName.For(name));

    // ---- The Worker ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// While every package is closed the Worker opens no tenant's database. A package closed today may still have reports
    /// that were accepted while it was open.
    /// </summary>
    [Theory]
    [InlineData(CourierPackage.Closed, false, false)]
    [InlineData(CourierPackage.Open, false, true)]
    [InlineData((CourierPackage)2, false, true)] // A retired second level counts as open.
    [InlineData(CourierPackage.Closed, true, true)]
    public async Task TheWorker_OpensOnlyTheTenantsWithAPackage(CourierPackage package, bool closedToday, bool opened)
    {
        using var centralDatabase = new CentralTestDatabase();
        var central = new CourierTestKit(_kit, _ => centralDatabase.CreateContext());
        await central.OpenPackageAsync(closedToday ? CourierPackage.Open : package);
        if (closedToday)
        {
            await using var db = central.OpenCentral();
            await new CourierPackageService(db, _kit.Clock, NullLogger<CourierPackageService>.Instance)
                .SetAsync(_kit.TenantId, CourierPackage.Closed, CourierPackageActor.CentralAdmin(Guid.NewGuid()), Ct);
        }

        var tenants = new CountingDatabases(_kit.Databases("worker"));
        await using var services = WorkerServices(centralDatabase, tenants);

        await Worker(services).RunRoundAsync(Ct);

        Assert.Equal(opened ? [_kit.TenantId] : [], tenants.Opened.Distinct());
    }

    /// <summary>
    /// Trendyol Go does not answer one restaurant. The round ends all the same, with every due report recorded and the
    /// other restaurant's order finished, and so does the next one. Only the calls of the first restaurant wait, and each is
    /// made once.
    /// </summary>
    [Fact]
    public async Task APlatformThatHoldsOneRestaurant_HoldsUpNoOther()
    {
        using var centralDatabase = new CentralTestDatabase();
        var central = new CourierTestKit(_kit, _ => centralDatabase.CreateContext());
        var neighbour = new DeliveryTestKit(_databases) { Clock = _kit.Clock };
        await central.OpenPackageAsync();
        await central.OpenPackageAsync(tenantId: neighbour.TenantId);
        await using var services = WorkerServices(centralDatabase, _kit.Databases("worker"));
        var worker = Worker(services);
        var (courier, neighbours) = (await _kit.CourierAsync(), await neighbour.CourierAsync());
        var (held, heldPackage) = await _kit.OnTheRoadAsync(courier);
        var (behind, behindPackage) = await _kit.OnTheRoadAsync(courier);
        var (first, firstPackage) = await neighbour.OnTheRoadAsync(neighbours, FoodPlatform.Yemeksepeti);
        var (second, secondPackage) = await neighbour.OnTheRoadAsync(neighbours, FoodPlatform.Yemeksepeti);
        var asked = _kit.TrendyolGo.Hold();

        await RoundAsync(heldPackage, firstPackage);
        await asked.WaitAsync(Deadline, Ct);
        Assert.Equal(OrderStatus.Delivered, (await neighbour.ReadOrderAsync(first)).InternalStatus);

        await RoundAsync(behindPackage, secondPackage);
        Assert.Equal(OrderStatus.Delivered, (await neighbour.ReadOrderAsync(second)).InternalStatus);
        Assert.Equal((OrderStatus.OnTheWay, OrderStatus.OnTheWay), ((await _kit.ReadOrderAsync(held)).InternalStatus, (await _kit.ReadOrderAsync(behind)).InternalStatus));
        Assert.Equal(["left"], _kit.TrendyolGo.CallsFor(behind));

        _kit.TrendyolGo.Release();
        await worker.Telling(_kit.TenantId).WaitAsync(Deadline, Ct);
        await worker.RunRoundAsync(Ct).WaitAsync(Deadline, Ct);
        await worker.Telling(_kit.TenantId).WaitAsync(Deadline, Ct);
        foreach (var orderId in new[] { held, behind })
        {
            Assert.Equal(OrderStatus.Delivered, (await _kit.ReadOrderAsync(orderId)).InternalStatus);
            Assert.Equal(["left", "delivered"], _kit.TrendyolGo.CallsFor(orderId));
        }

        async Task RoundAsync(Guid mine, Guid theirs)
        {
            await _kit.Steps().DeliverAsync(_kit.Step(courier), mine, DeliveryRecipient.Customer, Ct);
            await neighbour.Steps().DeliverAsync(neighbour.Step(neighbours), theirs, DeliveryRecipient.Customer, Ct);
            _kit.Clock.Advance(CourierLimits.UndoTime);
            await worker.RunRoundAsync(Ct).WaitAsync(Deadline, Ct);
            await worker.Telling(neighbour.TenantId).WaitAsync(Deadline, Ct);
            Assert.Equal(DeliveryStatus.Delivered, (await _kit.ReadDeliveryAsync(mine)).Status);
            Assert.Equal(DeliveryStatus.Delivered, (await neighbour.ReadDeliveryAsync(theirs)).Status);
        }
    }

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private ServiceProvider WorkerServices(CentralTestDatabase central, ITenantDbContextFactory tenants) => new ServiceCollection()
        .AddScoped(_ => central.CreateContext())
        .AddScoped(_ => new CourierReportFinisher(tenants, _kit.Deliveries("worker"), _kit.Clock, NullLogger<CourierReportFinisher>.Instance))
        .BuildServiceProvider();

    private CourierReportWorker Worker(ServiceProvider services) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), _kit.Clock, NullLogger<CourierReportWorker>.Instance);

    private sealed class CountingDatabases(ITenantDbContextFactory inner) : ITenantDbContextFactory
    {
        public List<Guid> Opened { get; } = [];

        public Task<TenantDbContext> CreateAsync(Guid tenantId, CancellationToken ct)
        {
            Opened.Add(tenantId);
            return inner.CreateAsync(tenantId, ct);
        }
    }

    private Task<CourierStepResult> ReportAsync(CourierStep step, Guid package, bool delivered = true) => delivered
        ? _kit.Steps().DeliverAsync(step, package, DeliveryRecipient.Customer, Ct)
        : _kit.Steps().ReportUndeliveredAsync(step, package, UndeliveredReason.AddressNotFound, Ct);

    private async Task ReportAndFinishAsync(Guid courier, Guid package)
    {
        Assert.Equal(CourierStepOutcome.Accepted, (await ReportAsync(_kit.Step(courier), package)).Outcome);
        _kit.Clock.Advance(CourierLimits.UndoTime);
        await _kit.FinishReportsAsync();
    }

    private Task<CarriedPackage?> PackageAsync(Guid courier, Guid package) => _kit.PhoneReader().FindPackageAsync(_kit.Phone(courier), package, Ct);

    private async Task ChangeOrderAsync(Guid orderId, Action<Order> change)
    {
        await using var db = await _kit.OpenAsync();
        change(await db.Orders.SingleAsync(o => o.Id == orderId, Ct));
        await db.SaveChangesAsync(Ct);
    }
}
