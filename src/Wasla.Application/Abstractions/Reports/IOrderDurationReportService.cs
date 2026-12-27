using Wasla.Application.Reports;

namespace Wasla.Application.Abstractions.Reports;

/// <summary>
/// How long the shared filter's orders took at each stage (WAS-202), only from milestone times whose source allows it
/// (<c>OrderMilestoneSource</c>, WAS-201), and always with how many orders were measured. See docs/orders/reporting.md.
/// </summary>
public interface IOrderDurationReportService
{
    /// <summary>The stages in the order they happen.</summary>
    Task<IReadOnlyList<OrderStageDuration>> GetDurationsAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct);
}

public enum OrderDurationStage
{
    /// <summary>From the platform's order time until an operator accepted the order in Wasla. Automatic approvals are counted apart.</summary>
    Acceptance,

    /// <summary>From the acceptance until an operator marked the order ready.</summary>
    Preparation,

    /// <summary>From ready until the order left with a courier.</summary>
    CourierWait
}

/// <param name="EligibleCount">Orders that went through the stage, measured or not.</param>
/// <param name="MeasuredCount">Those with both times, allowed sources and a plausible interval.</param>
/// <param name="ImplausibleCount">Those with both times but a negative interval or one above <see cref="OrderDurations.LongestPlausible"/>. Never part of the times.</param>
/// <param name="NotedCount">
/// Orders a reader should know about. <see cref="OrderDurationStage.Acceptance"/>: those approved automatically, which are in
/// no other figure of the stage. <see cref="OrderDurationStage.CourierWait"/>: the measured ones whose departure Wasla saw on
/// the platform instead of recording the step itself.
/// </param>
/// <param name="Median">Half of the measured orders took at most this long. Null below <see cref="OrderDurations.MinimumSample"/>.</param>
/// <param name="Percentile90">Nine in ten of them took at most this long. Null below the minimum sample.</param>
public sealed record OrderStageDuration(
    OrderDurationStage Stage,
    int EligibleCount,
    int MeasuredCount,
    int ImplausibleCount,
    int NotedCount,
    TimeSpan? Median,
    TimeSpan? Percentile90);

public static class OrderDurations
{
    /// <summary>The fewest measured orders a stage needs before its times are shown.</summary>
    public const int MinimumSample = 20;

    /// <summary>A longer stage is taken for a forgotten button, not for work.</summary>
    public static readonly TimeSpan LongestPlausible = TimeSpan.FromHours(4);

    /// <summary>
    /// The value below which the share <paramref name="fraction"/> of the orders lies, between two orders in proportion
    /// (as SQL's PERCENTILE_CONT), rounded to a second. <paramref name="counts"/> is the number of orders per duration.
    /// </summary>
    public static TimeSpan Percentile(IReadOnlyDictionary<int, int> counts, decimal fraction)
    {
        var total = counts.Values.Sum();
        if (total == 0)
            throw new ArgumentException("No order was measured.", nameof(counts));

        var ordered = counts.OrderBy(c => c.Key).ToList();
        int At(int rank)
        {
            foreach (var (seconds, count) in ordered)
            {
                if (rank < count)
                    return seconds;
                rank -= count;
            }

            return ordered[^1].Key;
        }

        var position = (total - 1) * fraction;
        var lower = (int)Math.Floor(position);
        var from = At(lower);
        var value = from + (position - lower) * (At(Math.Min(lower + 1, total - 1)) - from);
        return TimeSpan.FromSeconds((double)Math.Round(value, MidpointRounding.AwayFromZero));
    }
}
