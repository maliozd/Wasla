using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Enums;

namespace Wasla.Web.Models.Orders;

/// <summary>View model for the shared manual receipt print action rendered on order detail surfaces.</summary>
public sealed class OrderPrintActionModel
{
    public Guid OrderId { get; set; }

    /// <summary>A receipt job for this order is Pending or Printing.</summary>
    public bool InProgress { get; set; }

    /// <summary>A previous receipt job is Printed or Failed, so the action re-queues a receipt.</summary>
    public bool CanReprint { get; set; }

    /// <summary>Status of the order's newest receipt job, or null without one.</summary>
    public PrintJobStatus? LatestStatus { get; set; }

    /// <summary>The order-scoped receipt version this state was read at (see <see cref="OrderReceiptPrintState"/>).</summary>
    public long Version { get; set; }

    /// <summary>The newest receipt shows products that were taken out of the order (WAS-375): the button asks for a new one.</summary>
    public bool Outdated { get; set; }

    /// <summary>Why the newest receipt was cancelled (<see cref="OrderReceiptJobDto.OrderEndedAs"/>).</summary>
    public OrderStatus? OrderEndedAs { get; set; }

    public string ButtonSizeClass { get; set; } = "btn-sm";

    /// <summary>
    /// Which part this rendering shows. The Live Screen shows both together; the order's details page puts the button in
    /// its action bar and the outcome in its receipt line (WAS-348).
    /// </summary>
    public OrderPrintActionPart Part { get; set; } = OrderPrintActionPart.Both;

    /// <summary>Order code and formatted total, shown in the reprint confirmation.</summary>
    public string OrderCode { get; set; } = string.Empty;

    /// <summary>The platform's codes below the restaurant's own number (WAS-358); null when the code is the platform's own.</summary>
    public string? OrderPlatformCodes { get; set; }

    public string OrderTotal { get; set; } = string.Empty;

    /// <summary>The action's state: <c>print</c>, <c>reprint</c>, <c>queued</c> (Pending) or <c>printing</c>.</summary>
    public string Mode => InProgress
        ? (LatestStatus == PrintJobStatus.Printing ? "printing" : "queued")
        : (CanReprint ? "reprint" : "print");

    /// <summary>
    /// What became of the newest finished receipt: <c>printed</c> (Print Bridge reported it sent to the printer),
    /// <c>failed</c>, not printed because the order ended while it waited (WAS-341: <c>cancelled</c>, or
    /// <c>not-printed-delivered</c>), <c>not-printed</c> when neither is known, or <c>none</c> while a job is active or
    /// when there is none. <c>orders-print-status.js</c> knows the same words.
    /// </summary>
    public string Outcome => InProgress
        ? "none"
        : LatestStatus switch
        {
            PrintJobStatus.Printed => "printed",
            PrintJobStatus.Failed => "failed",
            PrintJobStatus.Cancelled => OrderEndedAs switch
            {
                OrderStatus.Cancelled => "cancelled",
                OrderStatus.Delivered => "not-printed-delivered",
                _ => "not-printed"
            },
            _ => "none"
        };

    public static OrderPrintActionModel From(Guid orderId, OrderReceiptPrintState state) => new()
    {
        OrderId = orderId,
        InProgress = state.HasActiveJob,
        CanReprint = state.CanReprint,
        LatestStatus = state.LatestStatus,
        Version = state.Version,
        Outdated = state.Outdated,
        OrderEndedAs = state.OrderEndedAs
    };
}

public enum OrderPrintActionPart
{
    /// <summary>The print button and the newest receipt's outcome together.</summary>
    Both,

    /// <summary>The print button only.</summary>
    Button,

    /// <summary>The newest receipt's outcome only.</summary>
    Outcome
}
