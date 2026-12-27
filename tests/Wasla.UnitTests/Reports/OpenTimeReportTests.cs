using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.PlatformManagement;
using Wasla.Application.Reports;
using Wasla.Application.Time;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Setup;
using static Wasla.Infrastructure.Services.OpenTimeReportService;

namespace Wasla.UnitTests.Reports;

/// <summary>
/// WAS-282: what counts as open, closed and not measured. Türkiye is UTC+3; 21 December 2026 is a Monday. Hours below are
/// local.
/// </summary>
public sealed class OpenTimeReportTests
{
    private const FoodPlatform Go = FoodPlatform.TrendyolYemek;
    private const PlatformTargetStatus Open = PlatformTargetStatus.Open;
    private const PlatformTargetStatus Closed = PlatformTargetStatus.Closed;
    private static readonly TimeZoneInfo Turkey = TimeZoneHelper.ResolveTurkeyTimeZone();
    private static readonly DateTime LongAfter = Local(27, 12);

    /// <summary>Every day 10:00-22:00, and Monday night until 02:00 on Tuesday.</summary>
    private static readonly string Hours = BranchWorkingHours.Format(
        [.. Enumerable.Range(0, 7).Select(d => new PlatformWorkingPeriodView((DayOfWeek)d, new TimeOnly(10, 0), d == 1 ? new TimeOnly(2, 0) : new TimeOnly(22, 0)))])!;

    private static DateTime Local(int day, int hour, int minute = 0) => new DateTime(2026, 12, day, 0, 0, 0, DateTimeKind.Utc).AddHours(hour - 3).AddMinutes(minute);

    private static OrderReportPeriod Period(int from, int to, DateTime? now = null) =>
        OrderReportFilters.Resolve("custom", $"2026-12-{from}", $"2026-12-{to}", null, now ?? LongAfter, Turkey).Filter!.Period;

    private static string Text(OpenTimeFigures f) => FormattableString.Invariant($"{f.Open.TotalHours:0.##}/{f.Closed.TotalHours:0.##}/{f.NotMeasured.TotalHours:0.##}");

    [Fact]
    public void OnlyWorkingHoursCount_AndTheTimeBetweenReadingsIsNeitherOpenNorClosed()
    {
        var report = Build(Period(22, 22), Go,
        [
            new(Local(22, 8), Local(22, 14), Open, Hours),    // two hours before opening do not count
            new(Local(22, 14), Local(22, 15), Closed, Hours),
            new(Local(22, 17), Local(22, 23), Open, Hours)    // two unread hours before it, one hour after closing
        ], isConnected: true, LongAfter);

        // 00:00-02:00 belongs to Monday's night shift, but was before the first reading ever.
        Assert.Equal("9/1/2", Text(report.Total));
        Assert.Equal(0.9m, report.Total.OpenShare);
        Assert.Equal(10m / 12m, report.Total.Coverage);
        Assert.True(report.UsesWorkingHours);
    }

    [Fact]
    public void ANightShift_IsSplitAtMidnight_AndDaysAddUpToTheTotal()
    {
        var report = Build(Period(21, 22), Go, [new(Local(21, 0), Local(22, 24), Open, Hours)], isConnected: true, LongAfter);

        Assert.Equal(["14/0/0", "14/0/0"], report.Days.Select(d => Text(d.Figures)));
        Assert.Equal("28/0/0", Text(report.Total));
    }

    [Fact]
    public void AfterTheLastReading_TimeIsMissedUntilNow_OnlyWhileThePlatformIsConnected()
    {
        var now = Local(22, 18);
        Stretch[] stretches = [new(Local(22, 10), Local(22, 12), Open, Hours)];

        Assert.Equal("2/0/6", Text(Build(Period(22, 22, now), Go, stretches, isConnected: true, now).Total));
        Assert.Equal("2/0/0", Text(Build(Period(22, 22, now), Go, stretches, isConnected: false, now).Total));
    }

    [Fact]
    public void AStatusWaslaDoesNotKnow_IsNotMeasured_AndAPeriodAfterTheLastReadingIsMissed()
    {
        Assert.Equal("0/0/2", Text(Build(Period(22, 22), Go, [new(Local(22, 10), Local(22, 12), PlatformTargetStatus.Unrecognized, Hours)], isConnected: false, LongAfter).Total));

        var later = Build(Period(23, 23), Go, [new(Local(22, 10), Local(22, 12), Open, Hours)], isConnected: true, LongAfter);
        Assert.Equal("0/0/12", Text(later.Total));
        Assert.Null(later.Total.OpenShare);
    }

