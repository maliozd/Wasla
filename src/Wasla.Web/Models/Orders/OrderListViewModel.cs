using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;
using Wasla.Web.Ui;

namespace Wasla.Web.Models.Orders;

public sealed class OrderListViewModel
{
    public OrderFilterViewModel Filters { get; set; } = new();
    public List<Row> Orders { get; set; } = new();

    public int TotalCount { get; set; }

    /// <summary>
    /// Orders list only (WAS-322): orders per status under the list's other filters, for the status chips. Null when no
    /// counts were read (an unusable date filter, or a caller other than the Orders list).
    /// </summary>
    public IReadOnlyDictionary<OrderStatus, int>? StatusCounts { get; set; }

    /// <summary>"All": the sum of <see cref="StatusCounts"/>, or null without counts.</summary>
    public int? AllStatusesCount => StatusCounts?.Values.Sum();

    /// <summary>A status chip's count: 0 for a status without orders, null without counts.</summary>
    public int? StatusCount(OrderStatus status) => StatusCounts is null ? null : StatusCounts.GetValueOrDefault(status);

    /// <summary>
    /// Orders list only (WAS-322): the receipt template hides the customer's name, so the list's search matches the
    /// order code only. The list itself never shows the name (its rows carry none).
    /// </summary>
    public bool CustomerNameHidden { get; set; }

    /// <summary>Orders list only: refund requests that wait for the restaurant's answer, whatever the filters show (WAS-379).</summary>
    public IReadOnlyList<OrderRefundNotice> WaitingRefunds { get; set; } = [];

    /// <summary>Orders whose package a courier brought back and that nobody closed, whatever day they are from.</summary>
    public IReadOnlyList<Wasla.Application.Abstractions.Deliveries.UndeliveredOrder> UndeliveredOrders { get; set; } = [];


    /// <summary>Restaurant local (Turkey) calendar date used for "default live" and empty-state copy.</summary>
    public DateOnly TurkeyLocalToday { get; set; }

    /// <summary>
    /// Orders list only (WAS-324): the date shortcuts, as ranges of <see cref="TurkeyLocalToday"/>. They have the names
    /// and the days of the report presets; "Last 7 days" ends today.
    /// </summary>
    public IReadOnlyList<DateShortcut> DateShortcuts =>
    [
        new("Reports.Preset.Today", TurkeyLocalToday, TurkeyLocalToday),
        new("Reports.Preset.Yesterday", TurkeyLocalToday.AddDays(-1), TurkeyLocalToday.AddDays(-1)),
        new("Reports.Preset.Last7Days", TurkeyLocalToday.AddDays(-6), TurkeyLocalToday)
    ];

    /// <summary>When no rows, use a simple "no orders" string instead of "no matches for filters" (e.g. default today, no extra filters).</summary>
    public bool UseSimpleNoOrdersMessage { get; set; }

    /// <summary>A date of the filter could not be used, so nothing was looked up and the list proves nothing.</summary>
    public bool DateFilterUnusable { get; set; }

    /// <summary>Set for an empty list without filters when no platform is connected (WAS-291).</summary>
    public NoPlatformNotice? NoPlatform { get; set; }

    /// <summary>Base path for list and sort/pagination links.</summary>
    public string ListBasePath { get; set; } = "/orders";

    public int TotalPages => Filters.PageSize > 0
        ? Math.Max(1, (int)Math.Ceiling((double)TotalCount / Filters.PageSize))
        : 1;

    /// <summary>A named date range of the Orders filter; both days are included.</summary>
    public sealed record DateShortcut(string LabelKey, DateOnly StartDate, DateOnly EndDate)
    {
        public bool IsSelected(OrderFilterViewModel filters) => filters.StartDate == StartDate && filters.EndDate == EndDate;
    }

    public sealed class Row
    {
        public Guid Id { get; set; }
        public FoodPlatform Platform { get; set; }
        public string ExternalOrderCode { get; set; } = string.Empty;

        /// <summary>The restaurant's own number for the order (WAS-358); null for an order stored without one.</summary>
        public int? WaslaOrderNumber { get; set; }

        /// <summary>The platform's short code for the order (WAS-353), when it sent one.</summary>
        public string? ShortOrderCode { get; set; }

        public OrderCodeDisplay Codes => OrderCodeDisplay.For(WaslaOrderNumber, ExternalOrderCode, ShortOrderCode);

        public string CustomerName { get; set; } = string.Empty;
        public decimal TotalAmount { get; set; }

        /// <summary>The order changed and its new total is not known (WAS-375): the list shows none.</summary>
        public bool TotalIsUnknown { get; set; }
        public OrderStatus Status { get; set; }
        /// <summary>When Wasla first stored the order (UTC).</summary>
        public DateTime ReceivedAtUtc { get; set; }

        /// <summary>Received time in Turkey local zone for table display (DB stores UTC in <see cref="ReceivedAtUtc" />).</summary>
        public DateTime ReceivedAtLocal { get; set; }

        /// <summary>Operational order time (UTC, WAS-125): the provider's creation time, otherwise <see cref="ReceivedAtUtc"/>.</summary>
        public DateTime OrderedAtUtc { get; set; }

        /// <summary><see cref="OrderedAtUtc"/> in Turkey local time, for display.</summary>
        public DateTime OrderedAtLocal { get; set; }

        /// <summary>False when the provider sent no creation time and <see cref="OrderedAtUtc"/> is the import time.</summary>
        public bool OrderedAtIsFromPlatform { get; set; }

        /// <summary>Show the import time beside the order time: Wasla received the order much later than it was placed.</summary>
        public bool ShowReceivedSeparately { get; set; }

        /// <summary>Display-only: number of line items on the order.</summary>
        public int ItemCount { get; set; }

        /// <summary>Display-only: first line item product name for card image fallback.</summary>
        public string? FirstProductName { get; set; }

        /// <summary>Display-only: resolved product/card image URL for compact/kitchen views.</summary>
        public string DisplayImageUrl { get; set; } = string.Empty;

        /// <summary>Line items for operational Live Screen cards (Orders table ignores this).</summary>
        public List<LineItem> LineItems { get; set; } = new();

        /// <summary>The automatic accept's result is unknown (WAS-178): the operator notice replaces Approve and Reject.</summary>
        public bool AutoApproveUnconfirmed { get; set; }

        /// <summary>Who takes the order to the customer (WAS-318); a customer pickup is marked "Gel Al".</summary>
        public OrderFulfillmentMode? FulfillmentMode { get; set; }

        /// <summary>The customer ordered for a later time; the row is marked with <see cref="RequestedTime"/>.</summary>
        public bool IsPreOrder { get; set; }

        /// <summary>The time the platform stated for the order; null when none.</summary>
        public OrderRequestedTime? RequestedTime { get; set; }

        /// <summary>Where the order's refund request stands (WAS-379); null without one.</summary>
        public OrderRefundState? RefundState { get; set; }
    }

    public sealed class LineItem
    {
        public string ProductName { get; set; } = string.Empty;
        public int Quantity { get; set; }
        public string? Notes { get; set; }
    }
}

