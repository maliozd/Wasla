using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.Web.Models.Orders;

/// <summary>A step of an order on its details (WAS-348).</summary>
public enum OrderDetailStepKind
{
    Placed,
    Received,
    Approval,
    Preparing,
    Ready,
    HandedToCourier,
    Delivered,
    HandedToCustomer,
    Cancelled,
    Failed
}

public enum OrderDetailStepState
{
    Done,
    Current,
    Upcoming,

    /// <summary>The order ended here without being completed: cancelled or failed.</summary>
    Ended
}

/// <summary>What a step says where it has no stored time.</summary>
public enum OrderDetailStepNote
{
    None,

    /// <summary>The current step: "Now".</summary>
    Now,

    /// <summary>A later step the platform reports.</summary>
    PlatformReports,

    /// <summary>The current step, reported by the platform (On the way).</summary>
    PlatformReported,

    /// <summary>The next step, which the restaurant marks.</summary>
    YouMark,

    /// <summary>A ready pickup: the customer has not collected it yet.</summary>
    WaitingForCustomer
}

/// <summary>One step: <see cref="AtUtc"/> is a time the order stores, never an estimate.</summary>
public sealed record OrderDetailStep(OrderDetailStepKind Kind, OrderDetailStepState State, DateTime? AtUtc, OrderDetailStepNote Note)
{
    /// <summary>The order was placed on the restaurant's own channel, so its arrival names no platform (WAS-414).</summary>
    public bool OnOwnChannel { get; init; }

    /// <summary>The order was cancelled because nobody answered it in time (WAS-417).</summary>
    public bool NotAnswered { get; init; }
}

/// <summary>Why an order's action bar has no lifecycle action (WAS-348).</summary>
public enum OrderDetailIdleReason
{
    None,
    Cancelled,

    /// <summary>Cancelled because nobody answered it in time.</summary>
    NotAnswered,
    Delivered,

    /// <summary>The platform reports the courier's pickup and the delivery.</summary>
    PlatformReportsCourier,

    /// <summary>The platform reports that the customer collected the pickup.</summary>
    PlatformReportsPickup
}

public enum OrderDetailHistoryKind
{
    Order,
    Receipt
}

/// <summary>An entry of the order's history panel: a step with a stored time, or a receipt job.</summary>
public sealed record OrderDetailHistoryEntry(
    OrderDetailHistoryKind Kind,
    DateTime AtUtc,
    OrderDetailStepKind? Step,
    PrintJobStatus? ReceiptStatus)
{
    /// <inheritdoc cref="OrderReceiptJobDto.OrderEndedAs"/>
    public OrderStatus? OrderEndedAs { get; init; }
}

