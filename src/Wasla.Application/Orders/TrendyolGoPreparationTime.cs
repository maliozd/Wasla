namespace Wasla.Application.Orders;

/// <summary>
/// The average preparation time Trendyol GO is told when one of its orders is accepted, in whole minutes (WAS-356). The
/// platform documents no limit; the range only keeps out values no kitchen means, 0 above all.
/// </summary>
public static class TrendyolGoPreparationTime
{
    public const int MinMinutes = 5;
    public const int MaxMinutes = 120;

    /// <summary>What is sent, and shown, while the restaurant has chosen none.</summary>
    public const int DefaultMinutes = 20;
}
