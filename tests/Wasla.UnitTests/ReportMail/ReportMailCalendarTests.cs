using Wasla.Application.Reports;
using Wasla.Application.Time;
using Wasla.Domain.Enums;

namespace Wasla.UnitTests.ReportMail;

/// <summary>When report emails are due and which days they cover (WAS-215). Türkiye is UTC+3; 28 December 2026 is a Monday.</summary>
public sealed class ReportMailCalendarTests
{
    private static readonly TimeZoneInfo Turkey = TimeZoneHelper.ResolveTurkeyTimeZone();

    [Theory]
    [InlineData(ReportMailFrequency.Daily, "2026-12-28 04:59", "2026-12-27 05:00", "2026-12-26..2026-12-26", "2026-12-28 05:00")]
    [InlineData(ReportMailFrequency.Daily, "2026-12-28 05:00", "2026-12-28 05:00", "2026-12-27..2026-12-27", "2026-12-29 05:00")]
    [InlineData(ReportMailFrequency.Daily, "2026-12-28 22:30", "2026-12-28 05:00", "2026-12-27..2026-12-27", "2026-12-29 05:00")]
    [InlineData(ReportMailFrequency.Weekly, "2026-12-28 04:59", "2026-12-21 05:00", "2026-12-14..2026-12-20", "2026-12-28 05:00")]
    [InlineData(ReportMailFrequency.Weekly, "2026-12-30 12:00", "2026-12-28 05:00", "2026-12-21..2026-12-27", "2027-01-04 05:00")]
    [InlineData(ReportMailFrequency.Monthly, "2026-12-30 12:00", "2026-12-01 05:00", "2026-11-01..2026-11-30", "2027-01-01 05:00")]
    [InlineData(ReportMailFrequency.Monthly, "2027-03-01 05:00", "2027-03-01 05:00", "2027-02-01..2027-02-28", "2027-04-01 05:00")]
    public void EachFrequency_IsDueAtEightLocalTime_AboutACompletePeriod(ReportMailFrequency frequency, string now, string due, string period, string next)
    {
        static DateTime Utc(string text) => DateTime.SpecifyKind(DateTime.Parse(text, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);

        var latest = ReportMailCalendar.Latest(frequency, Utc(now), Turkey);

        Assert.Equal((Utc(due), period), (latest.DueAtUtc, FormattableString.Invariant($"{latest.PeriodStart:yyyy-MM-dd}..{latest.PeriodEnd:yyyy-MM-dd}")));
        Assert.Equal(Utc(next), ReportMailCalendar.Next(frequency, Utc(now), Turkey).DueAtUtc);
        var filter = ReportMailCalendar.FilterFor(latest.PeriodStart, latest.PeriodEnd, Utc(now), Turkey);
        Assert.True(filter.Period.IsComplete);
        Assert.Null(filter.Platform);
    }
}
