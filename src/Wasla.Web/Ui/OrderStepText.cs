using Microsoft.Extensions.Localization;
using Wasla.Web.Models.Orders;

namespace Wasla.Web.Ui;

/// <summary>
/// The words of an order's steps (<see cref="OrderDetailTimeline"/>), shared by the order page, the side window of the
/// Orders list and the Live Screen Focus panel.
/// </summary>
public static class OrderStepText
{
    public static string Label(OrderDetailStep step, IStringLocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(localizer);

        return step.Kind switch
        {
            OrderDetailStepKind.Placed => localizer[step.OnOwnChannel ? "Orders.LiveScreen.Step.Placed" : "Orders.Details.PlacedOnPlatform"].Value,
            OrderDetailStepKind.Received => localizer["Orders.Details.Received"].Value,
            OrderDetailStepKind.Approval => step.State == OrderDetailStepState.Current
                ? localizer["Orders.Details.Step.AwaitingApproval"].Value
                : localizer["Orders.Details.AcceptedAt"].Value,
            OrderDetailStepKind.Preparing => localizer["OrderStatus.Preparing"].Value,
            OrderDetailStepKind.Ready => localizer["OrderStatus.ReadyForPickup"].Value,
            OrderDetailStepKind.HandedToCourier => step.State == OrderDetailStepState.Current
                ? localizer["Orders.Details.Step.HandedToCourier"].Value + " · " + localizer["OrderStatus.OnTheWay"].Value
                : localizer["Orders.Details.Step.HandedToCourier"].Value,
            OrderDetailStepKind.Delivered => localizer["OrderStatus.Delivered"].Value,
            OrderDetailStepKind.HandedToCustomer => localizer["Orders.Details.Step.HandedToCustomer"].Value,
            OrderDetailStepKind.Cancelled => localizer[step.NotAnswered ? "Orders.Details.Step.NotAnswered" : "OrderStatus.Cancelled"].Value,
            _ => localizer["OrderStatus.Failed"].Value
        };
    }

    /// <summary>
    /// A step of the order path (<see cref="OrderDetailTimeline.PathSteps"/>): short words for the order's arrival and its
    /// end, and the status itself where the platform's courier has the order.
    /// </summary>
    public static string PathLabel(OrderDetailStep step, IStringLocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(localizer);

        return step switch
        {
            { Kind: OrderDetailStepKind.Placed } => localizer["Orders.LiveScreen.Step.Placed"].Value,
            { Kind: OrderDetailStepKind.HandedToCourier, State: OrderDetailStepState.Current } => localizer["OrderStatus.OnTheWay"].Value,
            { Kind: OrderDetailStepKind.HandedToCustomer, State: OrderDetailStepState.Done } => localizer["OrderStatus.Delivered"].Value,
            { Kind: OrderDetailStepKind.Cancelled, NotAnswered: false } => localizer["Orders.Details.Step.Cancelled"].Value,
            _ => Label(step, localizer)
        };
    }

    /// <summary>The step's stored time, or what it says without one; null when it says nothing.</summary>
    public static string? Note(OrderDetailStep step, IStringLocalizer localizer, Func<DateTime, string> formatTime)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(formatTime);

        if (step.AtUtc is { } at)
            return formatTime(at);

        return step.Note switch
        {
            OrderDetailStepNote.Now => localizer["Orders.Details.Step.Now"].Value,
            OrderDetailStepNote.PlatformReports => localizer["Orders.Details.Step.PlatformReports"].Value,
            OrderDetailStepNote.PlatformReported => localizer["Orders.Details.Step.PlatformReported"].Value,
            OrderDetailStepNote.YouMark => localizer["Orders.Details.Step.YouMark"].Value,
            OrderDetailStepNote.WaitingForCustomer => localizer["Orders.Details.Step.WaitingForCustomer"].Value,
            _ => null
        };
    }
}
