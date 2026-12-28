using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>Where a refund request stands for the restaurant (WAS-379), the most pressing first.</summary>
public enum OrderRefundState
{
    /// <summary>At least one product waits for the restaurant's answer and there is time left.</summary>
    Waiting = 1,

    /// <summary>The time to answer is over, and the platform has not reported what became of it.</summary>
    TimeIsUp = 2,

    /// <summary>The restaurant rejected it and the platform decides.</summary>
    UnderReview = 3,

    /// <summary>The platform reported a state Wasla does not know.</summary>
    NotDecided = 4,

    Accepted = 5,
    Rejected = 6,

    /// <summary>Decided, some products accepted and some rejected.</summary>
    PartlyAccepted = 7
}

/// <summary>
/// How long a restaurant has to answer a refund request and what its products say together (WAS-379). The one place for
/// both: the pages and scripts get the times and the state from here.
/// </summary>
public static class OrderRefundRules
{
    /// <summary>The reminder comes back when this much time is left.</summary>
    public static readonly TimeSpan RemindBefore = TimeSpan.FromHours(1);

    /// <summary>
    /// How long the restaurant has; null for a platform without refund requests in Wasla. Trendyol GO documents four hours,
    /// not from which moment they run nor what happens afterwards (read 2026-12-28).
    /// </summary>
    public static TimeSpan? TimeToAnswer(FoodPlatform platform) => platform switch
    {
        FoodPlatform.TrendyolYemek => TimeSpan.FromHours(4),
        _ => null
    };

    /// <summary>
    /// Until when the restaurant can answer. The time runs from the opening, or from Wasla's first read when that was
    /// earlier: a platform clock that runs ahead must never promise more time than there is.
    /// </summary>
    public static DateTime? AnswerBy(FoodPlatform platform, DateTime openedAtUtc, DateTime firstReadAtUtc) =>
        TimeToAnswer(platform) is { } time
            ? DateTime.SpecifyKind(openedAtUtc < firstReadAtUtc ? openedAtUtc : firstReadAtUtc, DateTimeKind.Utc) + time
            : null;

    public static OrderRefundState StateOf(IReadOnlyCollection<OrderRefundItemState> items, DateTime? answerByUtc, DateTime nowUtc)
    {
        if (items.Contains(OrderRefundItemState.WaitingForRestaurant))
            return answerByUtc <= nowUtc ? OrderRefundState.TimeIsUp : OrderRefundState.Waiting;
        if (items.Contains(OrderRefundItemState.UnderReview))
            return OrderRefundState.UnderReview;
        if (items.Count == 0 || items.Contains(OrderRefundItemState.Unknown))
            return OrderRefundState.NotDecided;
        if (items.All(item => item == OrderRefundItemState.Accepted))
            return OrderRefundState.Accepted;
        return items.All(item => item == OrderRefundItemState.Rejected) ? OrderRefundState.Rejected : OrderRefundState.PartlyAccepted;
    }
}
