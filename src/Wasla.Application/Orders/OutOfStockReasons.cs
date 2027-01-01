using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>
/// The stored reason codes that say an order ended because something was not in stock (WAS-281). The platforms give a
/// reason for a whole order, never for one of its products.
/// </summary>
public static class OutOfStockReasons
{
    /// <summary>Trendyol GO 621, supply problem; an operator chooses it or the provider reports it.</summary>
    private const int TrendyolGoSupplyProblem = 621;

    /// <summary>Yemeksepeti 2, <c>ITEM_UNAVAILABLE</c>; only an operator's choice, since its cancellation notice has no reason.</summary>
    private const int YemeksepetiItemUnavailable = 2;

    /// <summary>The restaurant's own channel 2, item unavailable; an operator's choice (<see cref="OrderRejectReasons"/>).</summary>
    private const int OwnChannelItemUnavailable = 2;

    public static bool Includes(FoodPlatform platform, int? code) => platform switch
    {
        FoodPlatform.TrendyolYemek => code == TrendyolGoSupplyProblem,
        FoodPlatform.Yemeksepeti => code == YemeksepetiItemUnavailable,
        FoodPlatform.OwnChannel => code == OwnChannelItemUnavailable,
        _ => false
    };
}
