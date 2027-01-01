using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Enums;
using Wasla.Web.Ui;

namespace Wasla.Web.Models.Orders;

/// <summary>
/// One order as the order-path page (<c>Details.cshtml</c>), the side window of the Orders list and the phone layout of
/// both show it. The three share their parts (<c>_OrderDetail*.cshtml</c>), and this model answers what those parts ask
/// more than once. Presentation only: lifecycle rules and authorization stay in the services and the shared action partials.
/// </summary>
public sealed class OrderDetailScreenModel
{
    public OrderDetailScreenModel(OrderDetailViewModel order, bool canManageOrders, bool canManualPrint)
    {
        ArgumentNullException.ThrowIfNull(order);

        Order = order;
        CanManageOrders = canManageOrders;
        CanManualPrint = canManualPrint;
        Steps = OrderDetailTimeline.PathSteps(order);
        MainStep = OrderDetailTimeline.Current(Steps) ?? Steps[^1];
        NextStep = Steps.FirstOrDefault(s => s.State == OrderDetailStepState.Upcoming);
    }

    public OrderDetailViewModel Order { get; }
    public bool CanManageOrders { get; }
    public bool CanManualPrint { get; }

    public IReadOnlyList<OrderDetailStep> Steps { get; }

    /// <summary>The step the order is at: the current one, or where it ended (delivered, cancelled, failed).</summary>
    public OrderDetailStep MainStep { get; }

    public OrderDetailStep? NextStep { get; }

    public bool IsPickup => Order.FulfillmentMode == OrderFulfillmentMode.CustomerPickup;

    /// <summary>Cancelled or failed: the order's contents are shown muted.</summary>
    public bool IsEnded => Order.Status is OrderStatus.Cancelled or OrderStatus.Failed;

    /// <summary>The order no longer waits for anything, so it has an end time instead of an elapsed time.</summary>
    public bool IsClosed => IsEnded || Order.Status == OrderStatus.Delivered;

    /// <summary>The name of the status colours (<c>--wasla-order-*</c> in wasla-theme.css).</summary>
    public string Tone => Order.Status switch
    {
        OrderStatus.New => "new",
        OrderStatus.Preparing => "preparing",
        OrderStatus.ReadyForPickup => "ready",
        OrderStatus.OnTheWay => "on-the-way",
        OrderStatus.Delivered => "delivered",
        _ => "cancelled"
    };

    /// <summary>Why the order offers no lifecycle action, as a resource key; null while it waits for the restaurant.</summary>
    public string? IdleKey => OrderDetailTimeline.IdleReason(Order) switch
    {
        OrderDetailIdleReason.Cancelled => "Orders.Details.NoAction.Cancelled",
        OrderDetailIdleReason.NotAnswered => "Orders.Details.NoAction.NotAnswered",
        OrderDetailIdleReason.Delivered => "Orders.Details.NoAction.Delivered",
        OrderDetailIdleReason.PlatformReportsCourier => "Orders.Details.NoAction.PlatformCourier",
        OrderDetailIdleReason.PlatformReportsPickup => "Orders.Details.NoAction.PlatformPickup",
        _ => null
    };

    /// <summary>
    /// The newest receipt once it has finished: its time stands beside the receipt's outcome only while the outcome is
    /// still about that receipt. Null while a receipt waits or prints, and without one.
    /// </summary>
    public OrderReceiptJobDto? FinishedReceipt =>
        !Order.ReceiptPrintInProgress
        && Order.ReceiptJobs.Count > 0
        && Order.ReceiptJobs[0].Status is PrintJobStatus.Printed or PrintJobStatus.Failed or PrintJobStatus.Cancelled
            ? Order.ReceiptJobs[0]
            : null;

    /// <summary>The number of articles in the order: the quantities together, not the lines.</summary>
    public int ItemQuantity => Order.Items.Sum(i => i.Quantity);

    public OrderLifecycleActionsModel LifecycleActions(string buttonClass) => new()
    {
        OrderId = Order.Id,
        Status = Order.Status,
        Platform = Order.Platform,
        OrderCode = Order.Codes.Main,
        OrderPlatformCodes = Order.Codes.PlatformLine,
        OrderTotal = Order.TotalForAQuestion,
        CanManageOrders = CanManageOrders,
        AutoApproveUnconfirmed = Order.AutoApproveUnconfirmed,
        FulfillmentMode = Order.FulfillmentMode,
        OffersCourierSteps = true,
        PackageCameBack = Order.Deliveries is { CanClose: true },
        ButtonSizeClass = buttonClass
    };

    public OrderPrintActionModel PrintAction(OrderPrintActionPart part, string buttonClass = "") => new()
    {
        OrderId = Order.Id,
        InProgress = Order.ReceiptPrintInProgress,
        CanReprint = Order.ReceiptCanReprint,
        LatestStatus = Order.ReceiptLatestStatus,
        Version = Order.ReceiptPrintVersion,
        Outdated = Order.ReceiptOutdated,
        OrderEndedAs = Order.ReceiptOrderEndedAs,
        OrderCode = Order.Codes.Main,
        OrderPlatformCodes = Order.Codes.PlatformLine,
        OrderTotal = Order.TotalForAQuestion,
        ButtonSizeClass = buttonClass,
        Part = part
    };
}

/// <summary>
/// The order in one column (<c>_OrderDetailSheet.cshtml</c>): the content of the side window and of the Live Screen's
/// dialog, and the order page on a phone.
/// </summary>
public sealed record OrderDetailSheetModel(OrderDetailScreenModel Screen, OrderDetailSheetPlace Place)
{
    /// <summary>Over a list the history opens in the sheet's own place; the page has a panel for it.</summary>
    public bool HoldsHistory => Place != OrderDetailSheetPlace.Page;
}

public enum OrderDetailSheetPlace
{
    Page,
    Window,

    /// <summary>
    /// The Live Screen's dialog (Figma 3091:6871) also links to the order's page, names the unit price of a quantity above
    /// one and says when the platform sent no order time.
    /// </summary>
    Dialog
}

/// <summary>The line under the order number (<c>_OrderDetailCodes.cshtml</c>) and the items (<c>_OrderDetailItems.cshtml</c>).</summary>
public sealed record OrderDetailPartModel(OrderDetailScreenModel Screen, bool InDialog);

/// <summary>
/// The box above the order's items (<c>_OrderDetailInfo.cshtml</c>). <paramref name="ShowPickup"/> is off where the pickup
/// code already stands in the box of the current step.
/// </summary>
public sealed record OrderDetailInfoModel(OrderDetailScreenModel Screen, bool ShowPickup);

/// <summary>What the customer gives at the counter and when they come (<c>_OrderDetailPickup.cshtml</c>).</summary>
public sealed record OrderDetailPickupModel(OrderDetailViewModel Order, bool ShowTime);