/// <summary>
/// The steps and the history of an order's details (WAS-348). Built only from what the order and its receipt jobs
/// store (owner's decision of 2026-12-24, option A): a step shows a time only when the order has one for it
/// (<c>CreatedAtPlatform</c>, <c>ReceivedAt</c>, <c>AcceptedAt</c>, <c>DeliveredAt</c>, <c>CancelledAt</c>); Preparing,
/// Ready and the courier's pickup have none. Who reports the steps after Ready follows <see cref="OrderDeliveryPolicy"/>.
/// Presentation only: no lifecycle rule is decided here.
/// </summary>
public static class OrderDetailTimeline
{
    public static IReadOnlyList<OrderDetailStep> Steps(OrderDetailViewModel order)
    {
        ArgumentNullException.ThrowIfNull(order);

        var steps = new List<OrderDetailStep>
        {
            new(OrderDetailStepKind.Placed, OrderDetailStepState.Done, order.CreatedAtPlatformUtc, OrderDetailStepNote.None) { OnOwnChannel = !FoodPlatforms.HasProvider(order.Platform) },
            new(OrderDetailStepKind.Received, OrderDetailStepState.Done, order.ReceivedAtUtc, OrderDetailStepNote.None)
        };

        if (order.Status is OrderStatus.Cancelled or OrderStatus.Failed)
        {
            // Only the steps the order is known to have reached, then where it ended.
            if (order.AcceptedAtUtc is { } acceptedAt)
                steps.Add(new(OrderDetailStepKind.Approval, OrderDetailStepState.Done, acceptedAt, OrderDetailStepNote.None));

            steps.Add(order.Status == OrderStatus.Cancelled
                ? new(OrderDetailStepKind.Cancelled, OrderDetailStepState.Ended, order.CancelledAtUtc, OrderDetailStepNote.None)
                {
                    NotAnswered = order.CancellationOrigin == OrderCancellationOrigin.NotAnswered
                }
                : new(OrderDetailStepKind.Failed, OrderDetailStepState.Ended, null, OrderDetailStepNote.None));
            return steps;
        }

        var rank = Rank(order.Status);
        var isPickup = order.FulfillmentMode == OrderFulfillmentMode.CustomerPickup;
        var restaurantCompletesPickup =
            OrderDeliveryPolicy.RestaurantCompletesFrom(order.Platform, order.FulfillmentMode) == OrderStatus.ReadyForPickup;

        steps.Add(Step(OrderDetailStepKind.Approval, 0, rank, order.AcceptedAtUtc, upcoming: OrderDetailStepNote.None));
        steps.Add(Step(OrderDetailStepKind.Preparing, 1, rank, null, upcoming: OrderDetailStepNote.None));
        steps.Add(Step(OrderDetailStepKind.Ready, 2, rank, null,
            upcoming: rank == 1 ? OrderDetailStepNote.YouMark : OrderDetailStepNote.None,
            current: isPickup ? OrderDetailStepNote.WaitingForCustomer : OrderDetailStepNote.Now));

        if (isPickup)
        {
            // A pickup has no courier: the customer collects it, which the restaurant marks where Wasla sends that to the
            // platform (WAS-320), and the platform reports elsewhere. On the way is listed only when the platform reported
            // that status all the same.
            if (rank == 3)
                steps.Add(Step(OrderDetailStepKind.HandedToCourier, 3, rank, null,
                    upcoming: OrderDetailStepNote.None, current: OrderDetailStepNote.PlatformReported));
            steps.Add(Step(OrderDetailStepKind.HandedToCustomer, 4, rank, order.DeliveredAtUtc,
                upcoming: restaurantCompletesPickup
                    ? (rank == 2 ? OrderDetailStepNote.YouMark : OrderDetailStepNote.None)
                    : OrderDetailStepNote.PlatformReports));
            return steps;
        }

        // A step the restaurant reports itself (WAS-319) says that instead of naming the platform.
        var ownCourier = OrderDeliveryPolicy.RestaurantReportsCourierSteps(order.Platform, order.FulfillmentMode);
        var completesDelivery =
            OrderDeliveryPolicy.RestaurantCompletesFrom(order.Platform, order.FulfillmentMode) == OrderStatus.OnTheWay;
        steps.Add(Step(OrderDetailStepKind.HandedToCourier, 3, rank, null,
            upcoming: !ownCourier ? OrderDetailStepNote.PlatformReports
                : rank == 2 ? OrderDetailStepNote.YouMark : OrderDetailStepNote.None,
            current: ownCourier ? OrderDetailStepNote.Now : OrderDetailStepNote.PlatformReported));
        // Delivery is listed once the courier has the order; before that the courier's pickup is the last step shown.
        if (rank >= 3)
            steps.Add(Step(OrderDetailStepKind.Delivered, 4, rank, order.DeliveredAtUtc,
                upcoming: completesDelivery ? OrderDetailStepNote.YouMark : OrderDetailStepNote.PlatformReports));

        return steps;
    }

    /// <summary>
    /// The steps of the Live Screen Focus panel: the same steps with one arrival instead of two, the platform's creation
    /// time, or the import when the platform sent none (WAS-125). A much later import is named beside the order time.
    /// </summary>
    public static IReadOnlyList<OrderDetailStep> LiveSteps(OrderDetailViewModel order)
    {
        ArgumentNullException.ThrowIfNull(order);

        var left = order.CreatedAtPlatformUtc is null ? OrderDetailStepKind.Placed : OrderDetailStepKind.Received;
        return Steps(order).Where(step => step.Kind != left).ToList();
    }

    /// <summary>
    /// The steps of the order-path page, the side window and their phone layout: <see cref="LiveSteps"/>, where a
    /// delivered order ends with its delivery and no longer lists the courier's pickup, which has no time of its own.
    /// </summary>
    public static IReadOnlyList<OrderDetailStep> PathSteps(OrderDetailViewModel order)
    {
        var steps = LiveSteps(order);
        return order.Status == OrderStatus.Delivered
            ? steps.Where(step => step.Kind != OrderDetailStepKind.HandedToCourier).ToList()
            : steps;
    }

