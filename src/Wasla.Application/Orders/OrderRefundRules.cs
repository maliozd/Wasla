using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>Where a refund request stands for the restaurant (WAS-379), the most pressing first.</summary>
public enum OrderRefundState
{
    /// <summary>At least one product waits for the restaurant's answer and there is time left.</summary>
    Waiting = 1,

    /// <summary>An answer was sent from Wasla and nobody knows yet whether it arrived; the next read tells.</summary>
    AnswerUnclear = 2,

    /// <summary>The time to answer is over, and the platform has not reported what became of it.</summary>
    TimeIsUp = 3,

    /// <summary>The platform decides about a product that was not accepted.</summary>
    UnderReview = 4,

    /// <summary>The platform reported a state Wasla does not know.</summary>
    NotDecided = 5,

    Accepted = 6,
    Rejected = 7,

    /// <summary>Decided, some products accepted and some rejected.</summary>
    PartlyAccepted = 8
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
    /// How long the restaurant has; null for a platform without refund requests in Wasla. Trendyol GO documents four hours.
    /// Its Stage panel counted 24 (2026-12-29); the owner decided to keep the documented time.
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

    /// <param name="answerIsUnclear">Whether an answer to a product that still waits has no known result.</param>
    public static OrderRefundState StateOf(IReadOnlyCollection<OrderRefundItemState> items, bool answerIsUnclear, DateTime? answerByUtc, DateTime nowUtc)
    {
        if (items.Contains(OrderRefundItemState.WaitingForRestaurant))
        {
            if (answerIsUnclear)
                return OrderRefundState.AnswerUnclear;
            return answerByUtc <= nowUtc ? OrderRefundState.TimeIsUp : OrderRefundState.Waiting;
        }

        if (items.Contains(OrderRefundItemState.UnderReview))
            return OrderRefundState.UnderReview;
        if (items.Count == 0 || items.Contains(OrderRefundItemState.Unknown))
            return OrderRefundState.NotDecided;
        if (items.All(item => item == OrderRefundItemState.Accepted))
            return OrderRefundState.Accepted;
        return items.All(item => item == OrderRefundItemState.Rejected) ? OrderRefundState.Rejected : OrderRefundState.PartlyAccepted;
    }

    /// <summary>The amounts together; null when there is none or one of them is unknown, because a part would mislead.</summary>
    public static decimal? AmountOf(IEnumerable<decimal?> amounts)
    {
        var all = amounts.ToList();
        return all.Count > 0 && all.All(amount => amount is not null) ? all.Sum() : null;
    }

    /// <summary>
    /// A read that began this long after an answer was sent has seen what became of it: longer than a call may take, so an
    /// answer that is still on its way is never given up.
    /// </summary>
    public static readonly TimeSpan AnswerSettlesAfter = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Whether a read may be older than the answer it seems to deny: it says that the product still waits, but it began
    /// before the answer could show.
    /// </summary>
    public static bool MayBeOlderThanTheAnswer(OrderRefundItemState reported, DateTime? sentAtUtc, DateTime readAtUtc) =>
        reported == OrderRefundItemState.WaitingForRestaurant && sentAtUtc is { } sent && readAtUtc < sent + AnswerSettlesAfter;

    /// <summary>
    /// What a read says about an answer that was sent from Wasla. The platform rejects by itself when nobody answered in time,
    /// and someone can answer in its panel, both with the same data. So an answer without a clear result counts as given only
    /// when the product was decided that way after it was sent and before the time was up. Otherwise it stays unclear, and
    /// Wasla does not claim it.
    /// </summary>
    public static OrderRefundAnswerState SettleAnswer(
        OrderRefundAnswer answer,
        OrderRefundAnswerState current,
        DateTime sentAtUtc,
        OrderRefundItemState reported,
        DateTime? completedAtUtc,
        DateTime readAtUtc,
        DateTime? answerByUtc)
    {
        if (reported == OrderRefundItemState.WaitingForRestaurant)
        {
            return current is OrderRefundAnswerState.Unclear or OrderRefundAnswerState.Given && !MayBeOlderThanTheAnswer(reported, sentAtUtc, readAtUtc)
                ? OrderRefundAnswerState.NotGiven
                : current;
        }

        if (current != OrderRefundAnswerState.Unclear || reported == OrderRefundItemState.Unknown)
            return current;

        var asAnswered = answer == OrderRefundAnswer.Accept
            ? reported == OrderRefundItemState.Accepted
            : reported is OrderRefundItemState.Rejected or OrderRefundItemState.UnderReview;
        if (!asAnswered)
            return OrderRefundAnswerState.NotGiven;

        var decidedAt = completedAtUtc ?? readAtUtc;
        // A minute for clocks that differ.
        return decidedAt >= sentAtUtc - TimeSpan.FromMinutes(1) && !(decidedAt >= answerByUtc)
            ? OrderRefundAnswerState.Given
            : OrderRefundAnswerState.Unclear;
    }

    /// <summary>
    /// The reasons for a rejection, by the platform's own numbers and in its order; empty for a platform whose requests cannot
    /// be answered from Wasla. The provider library keeps the same list (<c>ProviderRefundRejectReasons</c>, a parity test).
    /// </summary>
    public static IReadOnlyList<int> RejectReasons(FoodPlatform platform) => platform switch
    {
        FoodPlatform.TrendyolYemek => TrendyolGoRejectReasons,
        _ => []
    };

    private static readonly int[] TrendyolGoRejectReasons = [5000, 5001, 5002, 5003, 5004, 5005, 5006, 5007, 5016, 5017];

    /// <summary>The longest explanation a rejection carries. The platform names no limit.</summary>
    public const int MaxNoteLength = 500;
}
