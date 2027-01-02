using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;
using Wasla.Web.Ui;

namespace Wasla.Web.Models.Dashboard;

/// <summary>What a new business does next: one step at a time.</summary>
public enum DashboardStartStep
{
    ConnectPlatform = 1,
    ConnectPrinter = 2
}

/// <summary>What the signed-in user may do from the Panel, decided by the role policies in the controller.</summary>
/// <param name="MayApprove">Approves orders (<c>CanManageOrders</c>): the button leads to approving, otherwise to looking.</param>
/// <param name="MayManageConnections">Opens Platform connections (<c>CanManageTenantSettings</c>).</param>
/// <param name="MayOpenDevices">Opens Print Bridge devices and the receipts printed there (<c>CanManagePrintBridgeDevices</c>).</param>
/// <param name="HasReports">The business's package includes the reports, so the day's card leads to today's report.</param>
public sealed record DashboardUser(bool MayApprove, bool MayManageConnections, bool MayOpenDevices, bool HasReports = true);

/// <summary>
/// The Panel as it is drawn; <see cref="DashboardPresenter"/> fills it. A part that could not be read is null, and the page
/// says so in its place.
/// </summary>
public sealed class DashboardViewModel
{
    /// <summary>The day and time the page was read, in Türkiye.</summary>
    public required string Now { get; init; }

    public required string Time { get; init; }

    /// <summary>The same day; an order of another day shows its date.</summary>
    public required DateOnly Today { get; init; }

    public required IReadOnlyList<DashboardHealthLabel> Health { get; init; }

    /// <summary>The two steps of a new business; null for a user or a business without them.</summary>
    public DashboardStart? Start { get; init; }

    /// <summary>The work that waits, or that none does. Null only while <see cref="Start"/> stands in its place.</summary>
    public DashboardWork? Work { get; init; }

    /// <summary>Refund requests that wait for the restaurant's answer (WAS-379).</summary>
    public IReadOnlyList<OrderRefundNotice> WaitingRefunds { get; init; } = [];

    public DashboardDayCard? Day { get; init; }

    public DashboardKitchenCard? Kitchen { get; init; }

    public IReadOnlyList<RecentOrderRow>? RecentOrders { get; init; }

    /// <summary>Set when there is no order at all and no platform is connected (WAS-291).</summary>
    public NoPlatformNotice? NoPlatform { get; set; }

    public IReadOnlyList<DashboardPlatformRow>? Platforms { get; init; }

    public IReadOnlyList<DashboardProductRow>? BestSellers { get; init; }

    public sealed class RecentOrderRow
    {
        public Guid Id { get; init; }
        public FoodPlatform Platform { get; init; }
        public required OrderCodeDisplay Codes { get; init; }
        public OrderStatus Status { get; init; }
        public string CustomerName { get; init; } = string.Empty;

        /// <summary>Wasla removed the order's customer data (WAS-369); the cell says so instead of a name.</summary>
        public bool CustomerDataRemoved { get; init; }

        public decimal TotalAmount { get; init; }

        /// <summary>The order changed and its new total is not known (WAS-375): the row says so instead of the earlier one.</summary>
        public bool TotalIsUnknown { get; init; }

        /// <summary>Operational order time (UTC, WAS-125): the provider's creation time, otherwise the import time.</summary>
        public DateTime OrderedAtUtc { get; init; }

        /// <summary>False when <see cref="OrderedAtUtc"/> is Wasla's import time because the provider sent none.</summary>
        public bool OrderedAtIsFromPlatform { get; init; }

        /// <summary>Where the order's refund request stands (WAS-379); null without one.</summary>
        public OrderRefundState? RefundState { get; init; }
    }
}

public enum DashboardTone
{
    /// <summary>Not set up, or closed: neither good nor bad.</summary>
    Off,
    Good,
    Waiting,
    Bad
}

public sealed record DashboardHealthLabel(DashboardTone Tone, string Text);

