namespace Wasla.Application.Orders;

/// <summary>
/// How an order item's option reads on the screens and the receipt: "+ Cheddar", and "- Soğan (çıkarıldı)" on a line of
/// its own for an ingredient the customer removed (WAS-352, owner 2026-12-26). A stored option is only a name and a
/// price, so a removed ingredient is known by the mark the provider library ends its name with.
/// </summary>
public static class OrderItemOptionText
{
    /// <summary>The end of a removed ingredient's name, as <c>TrendyolGoFoodPlatformClient</c> writes it.</summary>
    public const string RemovedMark = " (çıkarıldı)";

    public static bool IsRemoved(string? name) => name is not null && name.EndsWith(RemovedMark, StringComparison.Ordinal);

    /// <summary>The sign in front of the option.</summary>
    public static string Sign(string? name) => IsRemoved(name) ? "-" : "+";
}
