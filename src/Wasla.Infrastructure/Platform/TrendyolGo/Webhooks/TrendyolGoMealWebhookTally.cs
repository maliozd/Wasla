using Microsoft.Extensions.Logging;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

/// <summary>
/// Counts the webhook events Wasla acknowledged without storing them (WAS-175). A seller's other stores can send many, so
/// they are not logged one by one: one line now and then says how many there were of each kind, and nothing about them. The
/// numbers live in the process and start again with it.
/// </summary>
public sealed class TrendyolGoMealWebhookTally(ILogger<TrendyolGoMealWebhookTally> logger, TimeProvider time)
{
    /// <summary>The least time between two lines. The first event is reported at once.</summary>
    internal static readonly TimeSpan ReportInterval = TimeSpan.FromMinutes(15);

    private readonly object _gate = new();
    private readonly Dictionary<TrendyolGoMealWebhookResult, int> _counts = [];
    private DateTimeOffset _nextReport = DateTimeOffset.MinValue;

    public void Count(TrendyolGoMealWebhookResult result)
    {
        Dictionary<TrendyolGoMealWebhookResult, int> report;
        lock (_gate)
        {
            _counts[result] = _counts.GetValueOrDefault(result) + 1;
            var now = time.GetUtcNow();
            if (now < _nextReport)
                return;

            _nextReport = now + ReportInterval;
            report = new Dictionary<TrendyolGoMealWebhookResult, int>(_counts);
            _counts.Clear();
        }

        logger.LogInformation(
            "Trendyol GO Meal webhook events acknowledged and not stored since the last such line. NotOurs={NotOurs}, UnknownPackage={UnknownPackage}, Ambiguous={Ambiguous}, NotUsed={NotUsed}, Unreadable={Unreadable}",
            report.GetValueOrDefault(TrendyolGoMealWebhookResult.NotOurs),
            report.GetValueOrDefault(TrendyolGoMealWebhookResult.UnknownPackage),
            report.GetValueOrDefault(TrendyolGoMealWebhookResult.Ambiguous),
            report.GetValueOrDefault(TrendyolGoMealWebhookResult.NotUsed),
            report.GetValueOrDefault(TrendyolGoMealWebhookResult.Unreadable));
    }
}
