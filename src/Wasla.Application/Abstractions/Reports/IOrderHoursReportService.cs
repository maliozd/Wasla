using Wasla.Application.Reports;

namespace Wasla.Application.Abstractions.Reports;

/// <summary>
/// When a tenant's orders arrive, by local weekday and hour (WAS-197), for the shared report filter. The hours and the
/// report they come with are one aggregate query, so they always count the same orders. See docs/orders/reporting.md.
/// </summary>
public interface IOrderHoursReportService
{
    Task<OrderHoursReport> GetHoursAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct);
}

/// <param name="Report">The order report of the same filter and the same read.</param>
/// <param name="Weekdays">
/// The weekdays the period contains, Monday first. Their hours add up to the report's
/// <see cref="OrderReportFigures.OrderCount"/>.
/// </param>
public sealed record OrderHoursReport(OrderReport Report, IReadOnlyList<OrderHoursWeekday> Weekdays)
{
    /// <summary>Orders per hour of the day over the whole period, 24 values from 00:00.</summary>
    public IReadOnlyList<int> HourTotals { get; } =
        Enumerable.Range(0, 24).Select(hour => Weekdays.Sum(w => w.Hours[hour])).ToList();

    /// <summary>The hour with the most orders, the earliest of equals; null without orders.</summary>
    public (int Hour, int OrderCount)? BusiestHour
    {
        get
        {
            var most = HourTotals.Max();
            return most == 0 ? null : (HourTotals.ToList().IndexOf(most), most);
        }
    }

    /// <summary>The weekday and hour with the most orders, the first of equals in week order; null without orders.</summary>
    public (DayOfWeek Weekday, int Hour, int OrderCount)? BusiestCell
    {
        get
        {
            var most = Weekdays.Max(w => w.Hours.Max());
            if (most == 0)
                return null;
            var weekday = Weekdays.First(w => w.Hours.Contains(most));
            return (weekday.Weekday, weekday.Hours.ToList().IndexOf(most), most);
        }
    }

    /// <summary>
    /// The weekday with the most orders per day of it, the first of equals in week order; null without orders. Per day,
    /// because a period can hold five Mondays and four Tuesdays.
    /// </summary>
    public OrderHoursWeekday? BusiestWeekday =>
        Weekdays.All(w => w.OrderCount == 0) ? null : Weekdays.MaxBy(w => w.OrdersPerDay);

    /// <summary>Monday is 0 and Sunday 6, in every culture: the restaurants' week.</summary>
    public static int WeekOrder(DayOfWeek weekday) => ((int)weekday + 6) % 7;
}

/// <summary>One weekday of the period: how many days of the period fall on it, and its orders per local hour (24 values).</summary>
public sealed record OrderHoursWeekday(DayOfWeek Weekday, int DayCount, IReadOnlyList<int> Hours)
{
    public int OrderCount { get; } = Hours.Sum();

    /// <summary>Average orders on one such day, rounded to 1 decimal, midpoints away from zero.</summary>
    public decimal OrdersPerDay => Math.Round((decimal)OrderCount / DayCount, 1, MidpointRounding.AwayFromZero);
}
