using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>
/// The reasons an operator chooses from when rejecting an order, per platform: the platform's own reason ids, sent to
/// the provider unchanged. A platform with a list requires one of its reasons; a platform without one takes none, and
/// its reject keeps its existing behaviour. Trendyol GO and Yemeksepeti have verified lists. The restaurant's own channel
/// has Wasla's own list, which is sent to nobody: the customer reads the reason on the order's status page.
/// </summary>
public static class OrderRejectReasons
{
    public const string ReasonRequiredKey = "Orders.RejectReasonRequired";
    public const string ReasonNotSupportedKey = "Orders.RejectReasonNotSupported";

    /// <summary>
    /// Trendyol GO: every reason the provider accepts from a restaurant whose orders the platform's couriers deliver.
    /// The provider's list, which its client checks a reason against before sending it, is <c>ProviderRejectReasons</c>
    /// in <c>Wasla.Integrations</c>. Application does not reference that library (Print Bridge builds on Application), so
    /// Orders keeps the operator's list here and <c>OrderRejectReasonParityTests</c> requires it to equal the provider's
    /// for every platform with a provider (WAS-233).
    /// </summary>
    private static readonly IReadOnlyList<int> TrendyolGo = [621, 622, 623, 627];

    /// <summary>
    /// Yemeksepeti (Delivery Hero POS middleware, WAS-306): Wasla's ids for the documented reasons a restaurant can give
    /// before accepting, for every order type: 1 closed, 2 item unavailable, 3 too busy, 4 technical problem, 5 menu or
    /// account settings. The provider library sends each as its Delivery Hero code.
    /// </summary>
    private static readonly IReadOnlyList<int> Yemeksepeti = [1, 2, 3, 4, 5];

    /// <summary>
    /// The restaurant's own channel (WAS-419): 1 too busy, 2 item unavailable, 3 closed, 4 other. The ids are stored with
    /// the order, so a number never changes its meaning. What the customer reads is <see cref="CustomerTextKey"/>.
    /// </summary>
    private static readonly IReadOnlyList<int> OwnChannel = [1, 2, 3, 4];

    /// <summary>
    /// The reasons an operator may choose for <paramref name="platform"/>: every reason id the provider accepts, in the
    /// provider's order, or Wasla's own list for the own channel; empty for a platform without a verified list.
    /// </summary>
    public static IReadOnlyList<int> For(FoodPlatform platform) => platform switch
    {
        FoodPlatform.TrendyolYemek => TrendyolGo,
        FoodPlatform.Yemeksepeti => Yemeksepeti,
        FoodPlatform.OwnChannel => OwnChannel,
        _ => []
    };

    /// <summary>
    /// Null when <paramref name="reasonId"/> is acceptable for <paramref name="platform"/>; otherwise the message key of
    /// the refusal: a missing reason where the platform requires one, or a reason the platform does not offer.
    /// </summary>
    public static string? Refusal(FoodPlatform platform, int? reasonId)
    {
        var reasons = For(platform);
        if (reasons.Count == 0)
            return reasonId is null ? null : ReasonNotSupportedKey;
        if (reasonId is not { } chosen)
            return ReasonRequiredKey;
        return reasons.Contains(chosen) ? null : ReasonNotSupportedKey;
    }

    /// <summary>The localization key of a reason's label, for example <c>Orders.RejectReason.TrendyolYemek.621</c>.</summary>
    public static string LabelKey(FoodPlatform platform, int reasonId) => $"Orders.RejectReason.{platform}.{reasonId}";

    /// <summary>
    /// The localization key of the sentence that tells the customer why their own-channel order was cancelled, for example
    /// <c>OwnChannel.Reason.1</c>: nobody answered it in time (WAS-417), or the reason the operator chose. Null when
    /// neither is known.
    /// </summary>
    public static string? CustomerTextKey(OrderCancellationOrigin? origin, int? reasonId) => origin switch
    {
        OrderCancellationOrigin.NotAnswered => "OwnChannel.Reason.NotAnswered",
        OrderCancellationOrigin.OperatorRejected or OrderCancellationOrigin.OperatorCancelled
            when reasonId is { } known && OwnChannel.Contains(known) => $"OwnChannel.Reason.{known}",
        _ => null
    };
}
