using Wasla.Domain.Enums;

namespace Wasla.Application.Reports;

/// <summary>One sending of a report email: when it is due and which local days it covers.</summary>
public sealed record ReportMailOccurrence(DateTime DueAtUtc, DateOnly PeriodStart, DateOnly PeriodEnd);

/// <summary>
/// When report emails are due (WAS-215), in the restaurant's time zone: at 08:00, daily about yesterday, on Mondays about
/// the last week from Monday to Sunday, on the first of the month about the month before. Every period is complete.
/// </summary>
public static class ReportMailCalendar
{
    public static readonly TimeOnly SendAt = new(8, 0);

    /// <summary>The latest sending that is due at <paramref name="nowUtc"/>.</summary>
    public static ReportMailOccurrence Latest(ReportMailFrequency frequency, DateTime nowUtc, TimeZoneInfo zone)
    {
        var day = OrderReportFilters.LocalToday(nowUtc, zone);
        var occurrence = On(frequency, day, zone);
        while (occurrence is null || occurrence.DueAtUtc > nowUtc)
        {
            day = day.AddDays(-1);
            occurrence = On(frequency, day, zone);
        }

        return occurrence;
    }

    /// <summary>The first sending after <paramref name="nowUtc"/>.</summary>
    public static ReportMailOccurrence Next(ReportMailFrequency frequency, DateTime nowUtc, TimeZoneInfo zone)
    {
        var day = OrderReportFilters.LocalToday(nowUtc, zone);
        var occurrence = On(frequency, day, zone);
        while (occurrence is null || occurrence.DueAtUtc <= nowUtc)
        {
            day = day.AddDays(1);
            occurrence = On(frequency, day, zone);
        }

        return occurrence;
    }

    /// <summary>The report of a period, as the report page resolves the same days.</summary>
    public static OrderReportFilter FilterFor(DateOnly start, DateOnly end, DateTime nowUtc, TimeZoneInfo zone) =>
        OrderReportFilters.Resolve(
            OrderReportFilters.PresetValue(OrderReportPreset.Custom),
            Orders.OrdersReceivedAtQueryRange.FormatWebDate(start),
            Orders.OrdersReceivedAtQueryRange.FormatWebDate(end),
            platform: null, nowUtc, zone).Filter
        ?? throw new InvalidOperationException($"No report covers {start:yyyy-MM-dd}..{end:yyyy-MM-dd}.");

    private static ReportMailOccurrence? On(ReportMailFrequency frequency, DateOnly day, TimeZoneInfo zone)
    {
        (DateOnly Start, DateOnly End)? period = frequency switch
        {
            ReportMailFrequency.Daily => (day.AddDays(-1), day.AddDays(-1)),
            ReportMailFrequency.Weekly => day.DayOfWeek == DayOfWeek.Monday ? (day.AddDays(-7), day.AddDays(-1)) : null,
            ReportMailFrequency.Monthly => day.Day == 1 ? (day.AddMonths(-1), day.AddDays(-1)) : null,
            _ => throw new ArgumentOutOfRangeException(nameof(frequency), frequency, null)
        };
        return period is { } p ? new ReportMailOccurrence(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(SendAt), zone), p.Start, p.End) : null;
    }
}
