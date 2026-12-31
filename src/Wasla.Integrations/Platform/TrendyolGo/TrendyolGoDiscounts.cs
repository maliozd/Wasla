using System.Text.Json;

namespace Wasla.Integrations.Platform.TrendyolGo;

/// <summary>
/// The discount of a Trendyol GO package (WAS-355). The documentation (Get Order Packages and the webhook's <c>created</c>
/// payload, read on 2026-12-27) has every coupon and promotion twice: on each unit of a line (<c>lines[].items[]</c>) with
/// <c>amount.seller</c>, <c>amount.trendyol</c>, <c>amount.total</c> and <c>sellerCoverageRatio</c>, and once more on the
/// package with <c>totalSellerAmount</c>, the seller's share alone. So one level is read and never both: the units, because
/// only they can state the whole discount; the package when no unit states an amount.
/// </summary>
/// <remarks>
/// No package with a discount has been seen, and the examples' amounts do not add up. The values are therefore read as they
/// came and in any shape: an unreadable one is no discount and never fails the page. Whether <c>totalPrice</c> has the
/// discount taken off is left to the screens' rule, which shows one only where it explains the total.
/// </remarks>
internal static class TrendyolGoDiscounts
{
    /// <summary>One unit of a line, with its <c>coupon</c> and <c>promotions</c>.</summary>
    public readonly record struct Unit(bool IsCancelled, JsonElement? Coupon, JsonElement? Promotions);

    /// <summary>The whole discount, positive and rounded to cents; null when the package states none.</summary>
    public static decimal? Read(JsonElement? coupon, JsonElement? promotions, IReadOnlyCollection<Unit> units)
    {
        // Each kind on its own: a coupon stated only on the package must not hide promotions stated on the units.
        var total = OneKind(coupon, units.Select(u => (u.IsCancelled, u.Coupon)))
            + OneKind(promotions, units.Select(u => (u.IsCancelled, u.Promotions)));

        var rounded = Math.Round(total, 2, MidpointRounding.AwayFromZero);
        return rounded is > 0m and <= TrendyolGoFoodPlatformClient.MaxOptionPrice ? rounded : null;
    }

    private static decimal OneKind(JsonElement? onPackage, IEnumerable<(bool IsCancelled, JsonElement? Entries)> onUnits)
    {
        var units = onUnits.Select(u => (u.IsCancelled, Amount: Entries(u.Entries).Sum(UnitAmount))).ToList();
        return units.Any(u => u.Amount > 0m)
            // A cancelled unit is not in the order's lines, so neither is its discount.
            ? units.Where(u => !u.IsCancelled).Sum(u => u.Amount)
            : Entries(onPackage).Sum(entry => Number(entry, "totalSellerAmount") ?? 0m);
    }

    /// <summary>
    /// The unit's whole discount: <c>total</c>, otherwise the two shares. When Trendyol's share is missing, the seller's is
    /// scaled up by <c>sellerCoverageRatio</c>, the percentage of the discount the seller bears.
    /// </summary>
    private static decimal UnitAmount(JsonElement entry)
    {
        if (!entry.TryGetProperty("amount", out var amount) || amount.ValueKind != JsonValueKind.Object)
            return 0m;
        if (Number(amount, "total") is > 0m and var total)
            return total;

        var seller = Number(amount, "seller") ?? 0m;
        if (Number(amount, "trendyol") is { } trendyol)
            return seller + trendyol;
        return Number(entry, "sellerCoverageRatio") is > 0m and < 100m and var ratio ? seller * 100m / ratio : seller;
    }

    private static IEnumerable<JsonElement> Entries(JsonElement? value) => value switch
    {
        { ValueKind: JsonValueKind.Object } entry => [entry],
        { ValueKind: JsonValueKind.Array } list => list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object),
        _ => []
    };

    private static decimal? Number(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) ? TrendyolGoFoodPlatformClient.AmountOrNull(value) : null;
}