    /// <summary>
    /// Why the action bar offers no lifecycle action for this order whoever looks at it, or
    /// <see cref="OrderDetailIdleReason.None"/> while the order still waits for the restaurant (the bar then holds
    /// <c>_OrderLifecycleActions</c>, which shows the action to a user who may act on orders).
    /// </summary>
    public static OrderDetailIdleReason IdleReason(OrderDetailViewModel order)
    {
        ArgumentNullException.ThrowIfNull(order);

        switch (order.Status)
        {
            case OrderStatus.Cancelled:
                return order.CancellationOrigin == OrderCancellationOrigin.NotAnswered
                    ? OrderDetailIdleReason.NotAnswered
                    : OrderDetailIdleReason.Cancelled;
            case OrderStatus.Delivered:
                return OrderDetailIdleReason.Delivered;
            case OrderStatus.ReadyForPickup or OrderStatus.OnTheWay:
                // The restaurant completes the order from here, or reports that its own courier left (WAS-319).
                if (OrderDeliveryPolicy.RestaurantCompletesFrom(order.Platform, order.FulfillmentMode) == order.Status
                    || (order.Status == OrderStatus.ReadyForPickup
                        && OrderDeliveryPolicy.RestaurantReportsCourierSteps(order.Platform, order.FulfillmentMode)))
                    return OrderDetailIdleReason.None;
                return order.FulfillmentMode == OrderFulfillmentMode.CustomerPickup
                    ? OrderDetailIdleReason.PlatformReportsPickup
                    : OrderDetailIdleReason.PlatformReportsCourier;
            default:
                return OrderDetailIdleReason.None;
        }
    }

    /// <summary>The step to show as current, or null when the order has ended or is complete.</summary>
    public static OrderDetailStep? Current(IReadOnlyList<OrderDetailStep> steps) =>
        steps.FirstOrDefault(s => s.State is OrderDetailStepState.Current or OrderDetailStepState.Ended);

    /// <summary>
    /// Steps with a stored time and the order's receipt jobs, newest first. A step without a stored time has no place in
    /// a time-ordered history and is left out.
    /// </summary>
    public static IReadOnlyList<OrderDetailHistoryEntry> History(
        IReadOnlyList<OrderDetailStep> steps,
        IReadOnlyList<OrderReceiptJobDto> receiptJobs)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(receiptJobs);

        var entries = new List<(OrderDetailHistoryEntry Entry, int Tiebreak)>();
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (step.AtUtc is { } at && step.State is OrderDetailStepState.Done or OrderDetailStepState.Ended)
                entries.Add((new OrderDetailHistoryEntry(OrderDetailHistoryKind.Order, at, step.Kind, null), i));
        }

        foreach (var job in receiptJobs)
            entries.Add((new OrderDetailHistoryEntry(OrderDetailHistoryKind.Receipt, ReceiptTime(job), null, job.Status) { OrderEndedAs = job.OrderEndedAs }, steps.Count));

        // Newest first; at the same minute a later step stays above an earlier one, and a receipt above both.
        return entries
            .OrderByDescending(e => e.Entry.AtUtc)
            .ThenByDescending(e => e.Tiebreak)
            .Select(e => e.Entry)
            .ToList();
    }

    /// <summary>
    /// When a receipt job reached its status: printed when Print Bridge reported it sent, queued when it was created,
    /// otherwise when it last changed (printing, failed, not printed).
    /// </summary>
    public static DateTime ReceiptTime(OrderReceiptJobDto job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return job.Status switch
        {
            PrintJobStatus.Printed => job.PrintedAtUtc ?? job.UpdatedAtUtc,
            PrintJobStatus.Pending => job.CreatedAtUtc,
            _ => job.UpdatedAtUtc
        };
    }

    // New 0, Preparing 1, Ready 2, On the way 3, Delivered 4.
    private static int Rank(OrderStatus status) => status switch
    {
        OrderStatus.New => 0,
        OrderStatus.Preparing => 1,
        OrderStatus.ReadyForPickup => 2,
        OrderStatus.OnTheWay => 3,
        OrderStatus.Delivered => 4,
        _ => 0
    };

    private static OrderDetailStep Step(
        OrderDetailStepKind kind,
        int index,
        int rank,
        DateTime? storedAt,
        OrderDetailStepNote upcoming,
        OrderDetailStepNote current = OrderDetailStepNote.Now)
    {
        if (index < rank || (index == rank && rank == 4))
            return new(kind, OrderDetailStepState.Done, storedAt, OrderDetailStepNote.None);
        if (index == rank)
            return new(kind, OrderDetailStepState.Current, null, current);
        return new(kind, OrderDetailStepState.Upcoming, null, upcoming);
    }
}
