using Wasla.Application.Abstractions.PlatformManagement;

namespace Wasla.Web.PlatformManagement;

/// <summary>One shift of the weekly working hours as the card shows it.</summary>
/// <param name="EndsNextDay">The shift closes on the next day.</param>
public sealed record PlatformBranchShift(TimeOnly Opens, TimeOnly Closes, bool EndsNextDay);

/// <summary>One day of the week with its shifts; no shift means the branch does not open that day.</summary>
public sealed record PlatformBranchHoursDay(DayOfWeek Day, IReadOnlyList<PlatformBranchShift> Shifts);

/// <summary>
/// The branch's weekly working hours for display, read only (WAS-273). A platform may report a shift that runs past
/// midnight as two periods: one that ends at midnight and one that starts at 00:00 the next day. The card shows such a
/// pair as one shift that ends on the next day, Sunday into Monday included. A period that itself runs to midnight is
/// never taken as the second half, so whole days stay separate.
/// </summary>
public static class PlatformBranchHours
{
    /// <summary>Monday first, as Trendyol GO and Turkish calendars order the week.</summary>
    public static IReadOnlyList<DayOfWeek> WeekOrder { get; } =
    [
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday,
        DayOfWeek.Saturday, DayOfWeek.Sunday
    ];

    private static readonly TimeOnly LastMinute = new(23, 59);

    public static IReadOnlyList<PlatformBranchHoursDay> ForWeek(IReadOnlyList<PlatformWorkingPeriodView> periods)
    {
        ArgumentNullException.ThrowIfNull(periods);

        var all = periods
            .Select(p => new Period(p.Day, p.Opens, p.Closes))
            .Distinct()
            .OrderBy(p => Position(p.Day))
            .ThenBy(p => p.Opens)
            .ThenBy(p => p.Closes)
            .ToList();

        // First pair every period that runs to midnight with the next day's period from 00:00, then build the shifts, so
        // the order of the days (Sunday before Monday) does not decide the pairs.
        var tails = new HashSet<Period>();
        var pairs = new Dictionary<Period, Period>();
        foreach (var head in all.Where(EndsAtMidnight))
        {
            var tail = all
                .Where(p => p.Day == Next(head.Day) && p.Opens == TimeOnly.MinValue && IsTail(p) && !tails.Contains(p))
                .OrderBy(p => p.Closes)
                .FirstOrDefault();
            if (tail is null)
                continue;
            tails.Add(tail);
            pairs[head] = tail;
        }

        var shifts = all
            .Where(p => !tails.Contains(p))
            .Select(p => pairs.TryGetValue(p, out var tail)
                ? (p.Day, Shift: new PlatformBranchShift(p.Opens, tail.Closes, EndsNextDay: true))
                : (p.Day, Shift: new PlatformBranchShift(p.Opens, p.Closes, EndsNextDay(p))))
            .ToList();

        return WeekOrder
            .Select(day => new PlatformBranchHoursDay(
                day,
                shifts.Where(s => s.Day == day).Select(s => s.Shift).OrderBy(s => s.Opens).ToList()))
            .ToList();
    }

    /// <summary>The time as the card shows it, the same in every culture: 24-hour <c>HH:mm</c>.</summary>
    public static string Format(TimeOnly time) => time.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Ends exactly at midnight (00:00 the next day) or in the day's last minute (23:59, 23:59:59).</summary>
    private static bool EndsAtMidnight(Period period) =>
        (period.Closes == TimeOnly.MinValue && period.Opens != TimeOnly.MinValue)
        || period.Closes >= LastMinute;

    /// <summary>
    /// Can be the second half of a split shift: it closes after 00:00 and before the day's last minute, so a whole day
    /// (00:00 to 00:00 or to 23:59) is never one.
    /// </summary>
    private static bool IsTail(Period period) =>
        period.Closes != TimeOnly.MinValue && period.Closes < LastMinute;

    /// <summary>Closes at or before it opens: the period ends on the next day (WAS-266 contract).</summary>
    private static bool EndsNextDay(Period period) => period.Closes <= period.Opens;

    private static DayOfWeek Next(DayOfWeek day) => (DayOfWeek)(((int)day + 1) % 7);

    private static int Position(DayOfWeek day) => ((int)day + 6) % 7;

    private sealed record Period(DayOfWeek Day, TimeOnly Opens, TimeOnly Closes);
}
