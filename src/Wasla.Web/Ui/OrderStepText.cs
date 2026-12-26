using Microsoft.Extensions.Localization;
using Wasla.Web.Models.Orders;

namespace Wasla.Web.Ui;

/// <summary>
/// The words of an order's steps (<see cref="OrderDetailTimeline"/>), shared by the order details page and the Live
/// Screen Focus panel.
/// </summary>
public static class OrderStepText
{
    public static string Label(OrderDetailStep step, IStringLocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(localizer);

        return step.Kind switch
        {
            OrderDetailStepKind.Placed => localizer["Orders.Details.PlacedOnPlatform"].Value,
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
            OrderDetailStepKind.Cancelled => localizer["OrderStatus.Cancelled"].Value,
            _ => localizer["OrderStatus.Failed"].Value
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
            OrderDetailStepNote.NotProvidedByPlatform => localizer["Orders.Details.NotProvidedByPlatform"].Value,
            _ => null
        };
    }
}