/// <param name="PlatformDone">What the first step says with its tick, once a platform is connected.</param>
/// <param name="IsPrimary">Its step has the page's one orange button; false while waiting orders have it.</param>
/// <param name="PlatformNotDone">The first step without a tick: a platform was chosen, and none of them is connected yet.</param>
/// <param name="Printer">The second step of a printer that was set up before the platform; null while it is still to be set up.</param>
public sealed record DashboardStart(
    DashboardStartStep Step, string? PlatformDone, bool HasOrders, bool IsPrimary, DashboardStartPlatform? PlatformNotDone = null, DashboardStartPrinter? Printer = null);

public sealed record DashboardStartPlatform(string Title, string? Note);

/// <param name="IsConnected">It has its tick; without one it was connected before and is not now.</param>
public sealed record DashboardStartPrinter(string Title, bool IsConnected);

/// <param name="ActionText">The button to the Live Screen; null when nothing waits there.</param>
public sealed record DashboardWork(DashboardTone Tone, IReadOnlyList<DashboardWorkItem> Items, string? ActionText, bool ActionIsPrimary);

/// <param name="ReopensOwnPage">The restaurant's own order page is stopped and the user may open it again here.</param>
public sealed record DashboardWorkItem(string Icon, DashboardTone Tone, string Title, string? Note = null, DashboardLink? Link = null, bool ReopensOwnPage = false);

public sealed record DashboardLink(string Href, string Text);

/// <param name="Change">The value against the same part of the same weekday last week; null when there is nothing to compare or no difference.</param>
/// <param name="ValueNote">What stands under the value: last week's value, or a word to a business without an order yet.</param>
/// <param name="LastWeekday">The name of the marks in the chart ("Geçen çarşamba"); null without orders on that day.</param>
/// <param name="LinksToReport">Whether the card ends with the link to today's report.</param>
public sealed record DashboardDayCard(
    string Value,
    DashboardChange? Change,
    string? ValueNote,
    IReadOnlyList<DashboardMeasure> Measures,
    string? LastWeekday,
    DashboardChart Chart,
    bool LinksToReport);

public sealed record DashboardChange(bool IsMore, string Percent, string Spoken);

public sealed record DashboardMeasure(string Name, string Value, string? Note);

/// <summary>Orders per local hour. Percentages are of the plot's height.</summary>
public sealed record DashboardChart(IReadOnlyList<DashboardChartTick> Ticks, IReadOnlyList<DashboardChartHour> Hours, bool IsEmpty);

public sealed record DashboardChartTick(string Label, double Percent);

/// <param name="Count">Today's orders in the hour; null for an hour still to come.</param>
/// <param name="LastWeekCount">Orders in the hour on the same weekday last week; null without orders on that day.</param>
/// <param name="ValuePercent">Where the count is written above the bar: only for the busiest hour and the hour now.</param>
/// <param name="IsMinor">Its label is left out where the chart is narrow.</param>
public sealed record DashboardChartHour(
    int Hour, int? Count, double Percent, int? LastWeekCount, double LastWeekPercent, double? ValuePercent, bool IsNow, bool IsMinor, string Tip);

public sealed record DashboardKitchenCard(int OrderCount, IReadOnlyList<DashboardStageRow> Stages, int? DeliveredToday, int? CancelledToday);

/// <param name="Key">The stage's name for its colour: new, preparing, ready or way.</param>
public sealed record DashboardStageRow(string Key, string Name, int Count, string? Oldest);

/// <param name="ConnectUrl">Where the user may connect the platform; null when it is connected or not theirs to connect.</param>
/// <param name="Percent">The platform's part of today's order value.</param>
public sealed record DashboardPlatformRow(FoodPlatform Platform, bool IsConnected, int Count, decimal Value, double Percent, string? ConnectUrl);

public sealed record DashboardProductRow(string Name, int Quantity, double Percent);
