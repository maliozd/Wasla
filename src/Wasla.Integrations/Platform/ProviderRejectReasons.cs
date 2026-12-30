
namespace Wasla.Integrations.Platform;

/// <summary>
/// The reject reason ids each provider accepts from a restaurant, as the provider documents them: the one list of those
/// ids on the provider side (WAS-232). A client checks a reason against it before it sends one. Orders keeps the
/// operator's list with its label keys and checks (<c>OrderRejectReasons</c>), and a parity test requires that list to equal
/// this one for every platform (WAS-233). A platform without a verified list has none.
/// </summary>
public static class ProviderRejectReasons
{
    /// <summary>
    /// Trendyol GO's documented restaurant reasons ("Paket Modelleri", checked 2026-11-03) for sellers whose orders the
    /// platform's couriers deliver: 621 supply problem, 622 store closed, 623 store cannot prepare the order, 627 order
    /// confusion. 624 and 626 are only for sellers with their own couriers, which Wasla does not support.
    /// </summary>
    public static IReadOnlyList<int> TrendyolGo { get; } = [621, 622, 623, 627];

    /// <summary>
    /// The reason sent when a restaurant takes a sold-out product out of a Trendyol GO order (WAS-375): 621 supply problem,
    /// the only documented restaurant reason that means it.
    /// </summary>
    public const int TrendyolGoSoldOut = 621;

    /// <summary>
    /// Yemeksepeti (Delivery Hero POS middleware, <c>order_rejected</c>, read 2026-12-18): Wasla's ids for the documented
    /// reasons a restaurant can give before it accepts an order, valid for every order type. The middleware takes a
    /// reason code (<see cref="YemeksepetiReasonCode"/>), not a number, so Wasla numbers them.
    /// </summary>
    public static IReadOnlyList<int> Yemeksepeti { get; } = [1, 2, 3, 4, 5];

    private static readonly IReadOnlyDictionary<int, string> YemeksepetiCodes = new Dictionary<int, string>
    {
        [1] = "CLOSED",
        [2] = "ITEM_UNAVAILABLE",
        [3] = "TOO_BUSY",
        [4] = "TECHNICAL_PROBLEM",
        [5] = "MENU_ACCOUNT_SETTINGS"
    };

    /// <summary>The reason ids <paramref name="platform"/> accepts, in the provider's order; empty for a platform without a verified list.</summary>
    public static IReadOnlyList<int> For(ProviderPlatform platform) => platform switch
    {
        ProviderPlatform.TrendyolYemek => TrendyolGo,
        ProviderPlatform.Yemeksepeti => Yemeksepeti,
        _ => []
    };

    /// <summary>The Delivery Hero code of a Yemeksepeti reason id, or null when Wasla does not offer that id.</summary>
    public static string? YemeksepetiReasonCode(int reasonId) =>
        YemeksepetiCodes.TryGetValue(reasonId, out var code) ? code : null;
}
