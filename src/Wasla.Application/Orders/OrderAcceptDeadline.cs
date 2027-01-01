using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>
/// When a new order is cancelled because nobody accepted it, and from when the Live Screen says so (WAS-367): by its
/// platform, or by Wasla for the restaurant's own channel (WAS-417). The one place for these rules: the snapshot carries
/// the three times and the page's scripts hold no value of their own.
/// </summary>
/// <param name="DueAtUtc">The platform, or Wasla, cancels the order from here on unless it is accepted before.</param>
/// <param name="WarnAtUtc">From here on the order stands out and says how long is left; the bell rings for it a first time.</param>
/// <param name="RingAtUtc">From here on its marks are stronger; the bell rings for it a second time.</param>
public sealed record OrderAcceptDeadline(DateTime DueAtUtc, DateTime WarnAtUtc, DateTime RingAtUtc)
{
    /// <summary>The warning starts, with the first bell, when this much time is left (owner's decision of 2026-12-27).</summary>
    public static readonly TimeSpan WarnBefore = TimeSpan.FromMinutes(4);

    /// <summary>The second bell rings when this much time is left (owner's decision of 2026-12-27).</summary>
    public static readonly TimeSpan RingBefore = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long the order waits for the restaurant's answer; null for a platform without a known limit. Yemeksepeti
    /// cancels with <c>NO_RESPONSE</c> after 10 minutes (its answer of 2026-12-24). Trendyol GO states none, and an order
    /// left unaccepted on its stage environment was still open after 33 minutes. An order of the restaurant's own channel
    /// waits as long as a Yemeksepeti one, and the Worker cancels it (<c>UnansweredOrderCanceller</c>).
    /// </summary>
    public static TimeSpan? TimeToAccept(FoodPlatform platform) => platform switch
    {
        FoodPlatform.Yemeksepeti or FoodPlatform.OwnChannel => TimeSpan.FromMinutes(10),
        _ => null
    };

    /// <summary>
    /// The deadline of an order that waits for the restaurant's answer; null for any other order. An order whose
    /// automatic accept has an unknown result has none either: it may be accepted already, and Wasla offers no answer for
    /// it (WAS-178).
    /// <para>
    /// Yemeksepeti does not say from which moment it counts, so the time runs from the order time: the earlier moment,
    /// which warns too early rather than too late. Without one it runs from when Wasla received the order. So does a
    /// pre-order's: it may have been placed long before Yemeksepeti sends it, and would arrive with its time used up.
    /// </para>
    /// </summary>
    public static OrderAcceptDeadline? For(
        FoodPlatform platform, OrderStatus status, bool autoApproveUnconfirmed, bool isPreOrder, DateTime? placedAtUtc, DateTime receivedAtUtc)
    {
        if (status != OrderStatus.New || autoApproveUnconfirmed || TimeToAccept(platform) is not { } limit)
            return null;

        var from = isPreOrder ? receivedAtUtc : placedAtUtc ?? receivedAtUtc;
        var due = DateTime.SpecifyKind(from, DateTimeKind.Utc) + limit;
        return new OrderAcceptDeadline(due, due - WarnBefore, due - RingBefore);
    }
}
