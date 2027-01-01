using Wasla.Integrations.Platform.TrendyolGo;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

/// <summary>
/// How many reads webhook events may start (WAS-175): at most <see cref="MaxReads"/> in any 10 seconds in this process.
/// Every read is a package request and also takes one of the 40 the process may send in that time
/// (<see cref="TrendyolRequestRateLimiter"/>), so a burst of events leaves at least 30 of them to polling, which brings
/// every order whether or not its event came.
/// </summary>
public sealed class TrendyolGoWebhookReadLimit
{
    internal const int MaxReads = 10;

    private readonly TrendyolRequestRateLimiter _limiter;

    public TrendyolGoWebhookReadLimit(TimeProvider time)
        : this(new TrendyolRequestRateLimiter(time, MaxReads, TrendyolRequestRateLimiter.DefaultWindow))
    {
    }

    internal TrendyolGoWebhookReadLimit(TrendyolRequestRateLimiter limiter) => _limiter = limiter;

    /// <summary>Waits until one more read may start, then counts it.</summary>
    public Task WaitAsync(CancellationToken ct) => _limiter.AcquireAsync(ct);
}
