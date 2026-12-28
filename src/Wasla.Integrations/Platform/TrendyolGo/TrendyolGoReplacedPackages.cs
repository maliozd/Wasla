using System.Text.Json;

namespace Wasla.Integrations.Platform.TrendyolGo;

/// <summary>
/// Units of a product that are in an order's earlier package and not in its new one. <paramref name="Line"/> is a position
/// among the new package's lines: with <paramref name="IsWholeLine"/> the product stood before that line (after the last one
/// when it equals their count), otherwise that line is what is left of it.
/// </summary>
public sealed record RemovedPackageUnits(string ProductName, int Quantity, decimal UnitPrice, int Line, bool IsWholeLine);

/// <summary>What a new package changes: the units that are gone, and for each line of the earlier package its place in the new one.</summary>
/// <param name="LineMap">Index: a line of the earlier package. Value: its position in the new one, and whether any of it is left.</param>
public sealed record PackageReplacement(IReadOnlyList<RemovedPackageUnits> Removed, IReadOnlyList<(int Line, bool IsLeft)> LineMap);

/// <summary>
/// Everything Wasla knows about how Trendyol GO takes products out of an order (WAS-375), seen on its stage API on
/// 2026-12-27 and documented nowhere: it closes the whole package as <c>UnSupplied</c> with only the removed units marked
/// <c>isCancelled</c>, and within a second opens a new package for the rest. The new one has another id and other
/// <c>packageItemId</c>s, starts as <c>Created</c> whatever the old one's status was, and keeps the <c>orderNumber</c>, the
/// <c>orderCode</c> and each unit's <c>lineItemId</c>. Taking out every unit closes the package and opens none.
/// If stores that moved to Uber Eats behave otherwise, this is the one place to change.
/// </summary>
public static class TrendyolGoReplacedPackages
{
    /// <summary>Whether a package was closed for a part of its units: <c>UnSupplied</c>, with units that are cancelled and units that are not.</summary>
    public static bool IsReplaced(string? packageStatus, int cancelledUnits, int otherUnits) =>
        cancelledUnits > 0 && otherUnits > 0
        && string.Equals(packageStatus, TrendyolGoPackageStatus.UnSupplied, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Compares the package an order has with another one of the same order number. Null unless the other one goes on with a
    /// real part of its units: every unit of it is in the earlier package, by <c>lineItemId</c>, and at least one is missing.
    /// The number alone never joins two packages. A unit counts for the new package also when it is cancelled there: such a
    /// package was cancelled as a whole before Wasla saw it, and that cancels the order.
    /// </summary>
    public static PackageReplacement? Compare(string earlierPayloadJson, string newPayloadJson)
    {
        if (Lines(earlierPayloadJson, withCancelled: false) is not { Count: > 0 } earlier || Lines(newPayloadJson, withCancelled: true) is not { Count: > 0 } next)
            return null;

        var left = next.SelectMany((line, index) => line.Units.Select(unit => (unit, index))).ToList();
        var known = earlier.SelectMany(line => line.Units).ToHashSet();
        if (left.Any(l => !known.Contains(l.unit)) || left.Select(l => l.unit).Distinct().Count() != left.Count || left.Count >= known.Count)
            return null;

        var placeOf = left.ToDictionary(l => l.unit, l => l.index);
        var removed = new List<RemovedPackageUnits>();
        var map = new List<(int Line, bool IsLeft)>();
        var before = 0;
        foreach (var line in earlier)
        {
            var stays = line.Units.Where(placeOf.ContainsKey).ToList();
            var place = stays.Count > 0 ? placeOf[stays[0]] : before;
            map.Add((place, stays.Count > 0));
            if (stays.Count < line.Units.Count)
                removed.Add(new RemovedPackageUnits(line.Name, line.Units.Count - stays.Count, line.UnitPrice, place, IsWholeLine: stays.Count == 0));
            if (stays.Count > 0)
                before = place + 1;
        }

        return new PackageReplacement(removed, map);
    }

    /// <summary>The preparation time the package was accepted with, in minutes; null when it states none above 0.</summary>
    public static int? PreparationMinutes(string payloadJson)
    {
        try
        {
            using var package = JsonDocument.Parse(payloadJson);
            return package.RootElement.ValueKind == JsonValueKind.Object
                && package.RootElement.TryGetProperty("preparationTime", out var value)
                && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt32(out var minutes) && minutes > 0
                    ? minutes
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record Line(string Name, decimal UnitPrice, IReadOnlyList<long> Units);

    /// <summary>
    /// The lines that still have a unit, as the client passes them on as items, with their units' <c>lineItemId</c>s. Null
    /// when the text is no package or a unit has no id: such a package is never joined.
    /// </summary>
    private static List<Line>? Lines(string payloadJson, bool withCancelled)
    {
        try
        {
            using var package = JsonDocument.Parse(payloadJson);
            if (package.RootElement.ValueKind != JsonValueKind.Object
                || !package.RootElement.TryGetProperty("lines", out var lines) || lines.ValueKind != JsonValueKind.Array)
                return null;

            var result = new List<Line>();
            foreach (var line in lines.EnumerateArray())
            {
                var units = new List<long>();
                foreach (var unit in line.GetProperty("items").EnumerateArray())
                {
                    if (!withCancelled && unit.TryGetProperty("isCancelled", out var cancelled) && cancelled.ValueKind == JsonValueKind.True)
                        continue;
                    if (!unit.TryGetProperty("lineItemId", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var number))
                        return null;
                    units.Add(number);
                }

                if (units.Count == 0)
                    continue;
                var name = line.TryGetProperty("name", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString()! : TrendyolGoFoodPlatformClient.UnnamedProduct;
                var price = line.TryGetProperty("unitSellingPrice", out var amount) && amount.ValueKind == JsonValueKind.Number ? amount.GetDecimal() : 0m;
                result.Add(new Line(name, price, units));
            }

            return result;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }
}