    [Fact]
    public void BeforeTheFirstReading_NothingIsMeasuredOrMissed()
    {
        var report = Build(Period(21, 23), Go, [new(Local(23, 10), Local(23, 22), Closed, Hours)], isConnected: true, LongAfter);

        Assert.Equal(["0/0/0", "0/0/0", "0/12/0"], report.Days.Select(d => Text(d.Figures)));
        Assert.Equal(0m, report.Total.OpenShare);
        Assert.Equal("0/0/0", Text(Build(Period(21, 23), Go, [], isConnected: true, LongAfter).Total));
    }

    [Fact]
    public void WithoutWorkingHours_AllMeasuredTimeCounts_AndTheReportSaysSo()
    {
        var report = Build(Period(22, 22), FoodPlatform.Yemeksepeti, [new(Local(22, 0), Local(22, 6), Closed, null), new(Local(22, 6), Local(22, 24), Open, null)], isConnected: true, LongAfter);

        Assert.Equal("18/6/0", Text(report.Total));
        Assert.False(report.UsesWorkingHours);
    }

    [Fact]
    public void ChangedWorkingHours_CountFromTheirOwnReading_AndOverlappingPeriodsCountOnce()
    {
        var shorter = BranchWorkingHours.Format([new(DayOfWeek.Tuesday, new TimeOnly(18, 0), new TimeOnly(20, 0)), new(DayOfWeek.Tuesday, new TimeOnly(19, 0), new TimeOnly(21, 0))])!;

        var report = Build(Period(22, 22), Go, [new(Local(22, 10), Local(22, 12), Open, Hours), new(Local(22, 12), Local(22, 24), Open, shorter)], isConnected: true, LongAfter);

        Assert.Equal("5/0/0", Text(report.Total));
    }

    [Fact]
    public void WorkingHours_KeepTheirMeaningAsText()
    {
        PlatformWorkingPeriodView[] week = [new(DayOfWeek.Friday, new TimeOnly(18, 30), new TimeOnly(2, 0)), new(DayOfWeek.Monday, new TimeOnly(10, 0), new TimeOnly(0, 0))];

        var text = BranchWorkingHours.Format(week);

        Assert.Equal("1 10:00-00:00;5 18:30-02:00", text);
        Assert.Equal(text, BranchWorkingHours.Format(week.Reverse().ToList()));
        Assert.Equal([week[1], week[0]], BranchWorkingHours.Parse(text!));
        Assert.Null(BranchWorkingHours.Format(null));
        Assert.Equal("", BranchWorkingHours.Format([]));
        Assert.Empty(BranchWorkingHours.Parse(""));
    }

    /// <summary>
    /// Read from the tenant's own database: a connected platform without any reading is listed as such, a removed one only
    /// for the period it has a history in, and an inactive connection is not a connected platform.
    /// </summary>
    [Fact]
    public async Task TheReport_ListsConnectedPlatforms_AndThoseWithAHistory_OfTheTenantsOwnDatabase()
    {
        var ct = TestContext.Current.CancellationToken;
        using var databases = new OperationalModeTestDatabases();
        var (tenant, other) = (Guid.NewGuid(), Guid.NewGuid());
        await using (var db = await databases.CreateAsync(tenant, ct))
        {
            db.PlatformConnections.Add(new PlatformConnection { Platform = FoodPlatform.Yemeksepeti, StoreId = "ys", EncryptedApiKey = "", EncryptedApiSecret = "", IsActive = true });
            db.PlatformBranchStatusPeriods.Add(new PlatformBranchStatusPeriod
            {
                ConnectionId = Guid.NewGuid(), Platform = Go, StoreId = "gone", Status = Open, WorkingHours = Hours, StartedAt = Local(22, 10), Until = Local(22, 12), IsCurrent = true
            });
            await db.SaveChangesAsync(ct);
        }

        var service = new OpenTimeReportService(databases, new OperationalModeTestClock { Now = LongAfter });
        OrderReportFilter Filter(int day, FoodPlatform? platform = null) => new(Period(day, day), platform);

        var both = await service.GetOpenTimeAsync(tenant, Filter(22), ct);
        Assert.Equal([(FoodPlatform.Yemeksepeti, "0/0/0"), (Go, "2/0/0")], both.Select(p => (p.Platform, Text(p.Total))));
        Assert.Equal(FoodPlatform.Yemeksepeti, Assert.Single(await service.GetOpenTimeAsync(tenant, Filter(24), ct)).Platform);
        Assert.Equal(Go, Assert.Single(await service.GetOpenTimeAsync(tenant, Filter(22, Go), ct)).Platform);
        Assert.Empty(await service.GetOpenTimeAsync(other, Filter(22), ct));
    }
}
