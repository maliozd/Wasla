using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Reports;
using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Dashboard;

/// <summary>
/// Everything the Web Panel shows, read at one moment. A part that could not be read is null and the others stand: the
/// page says so at that part and shows the rest. Read-only, for one tenant, and no order customer data except the names in
/// <see cref="RecentOrders"/>.
/// </summary>
/// <param name="ReadAtUtc">"Now" of every part: the waits, the current hour and "until this time last week" count from it.</param>
public sealed record DashboardPanel(
    DateTime ReadAtUtc,
    DashboardDay? Today,
    DashboardWeekAgo? WeekAgo,
    DashboardKitchen? Kitchen,
    IReadOnlyList<DashboardResult.RecentOrderRow>? RecentOrders,
    IReadOnlyList<DashboardProduct>? BestSellers,
    IReadOnlyList<DashboardPlatform>? Platforms,
    DashboardPrinting? Printing);

/// <summary>Today's order report and its orders per local hour (24 values), from one read.</summary>
public sealed record DashboardDay(OrderReport Report, IReadOnlyList<int> Hours);

/// <summary>
/// The same weekday of last week. <paramref name="OrderCountUntilNow"/> and <paramref name="OrderValueUntilNow"/> stop at
/// the clock time the Panel was read, so a part of a day is compared with the same part of a day;
/// <paramref name="Hours"/> is the whole day. The orders count with the statuses they have now, like every report.
/// </summary>
public sealed record DashboardWeekAgo(DateOnly Date, int OrderCountUntilNow, decimal OrderValueUntilNow, IReadOnlyList<int> Hours)
{
    /// <summary>Without an order on that day there is nothing to compare with.</summary>
    public bool HasOrders => Hours.Any(count => count > 0);
}

/// <summary>The orders in work now, of any day: the orders the Live Screen shows as active.</summary>
public sealed record DashboardKitchen(DashboardStage New, DashboardStage Preparing, DashboardStage Ready, DashboardStage OnTheWay)
{
    public int OrderCount => New.OrderCount + Preparing.OrderCount + Ready.OrderCount + OnTheWay.OrderCount;
}

/// <param name="WaitingSinceUtc">
/// Since when the stage's oldest order waits: its order time while New, its acceptance while Preparing, the time it became
/// ready while Ready. Null when an order of the stage has no such time, because the oldest is then not known, and for a
/// stage without a wait to show. A pre-order waits for its own hour, so it is left out after its acceptance.
/// </param>
public sealed record DashboardStage(int OrderCount, DateTime? WaitingSinceUtc)
{
    public static DashboardStage Empty { get; } = new(0, null);
}

/// <summary>A product of today's delivered orders and how many of it sold.</summary>
public sealed record DashboardProduct(string Name, int Quantity);

public sealed record DashboardPlatform(FoodPlatform Platform, DashboardPlatformState State);

/// <summary>What the Panel may say about a connected platform. The first three are the Live Screen's "Live".</summary>
public enum DashboardPlatformState
{
    /// <summary>Orders reach Wasla; whether the platform shows the restaurant as open is not known.</summary>
    Connected = 0,

    /// <summary>As <see cref="Connected"/>, and the platform's last reading showed the restaurant as open.</summary>
    Open = 1,

    /// <summary>As <see cref="Connected"/>, and the platform's last reading showed the restaurant as closed.</summary>
    Closed = 2,

    /// <summary>A new connection: nothing failed and nothing was fetched yet.</summary>
    AwaitingFirstSync = 3,

    /// <summary>The Live Screen's connection issue (<see cref="LiveScreenSyncState.Issue"/>).</summary>
    Problem = 4,

    /// <summary>Yemeksepeti has not mapped the restaurant yet (<see cref="LiveScreenSyncState.SettingUp"/>).</summary>
    SettingUp = 5
}

/// <summary>The Live Screen's receipt printing status (WAS-340), with the device to name when none is seen.</summary>
/// <param name="LastSeenDevice">The active device that was seen last; only when none is seen now and one ever was.</param>
/// <param name="NeverConnected">The restaurant's active devices have never reached Wasla: a printer setup that is not finished.</param>
public sealed record DashboardPrinting(LiveScreenPrintingStatus Status, DashboardPrintDevice? LastSeenDevice, bool NeverConnected);

public sealed record DashboardPrintDevice(string Name, DateTime LastSeenAtUtc);
