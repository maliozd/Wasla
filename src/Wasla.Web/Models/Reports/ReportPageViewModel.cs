using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Reports;
using Wasla.Domain.Enums;
using Wasla.Web.Ui;

namespace Wasla.Web.Models.Reports;

public enum ReportResultState
{
    Report,
    NoOrders,
    InvalidFilter,
    Failed
}

public enum ReportComparisonState
{
    Off,
    Active,

    /// <summary>The period includes today, so nothing equivalent exists to compare with.</summary>
    NeedsCompletePeriod,

    /// <summary>The preceding period is outside the accepted dates.</summary>
    Unavailable
}

/// <summary>The report page and its refreshable result. Every figure comes from <see cref="IOrderReportService"/>.</summary>
public sealed class ReportPageViewModel
{
    public required ReportPageQuery Query { get; init; }

    public required ReportResultState State { get; init; }

    /// <summary>The local day the page was built for, for the date inputs' upper bound and invariant values.</summary>
    public required DateOnly Today { get; init; }

    public OrderReport? Report { get; init; }

    /// <summary>The busy hours section only; its <see cref="OrderHoursReport.Report"/> is <see cref="Report"/>.</summary>
    public OrderHoursReport? Hours { get; init; }

    /// <summary>The products section only (WAS-198).</summary>
    public ProductReport? Products { get; init; }

    /// <summary>The times section only (WAS-202).</summary>
    public IReadOnlyList<OrderStageDuration> Durations { get; init; } = [];

    /// <summary>Set when there is nothing to show and no platform is connected now (WAS-291).</summary>
    public NoPlatformNotice? NoPlatform { get; init; }

    /// <summary>The open time section only (WAS-282).</summary>
    public IReadOnlyList<PlatformOpenTime> OpenTime { get; init; } = [];

    /// <summary>The cancellations section only, when something was cancelled or rejected (WAS-281).</summary>
    public IReadOnlyList<CancelledProductRow> CancelledProducts { get; init; } = [];

    public ReportComparisonState Comparison { get; init; } = ReportComparisonState.Off;

    public OrderReport? Previous { get; init; }

    public IReadOnlyList<ReportFilterProblem> Problems { get; init; } = [];

    public DateTime GeneratedAtLocal { get; init; }

    public OrderReportFilter? Filter => Report?.Filter;

    public string? StartDateError => Problems.FirstOrDefault(p => p.Parameter == OrderReportFilters.StartDateParameter)?.ResourceKey;

    public string? EndDateError => Problems.FirstOrDefault(p => p.Parameter == OrderReportFilters.EndDateParameter)?.ResourceKey;

    /// <summary>A problem no date field can show: a changed link, for example.</summary>
    public bool HasGeneralProblem => Problems.Any(p => p.Parameter != OrderReportFilters.StartDateParameter && p.Parameter != OrderReportFilters.EndDateParameter);

    /// <summary>The same number of complete days ending yesterday, as a link, when the period includes today.</summary>
    public string? CompleteDaysUrl { get; init; }
}

public sealed record ReportFilterProblem(string Parameter, string ResourceKey);

/// <summary>One bar-chart column: a local day, its stacked segments (share of the axis, 0 to 100) and its inspection text.</summary>
public sealed record ReportChartColumn(
    DateOnly Date,
    IReadOnlyList<ReportChartSegment> Segments,
    bool IsPartialDay,
    bool IsZero,
    string? AxisLabel,
    bool AxisLabelIsToday,
    string AccessibleLabel,
    string TipTitle,
    IReadOnlyList<ReportChartTipRow> TipRows);

public sealed record ReportChartSegment(string Series, double HeightPercent);

public sealed record ReportChartTipRow(string Label, string Value);

public sealed record ReportChartTick(string Label, double Percent);

/// <summary>The y-axis width a chart needs when its longest label is wider than the stylesheet's default gutter.</summary>
public static class ReportChartAxis
{
    private const int LabelCharactersInDefaultGutter = 8;

    /// <summary>A custom property for the chart's style attribute, or nothing for labels that already fit.</summary>
    public static string GutterStyle(IReadOnlyList<ReportChartTick> ticks)
    {
        var longest = ticks.Max(t => t.Label.Length);
        return longest <= LabelCharactersInDefaultGutter
            ? ""
            : FormattableString.Invariant($"--rpt-axis-gutter:min({longest * 0.45m + 0.5m:0.##}rem, 45%)");
    }
}

public sealed record ReportBarChart(string AccessibleName, IReadOnlyList<ReportChartColumn> Columns, IReadOnlyList<ReportChartTick> Ticks, bool ShowZeroLabels);

public sealed record ReportShareRow(FoodPlatform Platform, int Count, double BarPercent, decimal Share);

public sealed record ReportStripSegment(FoodPlatform Platform, double Weight, decimal Share, string Value);

public sealed record ReportLineChart(string CurrentPath, string PreviousPath, IReadOnlyList<ReportChartTick> Ticks, IReadOnlyList<(string Label, double Percent)> AxisLabels);

public sealed record ReportComparisonRow(string LabelKey, string Current, string Previous, string? Difference, decimal? Change);

/// <summary>One group of how orders ended, with its share of the cancelled or rejected orders.</summary>
public sealed record ReportEndingRow(string Series, string LabelKey, string HintKey, int Count, decimal? Share);

/// <summary>One platform's reasons. Shares are of the platform's cancelled or rejected orders, those without a reason included.</summary>
public sealed record ReportReasonGroup(
    FoodPlatform Platform,
    int CancelledCount,
    int RecordedCount,
    decimal? Coverage,
    int MissingCount,
    decimal? MissingShare,
    double MissingBarPercent,
    bool HasReasonList,
    IReadOnlyList<ReportReasonRow> Reasons);

/// <summary>One hour of the busy hours map, or a run of hours without any order; both ends included.</summary>
public sealed record ReportHourSlot(int First, int Last, bool IsEmpty);

/// <summary>One step of the busy hours colour scale: the order counts it stands for, lowest and highest.</summary>
public sealed record ReportHeatStep(int Level, int From, int To);

public sealed record ReportReasonRow(string Label, int Code, int Count, decimal? Share, double BarPercent);

/// <summary>
/// One bar of a ranked list (WAS-198): its length by quantity and by amount in percent of the longest one, and its parts,
/// always in <see cref="ReportPresenter.PlatformOrder"/>. A list with one measure leaves the amounts out.
/// </summary>
public sealed record ReportPlatformBar(double QuantityPercent, double? AmountPercent, IReadOnlyList<ReportPlatformPart> Parts);

public sealed record ReportPlatformPart(FoodPlatform Platform, double Quantity, double? Amount, string QuantityText, string? AmountText);
