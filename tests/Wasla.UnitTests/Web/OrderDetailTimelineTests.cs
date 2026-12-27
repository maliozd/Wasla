using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Enums;
using Wasla.Web.Models.Orders;
using Xunit;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The steps and history of the order details page (WAS-348), built from what the order stores (owner's decision of
/// 2026-12-24, option A: a time only where the order has one) and who reports each step after Ready
/// (<c>OrderDeliveryPolicy</c>).
/// </summary>
public sealed class OrderDetailTimelineTests
{
    private static readonly DateTime Placed = new(2026, 12, 24, 11, 32, 0, DateTimeKind.Utc);

    [Fact]
    public void ANewCourierOrder_WaitsForApproval_AndEndsAtTheCourierPickupThePlatformReports()
    {
        var steps = OrderDetailTimeline.Steps(Order(OrderStatus.New));

        Assert.Equal(
            [OrderDetailStepKind.Placed, OrderDetailStepKind.Received, OrderDetailStepKind.Approval, OrderDetailStepKind.Preparing, OrderDetailStepKind.Ready, OrderDetailStepKind.HandedToCourier],
            steps.Select(s => s.Kind));
        Assert.Equal((OrderDetailStepState.Done, Placed), (steps[0].State, steps[0].AtUtc!.Value));
        Assert.Equal((OrderDetailStepState.Current, OrderDetailStepNote.Now), (steps[2].State, steps[2].Note));
        Assert.Null(steps[2].AtUtc);
        // Approving starts preparation, so Ready is not yet the restaurant's next step.
        Assert.Equal(OrderDetailStepNote.None, steps[4].Note);
        Assert.Equal((OrderDetailStepState.Upcoming, OrderDetailStepNote.PlatformReports), (steps[5].State, steps[5].Note));
        Assert.Equal(OrderDetailIdleReason.None, OrderDetailTimeline.IdleReason(Order(OrderStatus.New)));
    }

    [Fact]
    public void APreparingOrder_ShowsTheStoredAcceptTime_AndNoTimeForPreparing()
    {
        var order = Order(OrderStatus.Preparing);
        var steps = OrderDetailTimeline.Steps(order);

        var approval = steps.Single(s => s.Kind == OrderDetailStepKind.Approval);
        Assert.Equal((OrderDetailStepState.Done, order.AcceptedAtUtc), (approval.State, approval.AtUtc));
        var preparing = steps.Single(s => s.Kind == OrderDetailStepKind.Preparing);
        Assert.Equal((OrderDetailStepState.Current, (DateTime?)null), (preparing.State, preparing.AtUtc));
        Assert.Equal(OrderDetailStepNote.YouMark, steps.Single(s => s.Kind == OrderDetailStepKind.Ready).Note);
    }

    [Fact]
    public void AnOrderOnTheWay_IsReportedByThePlatform_AndListsDeliveryNext()
    {
        var order = Order(OrderStatus.OnTheWay);
        var steps = OrderDetailTimeline.Steps(order);

        Assert.Equal((OrderDetailStepState.Done, (DateTime?)null), (steps.Single(s => s.Kind == OrderDetailStepKind.Ready).State, steps.Single(s => s.Kind == OrderDetailStepKind.Ready).AtUtc));
        var courier = steps.Single(s => s.Kind == OrderDetailStepKind.HandedToCourier);
        Assert.Equal((OrderDetailStepState.Current, OrderDetailStepNote.PlatformReported), (courier.State, courier.Note));
        var delivered = steps.Single(s => s.Kind == OrderDetailStepKind.Delivered);
        Assert.Equal((OrderDetailStepState.Upcoming, OrderDetailStepNote.PlatformReports), (delivered.State, delivered.Note));
        Assert.Equal(OrderDetailIdleReason.PlatformReportsCourier, OrderDetailTimeline.IdleReason(order));
    }

    [Fact]
    public void ADeliveredOrder_HasNoCurrentStep_AndShowsTheStoredDeliveryTime()
    {
        var order = Order(OrderStatus.Delivered);
        order.DeliveredAtUtc = Placed.AddMinutes(35);
        var steps = OrderDetailTimeline.Steps(order);

        Assert.All(steps, s => Assert.Equal(OrderDetailStepState.Done, s.State));
        Assert.Equal(order.DeliveredAtUtc, steps[^1].AtUtc);
        Assert.Null(OrderDetailTimeline.Current(steps));
        Assert.Equal(OrderDetailIdleReason.Delivered, OrderDetailTimeline.IdleReason(order));
    }

    // Both current platforms take the restaurant's pickup completion (WAS-320, WAS-315).
    [Theory]
    [InlineData(FoodPlatform.TrendyolYemek)]
    [InlineData(FoodPlatform.Yemeksepeti)]
    public void AReadyPickup_WaitsForTheCustomer_AndTheRestaurantMarksTheHandover(FoodPlatform platform)
    {
        var order = Order(OrderStatus.ReadyForPickup, platform);
        order.FulfillmentMode = OrderFulfillmentMode.CustomerPickup;
        var steps = OrderDetailTimeline.Steps(order);

        Assert.DoesNotContain(steps, s => s.Kind is OrderDetailStepKind.HandedToCourier or OrderDetailStepKind.Delivered);
        var ready = steps.Single(s => s.Kind == OrderDetailStepKind.Ready);
        Assert.Equal((OrderDetailStepState.Current, OrderDetailStepNote.WaitingForCustomer), (ready.State, ready.Note));
        Assert.Equal(OrderDetailStepNote.YouMark, steps[^1].Note);
        Assert.Equal(OrderDetailStepKind.HandedToCustomer, steps[^1].Kind);
        Assert.Equal(OrderDetailIdleReason.None, OrderDetailTimeline.IdleReason(order));
    }

    /// <summary>A platform that reports a pickup on the way: that is the current step, and the handover the next one.</summary>
    [Fact]
    public void APickupReportedOnTheWay_HasOneCurrentStep_AndADifferentNextOne()
    {
        var order = Order(OrderStatus.OnTheWay);
        order.FulfillmentMode = OrderFulfillmentMode.CustomerPickup;
        var screen = new OrderDetailScreenModel(order, canManageOrders: true, canManualPrint: true);

        Assert.Equal((OrderDetailStepKind.HandedToCourier, OrderDetailStepState.Current), (screen.MainStep.Kind, screen.MainStep.State));
        Assert.Single(screen.Steps, s => s.State == OrderDetailStepState.Current);
        Assert.Equal(OrderDetailStepKind.HandedToCustomer, screen.NextStep?.Kind);

        order.Status = OrderStatus.Delivered;
        Assert.DoesNotContain(OrderDetailTimeline.Steps(order), s => s.Kind == OrderDetailStepKind.HandedToCourier);
    }

    // WAS-319: the details name the platform only where the platform reports the next step; elsewhere the button stands.
    [Theory]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.RestaurantCourier, OrderStatus.ReadyForPickup, OrderDetailIdleReason.None)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.RestaurantCourier, OrderStatus.OnTheWay, OrderDetailIdleReason.None)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.PlatformCourier, OrderStatus.ReadyForPickup, OrderDetailIdleReason.PlatformReportsCourier)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.PlatformCourier, OrderStatus.OnTheWay, OrderDetailIdleReason.None)]
    [InlineData(FoodPlatform.TrendyolYemek, OrderFulfillmentMode.RestaurantCourier, OrderStatus.ReadyForPickup, OrderDetailIdleReason.None)]
    [InlineData(FoodPlatform.TrendyolYemek, OrderFulfillmentMode.RestaurantCourier, OrderStatus.OnTheWay, OrderDetailIdleReason.None)]
    [InlineData(FoodPlatform.TrendyolYemek, OrderFulfillmentMode.PlatformCourier, OrderStatus.OnTheWay, OrderDetailIdleReason.PlatformReportsCourier)]
    [InlineData(FoodPlatform.TrendyolYemek, OrderFulfillmentMode.CustomerPickup, OrderStatus.OnTheWay, OrderDetailIdleReason.PlatformReportsPickup)]
    public void AfterReady_TheIdleReasonNamesThePlatform_OnlyWhereItReportsTheStep(
        FoodPlatform platform, OrderFulfillmentMode mode, OrderStatus status, OrderDetailIdleReason expected)
    {
        var order = Order(status, platform);
        order.FulfillmentMode = mode;

        Assert.Equal(expected, OrderDetailTimeline.IdleReason(order));
    }

    [Fact]
    public void ACancelledOrder_ListsOnlyWhatItReached_ThenTheCancellationWithItsTime()
    {
        var order = Order(OrderStatus.Cancelled);
        order.CancelledAtUtc = Placed.AddMinutes(8);
        var steps = OrderDetailTimeline.Steps(order);

        Assert.Equal([OrderDetailStepKind.Placed, OrderDetailStepKind.Received, OrderDetailStepKind.Approval, OrderDetailStepKind.Cancelled], steps.Select(s => s.Kind));
        Assert.Equal((OrderDetailStepState.Ended, order.CancelledAtUtc), (steps[^1].State, steps[^1].AtUtc));
        Assert.Equal(steps[^1], OrderDetailTimeline.Current(steps));
        Assert.Equal(OrderDetailIdleReason.Cancelled, OrderDetailTimeline.IdleReason(order));

        // Rejected before approval: no Approval step.
        order.AcceptedAtUtc = null;
        Assert.DoesNotContain(OrderDetailTimeline.Steps(order), s => s.Kind == OrderDetailStepKind.Approval);
    }

    [Fact]
    public void WithoutAPlatformTime_ThePlacedStepHasNone_AndThePathStartsAtTheArrivalInWasla()
    {
        var order = Order(OrderStatus.New);
        order.CreatedAtPlatformUtc = null;
        var placed = OrderDetailTimeline.Steps(order)[0];

        Assert.Null(placed.AtUtc);
        var first = OrderDetailTimeline.PathSteps(order)[0];
        Assert.Equal((OrderDetailStepKind.Received, order.ReceivedAtUtc), (first.Kind, first.AtUtc!.Value));
    }

    [Fact]
    public void History_MergesTimedStepsAndReceipts_NewestFirst_AndLeavesUntimedStepsOut()
    {
        var order = Order(OrderStatus.Preparing);
        var receipts = new[]
        {
            new OrderReceiptJobDto(Guid.NewGuid(), PrintJobStatus.Printed, Placed.AddMinutes(4), Placed.AddMinutes(5), Placed.AddMinutes(5)),
            new OrderReceiptJobDto(Guid.NewGuid(), PrintJobStatus.Failed, Placed.AddMinutes(2), Placed.AddMinutes(3), null)
        };

        var history = OrderDetailTimeline.History(OrderDetailTimeline.Steps(order), receipts);

        Assert.Equal(
            [(OrderDetailHistoryKind.Receipt, Placed.AddMinutes(5)), (OrderDetailHistoryKind.Receipt, Placed.AddMinutes(3)), (OrderDetailHistoryKind.Order, Placed.AddMinutes(1)), (OrderDetailHistoryKind.Order, Placed.AddSeconds(15)), (OrderDetailHistoryKind.Order, Placed)],
            history.Select(h => (h.Kind, h.AtUtc)));
        Assert.DoesNotContain(history, h => h.Step is OrderDetailStepKind.Preparing or OrderDetailStepKind.Ready);
    }

    [Theory]
    [InlineData(PrintJobStatus.Pending, 0)]
    [InlineData(PrintJobStatus.Printing, 2)]
    [InlineData(PrintJobStatus.Printed, 3)]
    [InlineData(PrintJobStatus.Failed, 2)]
    [InlineData(PrintJobStatus.Cancelled, 2)]
    public void AReceiptIsDatedWhenItReachedItsStatus(PrintJobStatus status, int minutes)
    {
        var job = new OrderReceiptJobDto(Guid.NewGuid(), status, Placed, Placed.AddMinutes(2), status == PrintJobStatus.Printed ? Placed.AddMinutes(3) : null);

        Assert.Equal(Placed.AddMinutes(minutes), OrderDetailTimeline.ReceiptTime(job));
    }

    /// <summary>The Focus panel has room for one arrival: the platform's order time, or Wasla's when there is none.</summary>
    [Fact]
    public void TheLiveSteps_NameTheArrivalOnce_WithTheTimeThatIsKnown()
    {
        var order = Order(OrderStatus.Preparing);
        Assert.Equal(
            [OrderDetailStepKind.Placed, OrderDetailStepKind.Approval, OrderDetailStepKind.Preparing, OrderDetailStepKind.Ready, OrderDetailStepKind.HandedToCourier],
            OrderDetailTimeline.LiveSteps(order).Take(5).Select(s => s.Kind));
        Assert.Equal(Placed, OrderDetailTimeline.LiveSteps(order)[0].AtUtc);

        order.CreatedAtPlatformUtc = null;
        var received = OrderDetailTimeline.LiveSteps(order);
        Assert.Equal((OrderDetailStepKind.Received, order.ReceivedAtUtc), (received[0].Kind, received[0].AtUtc));
        Assert.DoesNotContain(received, s => s.Kind == OrderDetailStepKind.Placed);
    }

    /// <summary>
    /// WAS-319: the restaurant's own steps are named as the restaurant's; an order the platform's courier carries keeps the
    /// platform's.
    /// </summary>
    [Theory]
    [InlineData(FoodPlatform.TrendyolYemek, OrderFulfillmentMode.RestaurantCourier, OrderDetailStepNote.YouMark, OrderDetailStepNote.Now, OrderDetailStepNote.YouMark)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.RestaurantCourier, OrderDetailStepNote.YouMark, OrderDetailStepNote.Now, OrderDetailStepNote.YouMark)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderFulfillmentMode.PlatformCourier, OrderDetailStepNote.PlatformReports, OrderDetailStepNote.PlatformReported, OrderDetailStepNote.YouMark)]
    [InlineData(FoodPlatform.TrendyolYemek, OrderFulfillmentMode.PlatformCourier, OrderDetailStepNote.PlatformReports, OrderDetailStepNote.PlatformReported, OrderDetailStepNote.PlatformReports)]
    public void TheCourierSteps_NameWhoReportsThem(FoodPlatform platform, OrderFulfillmentMode mode, OrderDetailStepNote next, OrderDetailStepNote left, OrderDetailStepNote delivery)
    {
        var ready = Order(OrderStatus.ReadyForPickup, platform);
        var onTheWay = Order(OrderStatus.OnTheWay, platform);
        ready.FulfillmentMode = onTheWay.FulfillmentMode = mode;

        Assert.Equal(next, OrderDetailTimeline.LiveSteps(ready)[^1].Note);
        Assert.Equal([left, delivery], OrderDetailTimeline.LiveSteps(onTheWay).TakeLast(2).Select(s => s.Note));
    }

    /// <summary>The own courier's departure is the restaurant's next step only once the order is ready.</summary>
    [Fact]
    public void APreparingOwnCourierOrder_NamesNobodyForTheDeparture()
    {
        var order = Order(OrderStatus.Preparing);
        order.FulfillmentMode = OrderFulfillmentMode.RestaurantCourier;
        var steps = OrderDetailTimeline.LiveSteps(order);

        Assert.Equal((OrderDetailStepKind.HandedToCourier, OrderDetailStepNote.None), (steps[^1].Kind, steps[^1].Note));
        Assert.Equal(OrderDetailStepNote.YouMark, steps[^2].Note);
    }

    private static OrderDetailViewModel Order(OrderStatus status, FoodPlatform platform = FoodPlatform.TrendyolYemek) => new()
    {
        Id = Guid.NewGuid(),
        Platform = platform,
        Status = status,
        FulfillmentMode = OrderFulfillmentMode.PlatformCourier,
        CreatedAtPlatformUtc = Placed,
        OrderedAtUtc = Placed,
        ReceivedAtUtc = Placed.AddSeconds(15),
        AcceptedAtUtc = status == OrderStatus.New ? null : Placed.AddMinutes(1)
    };
}
