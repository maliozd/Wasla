using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Reports;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.Reports;

/// <summary>
/// The report page (WAS-183) through the real Web pipeline with sessions from the real login. The shared report is replaced
/// by a known one, so every figure on the page can be checked exactly and every call shows its tenant and filter. The
/// report's own calculation is covered on SQL Server by <c>OrderReportSqlServerTests</c>.
/// </summary>
public sealed class ReportsPageWebTests(ReportsPageWebTests.Hosts hosts) : IClassFixture<ReportsPageWebTests.Hosts>
{
    private async Task<string> PageAsync(string path, HttpStatusCode expected = HttpStatusCode.OK, string role = "owner")
    {
        using var response = await hosts.Client(role).GetAsync(path);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(expected == response.StatusCode, $"{path}: expected {(int)expected}, got {(int)response.StatusCode}");
        return WebUtility.HtmlDecode(body);
    }

    private void Reset(ReportMode mode = ReportMode.Known)
    {
        hosts.Reports.Calls.Clear();
        hosts.Reports.ProductCalls.Clear();
        hosts.Durations.Calls.Clear();
        hosts.OpenTime.Calls.Clear();
        hosts.Reports.CancelledProductCalls.Clear();
        hosts.Reports.Mode = mode;
    }

    [Fact]
    public async Task Overview_ShowsExactlyTheFiguresOfTheSharedReport()
    {
        Reset();
        var html = await PageAsync("/reports?preset=yesterday");

        foreach (var expected in new[]
                 {
                     "<bdi>8</bdi>", "<bdi>₺1,310.50</bdi>", "<bdi>₺262.10</bdi>", "<bdi>₺1,563.00</bdi>",
                     "5 delivered orders",
                     "<bdi>62.5%</bdi>", "<bdi>12.5%</bdi>"
                 })
            Assert.Contains(expected, html, StringComparison.Ordinal);
        Assert.Contains("They are not profit, payouts or net income.", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Filters_ReachTheSharedReport_ForTheSignedInTenant()
    {
        Reset();
        await PageAsync("/reports/content?preset=custom&startDate=2026-10-01&endDate=2026-10-05&platform=yemeksepeti");

        var call = Assert.Single(hosts.Reports.Calls);
        Assert.Equal(hosts.AlphaId, call.TenantId);
        Assert.Equal(OrderReportPreset.Custom, call.Filter.Period.Preset);
        Assert.Equal(new DateOnly(2026, 10, 1), call.Filter.Period.StartDate);
        Assert.Equal(new DateOnly(2026, 10, 5), call.Filter.Period.EndDate);
        Assert.Equal(FoodPlatform.Yemeksepeti, call.Filter.Platform);
    }

    [Fact]
    public async Task NoFilter_IsTheLast30Days()
    {
        Reset();
        await PageAsync("/reports");

        var call = Assert.Single(hosts.Reports.Calls);
        Assert.Equal(OrderReportPreset.Last30Days, call.Filter.Period.Preset);
        Assert.Null(call.Filter.Platform);
    }

    [Fact]
    public async Task ContentEndpoint_ReturnsTheResultWithoutTheLayout()
    {
        Reset();
        var html = await PageAsync("/reports/content?preset=yesterday");

        Assert.Contains("data-rpt-result-root", html, StringComparison.Ordinal);
        Assert.Contains("data-rpt-period-source", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<html", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Platforms_BreakTheSameFiguresDownByPlatform_ThroughTheSharedReport()
    {
        Reset();
        var html = await PageAsync("/reports?preset=last7days&section=platforms");

        foreach (var expected in new[]
                 {
                     "<bdi>₺900.30</bdi>", "<bdi>68.7%</bdi>", "<bdi>₺300.10</bdi>", "<bdi>25.0%</bdi>",
                     "<bdi>₺410.20</bdi>", "<bdi>31.3%</bdi>", "<bdi>₺205.10</bdi>"
                 })
            Assert.Contains(expected, html, StringComparison.Ordinal);

        // One read holds the summary, the platform rows and the daily charts.
        var call = Assert.Single(hosts.Reports.Calls);
        Assert.Null(call.Filter.Platform);
    }

    /// <summary>The orders change after every read, so a page built from two reads would show two different pictures.</summary>
    [Theory]
    [InlineData("", 4, 3, 7)]
    [InlineData("&platform=TrendyolYemek", 4, 0, 4)]
    [InlineData("&platform=Yemeksepeti", 0, 3, 3)]
    public async Task PlatformSummaryAndDailyFigures_ComeFromOneRead_WhileOrdersChange(string platform, int trendyol, int yemeksepeti, int total)
    {
        Reset(ReportMode.ChangesAfterEveryRead);
        var html = await PageAsync($"/reports?preset=custom&startDate=2026-10-06&endDate=2026-10-08&section=platforms{platform}");

        Assert.Single(hosts.Reports.Calls);

        var perDay = Regex.Matches(html, """<td class="wasla-table__num"><bdi>(\d+)</bdi></td>""").Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
        var columns = new[] { trendyol, yemeksepeti }.Count(c => c > 0);
        Assert.Equal(3 * columns, perDay.Length);
        Assert.Equal(total, perDay.Sum());

        // Rows are newest first and platforms are in the order of the platform table: the second day holds one order of each platform.
        var expected = new[] { trendyol, yemeksepeti }.Where(c => c > 0).ToArray();
        Assert.Equal(expected.Select(c => c - 1), perDay.Skip(columns * 2).Take(columns));
        Assert.Equal(expected.Select(_ => 1), perDay.Skip(columns).Take(columns));
        Assert.Equal(expected.Select(_ => 0), perDay.Take(columns));
        Assert.Contains($"<bdi>{total}</bdi>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AmountsAboveTheIntegerRange_RenderExactly_OnEverySection()
    {
        Reset(ReportMode.Large);
        foreach (var section in new[] { "overview", "platforms", "cancellations" })
        {
            var html = await PageAsync($"/reports?preset=custom&startDate=2026-10-06&endDate=2026-10-08&section={section}");
            Assert.DoesNotContain("data-state=\"Failed\"", html, StringComparison.Ordinal);
        }

        var overview = await PageAsync("/reports?preset=custom&startDate=2026-10-06&endDate=2026-10-08");
        Assert.Contains("<bdi>₺3,000,000,000.57</bdi>", overview, StringComparison.Ordinal);
        Assert.Contains("<bdi>₺4,000,000,000</bdi>", overview, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("?preset=CUSTOM&startDate=2026-10-01&endDate=2026-10-05", "?preset=custom&startDate=2026-10-01&endDate=2026-10-05", "")]
    [InlineData("?preset=CuStOm&startDate=2026-10-01&endDate=2026-10-05&compare=1", "?preset=custom&startDate=2026-10-01&endDate=2026-10-05&compare=1", "")]
    [InlineData("?PRESET=Yesterday", "?preset=yesterday", "")]
    [InlineData("?preset=LAST30DAYS", "", "")]
    [InlineData("?platform=3", "?platform=TrendyolYemek", "TrendyolYemek")]
    [InlineData("?platform=0001", "?platform=Yemeksepeti", "Yemeksepeti")]
    [InlineData("?platform=trendyolyemek", "?platform=TrendyolYemek", "TrendyolYemek")]
    [InlineData("?Platform=YEMEKSEPETI", "?platform=Yemeksepeti", "Yemeksepeti")]
    [InlineData("?preset=TODAY&platform=1&section=PLATFORMS", "?preset=today&platform=Yemeksepeti", "Yemeksepeti")]
    public async Task EverySupportedForm_IsRenderedInItsOneCanonicalForm(string submitted, string canonical, string option)
    {
        Reset();
        foreach (var path in new[] { "/reports", "/reports/content" })
            Assert.Contains($"data-query=\"{canonical}\"", await PageAsync(path + submitted), StringComparison.Ordinal);

        var html = await PageAsync("/reports" + submitted);
        Assert.Contains($"href=\"/reports{canonical}{(canonical.Length == 0 ? "?" : "&")}section=cancellations\"", html, StringComparison.Ordinal);
        if (option.Length > 0)
            Assert.Contains($"<option value=\"{option}\" selected", html, StringComparison.Ordinal);

        // The filter that ran is the one the page shows.
        Assert.All(hosts.Reports.Calls, c => Assert.Equal(option.Length == 0 ? null : Enum.Parse<FoodPlatform>(option), c.Filter.Platform));
    }

    [Theory]
    [InlineData("?platform=1&platform=2")]
    [InlineData("?PLATFORM=1&platform=1")]
    [InlineData("?preset=today&preset=today")]
    [InlineData("?preset=custom&startDate=2026-10-01&startDate=2026-10-01&endDate=2026-10-05")]
    [InlineData("?platform=%203")]
    [InlineData("?platform=3%20")]
    [InlineData("?platform=%2B3")]
    [InlineData("?platform=-3")]
    [InlineData("?platform=5")]
    [InlineData("?preset=%20custom&startDate=2026-10-01&endDate=2026-10-05")]
    [InlineData("?preset=CUSTOM%20&startDate=2026-10-01&endDate=2026-10-05")]
    [InlineData("?preset=CUSTOM&startDate=2026-10-01")]
    [InlineData("?preset=CUSTOM&startDate=%202026-10-01&endDate=2026-10-05")]
    [InlineData("?preset=TODAY&startDate=2026-10-01")]
    public async Task RefusedForms_StayRefused_AndAreNotRepairedByAnyLink(string submitted)
    {
        Reset();
        foreach (var path in new[] { "/reports", "/reports/content" })
        {
            var html = await PageAsync(path + submitted, HttpStatusCode.BadRequest);
            Assert.Contains("data-state=\"InvalidFilter\"", html, StringComparison.Ordinal);
        }

        var page = await PageAsync("/reports" + submitted, HttpStatusCode.BadRequest);
        var written = Regex.Match(page, "data-query=\"([^\"]*)\"").Groups[1].Value;
        Assert.NotEmpty(written);
        foreach (var query in new[] { written, Regex.Match(page, "href=\"/reports([^\"]*)\"[^>]*data-rpt-section=\"cancellations\"").Groups[1].Value })
            await PageAsync("/reports/content" + query, HttpStatusCode.BadRequest);

        Assert.Empty(hosts.Reports.Calls);
    }

    [Fact]
    public async Task OnePlatformSelected_OffersAllPlatforms_AndRunsOneReport()
    {
        Reset();
        var html = await PageAsync("/reports?preset=last7days&platform=TrendyolYemek&section=platforms");

        Assert.Contains("Show all platforms", html, StringComparison.Ordinal);
        Assert.Single(hosts.Reports.Calls);
    }

    [Fact]
    public async Task Cancellations_ShowTheCombinedCountAndRate_OverAllOrders()
    {
        Reset();
        var html = await PageAsync("/reports?preset=yesterday&section=cancellations");

        Assert.Contains("12.5% of all orders (1 / 8)", html, StringComparison.Ordinal);
        Assert.Contains("Cancelled and rejected orders are counted together.", html, StringComparison.Ordinal);
        Assert.Contains("orders in progress included", html, StringComparison.Ordinal);
    }

    private static string Figure(string html, string marker, int index = 0)
    {
        var at = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(at >= 0, $"{marker} is not on the page.");
        var next = html.IndexOf("</li>", at, StringComparison.Ordinal);
        var row = html[at..(next < 0 ? html.Length : next)];
        return Regex.Matches(row, "<bdi>([^<]*)</bdi>")[index].Groups[1].Value;
    }

    /// <summary>WAS-414 and WAS-417: the own channel's reasons have their words, and an unanswered order is no rejection and misses nothing.</summary>
    [Fact]
    public async Task Cancellations_OfTheOwnChannel_NameItsReasons_AndTheUnansweredOrders()
    {
        Reset(ReportMode.OwnChannel);
        var html = await PageAsync("/reports?preset=last7days&section=cancellations");

        Assert.Equal("1", Figure(html, "data-rpt-ending=\"known-rejected\""));
        Assert.Equal("2", Figure(html, "data-rpt-ending=\"known-cancelled\""));
        Assert.Equal("2", Figure(html, "data-rpt-unanswered"));
        Assert.Contains("Cancelled because it was not answered", html, StringComparison.Ordinal);
        Assert.Contains("Item unavailable", html, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Own channel\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-rpt-missing-data-note", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancellations_MixedCoverage_ShowTheSplitAndTheReasons_ThroughTheSharedReport()
    {
        Reset(ReportMode.MixedEndings);
        var html = await PageAsync("/reports?preset=last7days&section=cancellations");

        Assert.Single(hosts.Reports.Calls);

        // The combined figure stays, and the three groups add up to it.
        Assert.Contains("10 of all orders".Replace("10", "76.9%"), html, StringComparison.Ordinal);
        Assert.Contains("Cancelled and rejected orders are counted together.", html, StringComparison.Ordinal);
        Assert.Equal("3", Figure(html, "data-rpt-ending=\"known-rejected\""));
        Assert.Equal("30.0%", Figure(html, "data-rpt-ending=\"known-rejected\"", 1));
        Assert.Equal("2", Figure(html, "data-rpt-ending=\"known-cancelled\""));
        Assert.Equal("5", Figure(html, "data-rpt-ending=\"unknown\""));
        Assert.Equal("50.0%", Figure(html, "data-rpt-ending=\"unknown\"", 1));
        Assert.Equal("2", Figure(html, "data-rpt-unknown=\"restaurant\""));
        Assert.Equal("3", Figure(html, "data-rpt-unknown=\"none\""));

        // A known origin is not presented as a known action, and a cause is not presented as a person.
        Assert.Contains("A known origin is not always a known action", html, StringComparison.Ordinal);
        Assert.Contains("It does not say who cancelled it.", html, StringComparison.Ordinal);
        Assert.Contains("Older records, and orders a platform reported without these details, may have no classification or reason.", html, StringComparison.Ordinal);

        // Reasons are kept per platform, with their documented labels, and shares include the orders with no reason.
        Assert.Contains("Cancelled or rejected with a reason: 5 / 10 (50.0%)", html, StringComparison.Ordinal);
        var trendyol = html[html.IndexOf("data-rpt-reason-group=\"TrendyolYemek\"", StringComparison.Ordinal)..html.IndexOf("data-rpt-reason-group=\"Yemeksepeti\"", StringComparison.Ordinal)];
        Assert.Contains("Cancelled or rejected with a reason: 5 / 8 (62.5%)", trendyol, StringComparison.Ordinal);
        Assert.Contains("Supply problem", trendyol, StringComparison.Ordinal);
        Assert.Contains("Code 621", trendyol, StringComparison.Ordinal);
        Assert.Contains("Customer asked to cancel", trendyol, StringComparison.Ordinal);
        Assert.Equal("3", Figure(trendyol, "data-rpt-reason=\"621\""));
        Assert.Equal("37.5%", Figure(trendyol, "data-rpt-reason=\"621\"", 1));
        Assert.Equal("3", Figure(trendyol, "data-rpt-reason-missing"));
        Assert.Equal("37.5%", Figure(trendyol, "data-rpt-reason-missing", 1));

        var yemeksepeti = html[html.IndexOf("data-rpt-reason-group=\"Yemeksepeti\"", StringComparison.Ordinal)..];
        Assert.Equal("2", Figure(yemeksepeti, "data-rpt-reason-missing"));
        // Yemeksepeti has a reason list since WAS-306, so its group no longer says it has none.
        Assert.DoesNotContain("data-rpt-no-reason-list", yemeksepeti, StringComparison.Ordinal);
        Assert.DoesNotContain("data-rpt-reason=", yemeksepeti, StringComparison.Ordinal);
        Assert.DoesNotContain("data-rpt-no-reasons", html, StringComparison.Ordinal);

        Assert.Contains("data-rpt-ending-platform=\"TrendyolYemek\"", html, StringComparison.Ordinal);
        Assert.Contains("Known rejections</th>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancellations_AllReasonsUnknown_ShowMissingData_NotZeroOccurrences()
    {
        Reset(ReportMode.AllUnknown);
        var html = await PageAsync("/reports?preset=yesterday&section=cancellations");

        Assert.Equal("4", Figure(html, "data-rpt-ending=\"unknown\""));
        Assert.Equal("100.0%", Figure(html, "data-rpt-ending=\"unknown\"", 1));
        Assert.Equal("0", Figure(html, "data-rpt-ending=\"known-rejected\""));
        Assert.Contains("data-rpt-no-reasons", html, StringComparison.Ordinal);
        Assert.Contains("No reasons have been recorded", html, StringComparison.Ordinal);
        Assert.Contains("Cancelled or rejected with a reason: 0 / 4 (0.0%)", html, StringComparison.Ordinal);
        Assert.Contains("data-rpt-missing-data-note", html, StringComparison.Ordinal);
        Assert.Equal("4", Figure(html, "data-rpt-reason-missing"));
        Assert.DoesNotContain("data-rpt-reason=", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancellations_None_IsItsOwnState_WithNoSplitOrReasons()
    {
        Reset(ReportMode.NoneCompleted);
        var html = await PageAsync("/reports?preset=yesterday&section=cancellations");

        Assert.Contains("data-rpt-no-cancellations", html, StringComparison.Ordinal);
        Assert.Contains("No cancelled or rejected orders in this period", html, StringComparison.Ordinal);
        foreach (var absent in new[] { "data-rpt-breakdown=\"ending\"", "data-rpt-breakdown=\"reasons\"", "data-rpt-missing-data-note", "data-rpt-reason-missing" })
            Assert.DoesNotContain(absent, html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancellations_DailyTable_CarriesTheSplit_ForEveryDay()
    {
        Reset(ReportMode.MixedEndings);
        var html = await PageAsync("/reports?preset=custom&startDate=2026-10-06&endDate=2026-10-07&section=cancellations");

        var daily = html[html.IndexOf("data-rpt-panel=\"cancel-daily\"", StringComparison.Ordinal)..];
        var rows = Regex.Matches(daily, "<tr>\\s*<th scope=\"row\">.*?</tr>", RegexOptions.Singleline);
        Assert.Equal(2, rows.Count);
        int[] Cells(int row) => Regex.Matches(rows[row].Value, "<bdi>([\\d,]+)</bdi>").Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();

        // Newest first: cancelled, known rejected, known cancelled, unknown, reason missing, orders.
        Assert.Equal([0, 0, 0, 0, 0, 0], Cells(0));
        Assert.Equal([10, 3, 2, 5, 5, 13], Cells(1));
    }

    [Fact]
    public async Task NoOrders_IsItsOwnState_WithNoRateOrFigures()
    {
        Reset(ReportMode.Empty);
        var html = await PageAsync("/reports?preset=yesterday&section=cancellations");

        Assert.Contains("No orders in this period", html, StringComparison.Ordinal);
        Assert.Contains("data-state=\"NoOrders\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("of all orders", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoCompletedOrders_ShowNoAverage_WithItsReason()
    {
        Reset(ReportMode.NoneCompleted);
        var html = await PageAsync("/reports?preset=yesterday");

        Assert.Contains("Not calculated, no orders were delivered", html, StringComparison.Ordinal);
        Assert.Contains($"<bdi>{ReportFormatNoValue}</bdi>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<bdi>₺0.00</bdi>\r\n</dd>", html, StringComparison.Ordinal);
    }

    private const string ReportFormatNoValue = "—";

    [Theory]
    [InlineData("?platform=%20", "PlatformInvalid", "The selected platform is not recognised.")]
    [InlineData("?preset=last90days", "UnknownPreset", "The selected period is not recognised.")]
    [InlineData("?preset=custom&startDate=2026-10-05&endDate=2026-10-01", "RangeInverted", "The end date cannot be before the start date.")]
    [InlineData("?preset=custom&startDate=2026-01-01&endDate=2026-10-01", "RangeTooLong", "You can select at most 92 days.")]
    [InlineData("?preset=custom&startDate=2026-10-01&endDate=2099-01-01", "RangeInFuture", "A day after today cannot be selected.")]
    [InlineData("?platform=1&platform=2", "DuplicateParameter", "The link contains the same filter more than once.")]
    public async Task InvalidFilter_Answers400_WithItsMessage_AndRunsNoReport(string query, string code, string message)
    {
        Reset();
        foreach (var path in new[] { "/reports", "/reports/content" })
        {
            var html = await PageAsync(path + query, HttpStatusCode.BadRequest);
            Assert.True(html.Contains(message, StringComparison.Ordinal), $"{path}{query} ({code}) lacks its message");
            Assert.Contains("data-state=\"InvalidFilter\"", html, StringComparison.Ordinal);
        }

        Assert.Empty(hosts.Reports.Calls);
    }

    [Fact]
    public async Task ReportFailure_IsDistinctFromNoOrders_OnTheContentRouteAndThePage()
    {
        Reset(ReportMode.Fail);
        await PageAsync("/reports/content?preset=yesterday", HttpStatusCode.InternalServerError);

        var html = await PageAsync("/reports?preset=yesterday");
        Assert.Contains("data-state=\"Failed\"", html, StringComparison.Ordinal);
        Assert.Contains("data-rpt-retry", html, StringComparison.Ordinal);
        Assert.Contains("This does not mean you have no orders.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("No orders in this period", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Comparison_OfACompletePeriod_ReadsTheEqualPrecedingPeriod_WithExplicitDates()
    {
        Reset();
        var html = await PageAsync("/reports?preset=custom&startDate=2026-10-06&endDate=2026-10-10&compare=1");

        var calls = hosts.Reports.Calls.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal(new DateOnly(2026, 10, 1), calls[1].Filter.Period.StartDate);
        Assert.Equal(new DateOnly(2026, 10, 5), calls[1].Filter.Period.EndDate);
        Assert.Contains("6 Oct - 10 Oct 2026", html, StringComparison.Ordinal);
        Assert.Contains("1 Oct - 5 Oct 2026", html, StringComparison.Ordinal);
        Assert.Contains("data-compare-active=\"true\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Comparison_AgainstAZeroBaseline_ShowsNoPercentage()
    {
        Reset(ReportMode.PreviousEmpty);
        var html = await PageAsync("/reports?preset=custom&startDate=2026-10-06&endDate=2026-10-10&compare=1");

        Assert.Contains("Not comparable", html, StringComparison.Ordinal);
        Assert.DoesNotContain("bi-arrow-up", html, StringComparison.Ordinal);
        Assert.DoesNotContain("bi-arrow-down", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Comparison_OfAPeriodThatIncludesToday_IsNotMade_AndOffersCompleteDays()
    {
        Reset();
        var html = await PageAsync("/reports?preset=last7days&compare=1");

        Assert.Single(hosts.Reports.Calls);
        Assert.Contains("This period cannot be compared because today is not over.", html, StringComparison.Ordinal);
        Assert.Contains("Use the last 7 complete days", html, StringComparison.Ordinal);
        Assert.Contains("data-compare-active=\"false\"", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// Busy hours (WAS-197) are one read of the shared report's orders: every cell, the scale and the table show the same
    /// counts, only weekdays of the period are listed, and hours without any order are folded.
    /// </summary>
    [Fact]
    public async Task Hours_ShowTheOrdersOfTheSharedReport_ByWeekdayAndHour_InOneRead()
    {
        Reset();
        var html = await PageAsync("/reports?preset=yesterday&section=hours");

        var call = Assert.Single(hosts.Reports.Calls);
        Assert.Equal(hosts.AlphaId, call.TenantId);
        var weekday = CultureInfo.GetCultureInfo("en-US").DateTimeFormat.GetDayName(call.Filter.Period.StartDate.DayOfWeek);
        Assert.Contains("<bdi>00:00-01:00</bdi>", html, StringComparison.Ordinal);
        Assert.Contains($"Busiest: {weekday} 00:00-01:00, 4 orders", html, StringComparison.Ordinal);
        Assert.Contains("8.0 orders a day on average", html, StringComparison.Ordinal);
        Assert.Contains("does not mean the business was closed", html, StringComparison.Ordinal);
        var map = html[html.IndexOf("class=\"rpt-heat\"", StringComparison.Ordinal)..html.IndexOf("rpt-heat-scale", StringComparison.Ordinal)];
        // Orders at 00:00 and 19:00 only: the hours between and after them are one line each, and the table keeps all 24.
        Assert.Equal(2, Regex.Matches(map, "rpt-heat__cell--").Count);
        Assert.Equal(2, Regex.Matches(map, "rpt-heat__cell--5\"[^>]*><bdi>4</bdi>").Count);
        Assert.Equal(["01:00-19:00", "20:00-24:00"], Regex.Matches(map, "([0-9:-]+) no orders").Select(m => m.Groups[1].Value));
        Assert.Contains("folded: 01:00-19:00, 20:00-24:00.", html, StringComparison.Ordinal);
        Assert.Equal(24, Regex.Matches(html, "<th scope=\"row\"><bdi>[0-9]{2}:00-").Count);

        Reset(ReportMode.Empty);
        Assert.Contains("No orders in this period", await PageAsync("/reports?preset=yesterday&section=hours"), StringComparison.Ordinal);
        Reset(ReportMode.Fail);
        Assert.Contains("data-state=\"Failed\"", await PageAsync("/reports?preset=yesterday&section=hours"), StringComparison.Ordinal);
    }

    /// <summary>
    /// Products (WAS-198): one list joins a name over the platforms and says each one's part, a chosen platform keeps its own spelling, item amounts
    /// are never called order values, and a stored name is only ever text.
    /// </summary>
    [Fact]
    public async Task Products_ShowOneList_WithEachPlatformsPart_AndTheHours()
    {
        Reset();
        var html = await RawAsync("/reports?preset=yesterday&section=products");

        Assert.Equal(hosts.AlphaId, Assert.Single(hosts.Reports.ProductCalls).TenantId);
        Assert.Matches("data-name=\"Lahmacun\" data-rank-quantity=\"1\" data-rank-amount=\"2\"", html);
        Assert.Contains("data-group=\"total\" data-sort=\"quantity\"", html, StringComparison.Ordinal);
        Assert.Contains("12 sold", html, StringComparison.Ordinal);
        var parts = html[html.IndexOf("data-name=\"Lahmacun\"", StringComparison.Ordinal)..];
        Assert.True(parts.IndexOf("Trendyol Go", StringComparison.Ordinal) < parts.IndexOf("Yemeksepeti", StringComparison.Ordinal));
        Assert.Contains("<bdi class=\"rpt-by-quantity\">7</bdi><bdi class=\"rpt-by-amount\">₺665.00</bdi>", WebUtility.HtmlDecode(parts), StringComparison.Ordinal);
        Assert.DoesNotContain("LAHMACUN", html, StringComparison.Ordinal);
        Assert.Contains("Product without a name", html, StringComparison.Ordinal);
        // The busiest hour, 12:00 with 7 items, is the pressed one, and only its products are shown.
        Assert.Matches("data-rpt-product-hour=\"12\" aria-pressed=\"true\" tabindex=\"0\"", html);
        Assert.Equal(["12", "19", "21"], Regex.Matches(html, "data-rpt-product-hour=\"(\\d+)\"").Select(m => m.Groups[1].Value));
        Assert.Equal(["19", "21"], Regex.Matches(html, "data-rpt-product-hour-list=\"(\\d+)\" hidden").Select(m => m.Groups[1].Value));
        Assert.DoesNotContain("<b>K", html, StringComparison.Ordinal);
        Assert.Contains("The item amount adds up product lines only", html, StringComparison.Ordinal);
        Assert.Contains("a product written differently or renamed is listed separately", html, StringComparison.Ordinal);

        var one = await RawAsync("/reports?preset=yesterday&platform=Yemeksepeti&section=products");
        Assert.Contains("data-name=\"LAHMACUN\"", one, StringComparison.Ordinal);
        Assert.Contains("data-group=\"one\"", one, StringComparison.Ordinal);
        Assert.DoesNotContain("data-rpt-rank-show", one, StringComparison.Ordinal);

        Reset(ReportMode.NoneCompleted);
        Assert.Contains("No products sold in this period", await RawAsync("/reports?preset=yesterday&section=products"), StringComparison.Ordinal);
    }

    /// <summary>
    /// Open time (WAS-282): the share is of the measured working time and stands beside its coverage, a platform that was
    /// never read says so without a figure, and the section does not need any order.
    /// </summary>
    [Fact]
    public async Task OpenTime_ShowsItsCoverage_AndNoFigureForAPlatformThatWasNeverRead()
    {
        Reset(ReportMode.Empty);
        var html = await PageAsync("/reports?preset=last7days&section=opentime");

        Assert.Equal(hosts.AlphaId, Assert.Single(hosts.OpenTime.Calls).TenantId);
        var yemeksepeti = html[html.IndexOf("data-rpt-open-time=\"Yemeksepeti\"", StringComparison.Ordinal)..html.IndexOf("data-rpt-open-time=\"TrendyolYemek\"", StringComparison.Ordinal)];
        Assert.Contains("Nothing measured in this period", yemeksepeti, StringComparison.Ordinal);
        Assert.Contains("The past is not estimated", yemeksepeti, StringComparison.Ordinal);
        Assert.DoesNotContain("%", yemeksepeti, StringComparison.Ordinal);

        var trendyol = html[html.IndexOf("data-rpt-open-time=\"TrendyolYemek\"", StringComparison.Ordinal)..];
        foreach (var text in new[] { "<bdi>90.0%</bdi>", "<bdi>83.3%</bdi>", "10 h. Out of 12 h", "Open 9 h, Closed 1 h, Not measured 2 h", "not the platform's own figure", "every 5 minutes", "Only the working hours set on the platform count" })
            Assert.Contains(text, trendyol, StringComparison.Ordinal);
        Assert.Equal(7, Regex.Matches(trendyol, "data-rpt-col ").Count);
    }

    /// <summary>
    /// Times (WAS-202): every stage says how many orders it measured, times appear only with enough of them, and what is not
    /// exact or was left out is said.
    /// </summary>
    [Fact]
    public async Task Durations_ShowTheirCoverage_AndNoTimeWithoutEnoughMeasurements()
    {
        Reset();
        var html = await PageAsync("/reports?preset=yesterday&section=durations");

        Assert.Equal(hosts.AlphaId, Assert.Single(hosts.Durations.Calls).TenantId);
        string Stage(string name)
        {
            var from = html[html.IndexOf($"data-rpt-stage=\"{name}\"", StringComparison.Ordinal)..];
            return from[..from.IndexOf("</section>", StringComparison.Ordinal)];
        }

        var acceptance = Stage("Acceptance");
        foreach (var text in new[] { "1 min 35 sec", "4 min", "160 of 200 orders measured (80.0%)", "40 orders were approved automatically and are not part of this time." })
            Assert.Contains(text, acceptance, StringComparison.Ordinal);
        var preparation = Stage("Preparation");
        foreach (var text in new[] { "Not enough measurements", "from 20 measured orders on", "12 of 180 orders measured", "3 orders were left out" })
            Assert.Contains(text, preparation, StringComparison.Ordinal);
        Assert.DoesNotContain("Typical time", preparation, StringComparison.Ordinal);
        var courier = Stage("CourierWait");
        Assert.Contains("Nothing is estimated for older orders", courier, StringComparison.Ordinal);
        Assert.DoesNotContain("Typical time", courier, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Durations_WithOnlyAutomaticApprovals_SayThatNobodyApprovedByHand()
    {
        Reset();
        var stages = hosts.Durations.Stages;
        try
        {
            hosts.Durations.Stages = [new(OrderDurationStage.Acceptance, 0, 0, 0, 30, null, null)];
            var html = await PageAsync("/reports?preset=yesterday&section=durations");
            Assert.Contains("No order was approved by hand", html, StringComparison.Ordinal);
            Assert.Contains("30 orders were approved automatically", html, StringComparison.Ordinal);
            Assert.DoesNotContain("orders measured", html, StringComparison.Ordinal);
        }
        finally
        {
            hosts.Durations.Stages = stages;
        }
    }

    /// <summary>
    /// WAS-281: the products of cancelled orders are counts beside their base, with the split and the stock reason, and the
    /// page says that they are not the cause. They are read only when something was cancelled.
    /// </summary>
    [Fact]
    public async Task Cancellations_ListTheProductsOfThoseOrders_WithoutCallingThemTheCause()
    {
        Reset(ReportMode.MixedEndings);
        var html = await RawAsync("/reports?preset=yesterday&section=cancellations");

        Assert.Equal(hosts.AlphaId, Assert.Single(hosts.Reports.CancelledProductCalls).TenantId);
        var list = html[html.IndexOf("data-rpt-cancelled-products", StringComparison.Ordinal)..];
        Assert.Contains("&lt;i&gt;Lahmacun&lt;/i&gt;", list, StringComparison.Ordinal);
        // Only the endings that happened are named: the second product's are all unknown.
        Assert.Contains("Rejected 3 \u00B7 Cancelled 2 \u00B7 Not known which 1</span>", WebUtility.HtmlDecode(list), StringComparison.Ordinal);
        Assert.Contains(">Not known which 2</span>", list, StringComparison.Ordinal);
        Assert.DoesNotContain("Rejected 0", list, StringComparison.Ordinal);
        Assert.Contains("<bdi class=\"rpt-by-quantity\">4</bdi>", list, StringComparison.Ordinal);
        Assert.Contains("data-rpt-rank-show=\"platforms\"", html, StringComparison.Ordinal);
        Assert.Contains("<bdi>12.5%</bdi> <bdi class=\"rpt-rank__of\" dir=\"ltr\">6 / 48</bdi>", list, StringComparison.Ordinal);
        Assert.Contains("A product on this list is not the reason the order ended", list, StringComparison.Ordinal);
        Assert.Contains("It does not say which product was missing", list, StringComparison.Ordinal);

        Reset(ReportMode.NoneCompleted);
        Assert.DoesNotContain("data-rpt-cancelled-products", await RawAsync("/reports?preset=yesterday&section=cancellations"), StringComparison.Ordinal);
        await RawAsync("/reports?preset=yesterday");
        Assert.Empty(hosts.Reports.CancelledProductCalls);
    }

    /// <summary>The page as sent, so encoded text stays encoded.</summary>
    private async Task<string> RawAsync(string path)
    {
        using var response = await hosts.Client("owner").GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task UnsupportedWork_IsNotOnThePage()
    {
        Reset();
        var html = await PageAsync("/reports");

        foreach (var section in new[] { "data-rpt-section=\"overview\"", "data-rpt-section=\"platforms\"", "data-rpt-section=\"products\"", "data-rpt-section=\"hours\"", "data-rpt-section=\"durations\"", "data-rpt-section=\"opentime\"", "data-rpt-section=\"cancellations\"" })
            Assert.Contains(section, html, StringComparison.Ordinal);
        Assert.Equal(7, html.Split("data-rpt-section=").Length - 1);
        // The export (WAS-184) offers the shipped report only: CSV, PDF and Excel (ReportsExportWebTests).
        Assert.Equal(["csv", "pdf", "xlsx"], System.Text.RegularExpressions.Regex.Matches(html, "data-rpt-export=\"([a-z]+)\"").Select(m => m.Groups[1].Value));
        foreach (var absent in new[] { "Reason" })
            Assert.DoesNotContain(absent, html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("owner", HttpStatusCode.OK)]
    [InlineData("manager", HttpStatusCode.OK)]
    [InlineData("viewer", HttpStatusCode.OK)]
    [InlineData("kitchen", HttpStatusCode.Redirect)]
    [InlineData("cashier", HttpStatusCode.Redirect)]
    public async Task OnlyReportRoles_ReachThePageAndItsData(string role, HttpStatusCode expected)
    {
        Reset();
        foreach (var path in new[] { "/reports?preset=yesterday", "/reports/content?preset=yesterday", "/reports/content?preset=yesterday&section=cancellations", "/reports/content?preset=yesterday&section=hours", "/reports/content?preset=yesterday&section=products", "/reports/content?preset=yesterday&section=durations", "/reports/content?preset=yesterday&section=opentime" })
        {
            using var response = await hosts.Client(role).GetAsync(path);
            Assert.Equal(expected, response.StatusCode);
            if (expected == HttpStatusCode.Redirect)
                Assert.Contains("access-denied", response.Headers.Location!.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(expected == HttpStatusCode.OK ? 7 : 0, hosts.Reports.Calls.Count);
        Assert.Equal(expected == HttpStatusCode.OK ? 1 : 0, hosts.OpenTime.Calls.Count);
        Assert.Equal(expected == HttpStatusCode.OK ? 1 : 0, hosts.Durations.Calls.Count);
        Assert.Equal(expected == HttpStatusCode.OK ? 1 : 0, hosts.Reports.ProductCalls.Count);
    }

    [Fact]
    public async Task SignedOut_IsSentToLogin_AndRunsNoReport()
    {
        Reset();
        using var client = hosts.AnonymousClient();
        using var response = await client.GetAsync("/reports/content");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/auth/login", response.Headers.Location!.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(hosts.Reports.Calls);
    }

    [Fact]
    public async Task EachTenant_ReadsOnlyItsOwnReport_AndASessionDoesNotCrossHosts()
    {
        Reset();
        await PageAsync("/reports/content?preset=yesterday&section=cancellations");
        await PageAsync("/reports/content?preset=yesterday&section=cancellations", role: "beta");
        Assert.Equal(new[] { hosts.AlphaId, hosts.BetaId }, hosts.Reports.Calls.Select(c => c.TenantId));

        Reset();
        using var replay = hosts.AlphaCookiesOnBetaHost();
        using var crossed = await replay.GetAsync("/reports/content?preset=yesterday");
        Assert.NotEqual(HttpStatusCode.OK, crossed.StatusCode);
        Assert.Empty(hosts.Reports.Calls);
    }

    [Fact]
    public async Task Navigation_ListsReports_OnlyForReportRoles()
    {
        Reset();
        var owner = await PageAsync("/dashboard");
        Assert.Contains("href=\"/reports\"", owner, StringComparison.Ordinal);

        var kitchen = await PageAsync("/orders", role: "kitchen");
        Assert.DoesNotContain("href=\"/reports\"", kitchen, StringComparison.Ordinal);
    }

    public enum ReportMode
    {
        Known,
        Empty,
        NoneCompleted,
        PreviousEmpty,
        ChangesAfterEveryRead,
        Large,
        Fail,
        MixedEndings,
        AllUnknown,
        OwnChannel
    }

    public sealed class Hosts : IAsyncLifetime
    {
        private readonly Dictionary<string, TenantSessionClient> _clients = new(StringComparer.Ordinal);
        private TenantSessionWebHost _web = null!;

        public FixedReports Reports { get; } = new();

        public FixedDurations Durations { get; } = new();

        public FixedOpenTime OpenTime { get; } = new();

        public Guid AlphaId => _web.AlphaId;

        public Guid BetaId => _web.BetaId;

        internal TenantSessionClient Client(string role) => _clients[role];

        internal TenantSessionClient AnonymousClient() => _web.Client(TenantSessionWebHost.AlphaHost);

        internal TenantSessionClient AlphaCookiesOnBetaHost() => _clients["owner"].ReplayTo(_web.BaseAddress, TenantSessionWebHost.BetaHost);

        public async ValueTask InitializeAsync()
        {
            _web = await TenantSessionWebHost.StartAsync(configureServices: services =>
            {
                services.RemoveAll<IOrderReportService>();
                services.AddSingleton<IOrderReportService>(Reports);
                services.RemoveAll<IOrderHoursReportService>();
                services.AddSingleton<IOrderHoursReportService>(Reports);
                services.RemoveAll<IProductReportService>();
                services.AddSingleton<IProductReportService>(Reports);
                services.RemoveAll<IOrderDurationReportService>();
                services.AddSingleton<IOrderDurationReportService>(Durations);
                services.RemoveAll<IOpenTimeReportService>();
                services.AddSingleton<IOpenTimeReportService>(OpenTime);
            });

            foreach (var (name, role) in new[] { ("owner", UserRole.Owner), ("manager", UserRole.Manager), ("viewer", UserRole.Viewer), ("kitchen", UserRole.Kitchen), ("cashier", UserRole.Cashier) })
                _clients[name] = await SignInAsync(_web.AlphaId, TenantSessionWebHost.AlphaHost, $"{name}@alpha.test", role);
            _clients["beta"] = await SignInAsync(_web.BetaId, TenantSessionWebHost.BetaHost, "owner@beta.test", UserRole.Owner);
        }

        private async Task<TenantSessionClient> SignInAsync(Guid tenantId, string host, string email, UserRole role)
        {
            var user = _web.SeedUser(tenantId, email, role);
            var client = _web.Client(host);
            await client.LoginAsync(user.Email);
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var client in _clients.Values)
                client.Dispose();
            await _web.DisposeAsync();
        }
    }

    /// <summary>Trendyol Go open 9 of 10 measured hours, with 2 more not measured; Yemeksepeti never read.</summary>
    public sealed class FixedOpenTime : IOpenTimeReportService
    {
        public ConcurrentQueue<(Guid TenantId, OrderReportFilter Filter)> Calls { get; } = new();

        public Task<IReadOnlyList<PlatformOpenTime>> GetOpenTimeAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct)
        {
            Calls.Enqueue((tenantId, filter));
            var measured = new OpenTimeFigures(TimeSpan.FromHours(9), TimeSpan.FromHours(1), TimeSpan.FromHours(2));
            PlatformOpenTime Platform(FoodPlatform platform, OpenTimeFigures first) => new(
                platform, true, first,
                Enumerable.Range(0, filter.Period.DayCount).Select(i => new OpenTimeDay(filter.Period.StartDate.AddDays(i), i == 0 ? first : OpenTimeFigures.Empty)).ToList());
            return Task.FromResult<IReadOnlyList<PlatformOpenTime>>(
                [Platform(FoodPlatform.Yemeksepeti, OpenTimeFigures.Empty), Platform(FoodPlatform.TrendyolYemek, measured)]);
        }
    }

    /// <summary>A known cohort on the period's first day: 8 orders, 5 delivered for ₺1,310.50, on both platforms.</summary>
    public sealed class FixedReports : IOrderReportService, IOrderHoursReportService, IProductReportService
    {
        public ConcurrentQueue<(Guid TenantId, OrderReportFilter Filter)> Calls { get; } = new();

        public ReportMode Mode { get; set; }

        public Task<OrderReport> GetAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct) =>
            Task.FromResult(OrderReportService.Build(filter, Groups(tenantId, filter), DateTime.UtcNow));

        /// <summary>The same orders; Trendyol Go's arrived at 19:00 local time and Yemeksepeti's at midnight.</summary>
        public Task<OrderHoursReport> GetHoursAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct) =>
            Task.FromResult(OrderReportService.BuildHours(
                filter,
                Groups(tenantId, filter).Select(g => g with { Hour = g.Platform == FoodPlatform.TrendyolYemek ? 19 : 0 }).ToList(),
                DateTime.UtcNow));

        public ConcurrentQueue<(Guid TenantId, OrderReportFilter Filter)> ProductCalls { get; } = new();

        public ConcurrentQueue<(Guid TenantId, OrderReportFilter Filter)> CancelledProductCalls { get; } = new();

        public Task<IReadOnlyList<CancelledProductRow>> GetCancelledProductsAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct)
        {
            CancelledProductCalls.Enqueue((tenantId, filter));
            return Task.FromResult<IReadOnlyList<CancelledProductRow>>(
            [
                new("<i>Lahmacun</i>", 6, 3, 2, 1, 4, 48, [new(FoodPlatform.Yemeksepeti, 2), new(FoodPlatform.TrendyolYemek, 4)]),
                new("Ayran", 2, 0, 0, 2, 0, 90, [new(FoodPlatform.TrendyolYemek, 2)])
            ]);
        }

        public Task<ProductReport> GetProductsAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct)
        {
            ProductCalls.Enqueue((tenantId, filter));
            var groups = Mode == ReportMode.NoneCompleted
                ? []
                : new List<ProductReportService.Group>
                {
                    new(FoodPlatform.TrendyolYemek, "Lahmacun", 12, 7, 665m),
                    new(FoodPlatform.Yemeksepeti, "LAHMACUN", 19, 5, 500m),
                    new(FoodPlatform.TrendyolYemek, "<b>Künefe</b>", 21, 2, 1_320.50m),
                    new(FoodPlatform.Yemeksepeti, "", 21, 1, 10m)
                };
            if (filter.Platform is { } platform)
                groups = groups.Where(g => g.Platform == platform).ToList();
            return Task.FromResult(ProductReportService.Build(filter, groups, ProductReport.MaxProducts));
        }

        private List<OrderReportService.Group> Groups(Guid tenantId, OrderReportFilter filter)
        {
            Calls.Enqueue((tenantId, filter));
            if (Mode == ReportMode.Fail)
                throw new InvalidOperationException("The report read failed.");

            var day = filter.Period.StartDate;
            var isPrevious = Calls.Count > 1 && Calls.First().Filter.Period.StartDate > filter.Period.StartDate;
            var groups = new List<OrderReportService.Group>();
            if (Mode == ReportMode.NoneCompleted)
            {
                groups.Add(new(FoodPlatform.TrendyolYemek, OrderStatus.Preparing, day, 1, 300m));
            }
            else if (Mode == ReportMode.Known || (Mode == ReportMode.PreviousEmpty && !isPrevious))
            {
                groups.Add(new(FoodPlatform.TrendyolYemek, OrderStatus.Delivered, day, 3, 900.30m));
                groups.Add(new(FoodPlatform.TrendyolYemek, OrderStatus.Cancelled, day, 1, 120m));
                groups.Add(new(FoodPlatform.Yemeksepeti, OrderStatus.Delivered, day, 2, 410.20m));
                groups.Add(new(FoodPlatform.Yemeksepeti, OrderStatus.New, day, 1, 55.50m));
                groups.Add(new(FoodPlatform.Yemeksepeti, OrderStatus.Failed, day, 1, 77m));
            }

            else if (Mode == ReportMode.AllUnknown)
            {
                groups.Add(new(FoodPlatform.TrendyolYemek, OrderStatus.Cancelled, day, 3, 30m));
                groups.Add(new(FoodPlatform.TrendyolYemek, OrderStatus.Cancelled, day, 1, 10m, OrderCancellationOrigin.RestaurantOnPlatform));
            }
            else if (Mode == ReportMode.MixedEndings)
            {
                const FoodPlatform Trendyol = FoodPlatform.TrendyolYemek;
                groups.Add(new(Trendyol, OrderStatus.Cancelled, day, 3, 30m, OrderCancellationOrigin.OperatorRejected, Trendyol, 621));
                groups.Add(new(Trendyol, OrderStatus.Cancelled, day, 2, 20m, OrderCancellationOrigin.ProviderOrCustomer, Trendyol, 604));
                groups.Add(new(Trendyol, OrderStatus.Cancelled, day, 2, 20m, OrderCancellationOrigin.RestaurantOnPlatform));
                groups.Add(new(Trendyol, OrderStatus.Cancelled, day, 1, 10m));
                groups.Add(new(FoodPlatform.Yemeksepeti, OrderStatus.Cancelled, day, 2, 20m));
                groups.Add(new(FoodPlatform.Yemeksepeti, OrderStatus.Delivered, day, 3, 90m));
            }
            else if (Mode == ReportMode.OwnChannel)
            {
                groups.Add(new(FoodPlatform.OwnChannel, OrderStatus.Cancelled, day, 1, 10m, OrderCancellationOrigin.OperatorRejected, FoodPlatform.OwnChannel, 2));
                groups.Add(new(FoodPlatform.OwnChannel, OrderStatus.Cancelled, day, 2, 20m, OrderCancellationOrigin.NotAnswered));
            }
            else if (Mode == ReportMode.Large)
            {
                groups.Add(new(FoodPlatform.TrendyolYemek, OrderStatus.Delivered, day, 2, 2_147_483_648.57m));
                groups.Add(new(FoodPlatform.Yemeksepeti, OrderStatus.Delivered, day.AddDays(1), 1, 852_516_352m));
            }
            else if (Mode == ReportMode.ChangesAfterEveryRead)
            {
                // Each read after the first sees orders the first one did not.
                var extra = Calls.Count - 1;
                groups.Add(new(FoodPlatform.TrendyolYemek, OrderStatus.Delivered, day, 3 + extra * 5, 900.30m));
                groups.Add(new(FoodPlatform.TrendyolYemek, OrderStatus.Delivered, day.AddDays(1), 1 + extra * 5, 100m));
                groups.Add(new(FoodPlatform.Yemeksepeti, OrderStatus.New, day, 2 + extra * 5, 410.20m));
                groups.Add(new(FoodPlatform.Yemeksepeti, OrderStatus.New, day.AddDays(1), 1 + extra * 5, 55.50m));
            }

            if (filter.Platform is { } platform)
                groups = groups.Where(g => g.Platform == platform).ToList();
            return groups;
        }
    }
}
