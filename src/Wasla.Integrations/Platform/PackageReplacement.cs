namespace Wasla.Integrations.Platform;

/// <summary>
/// Units of a product that an order had and does not have any more. <paramref name="Line"/> is a position among the lines
/// that are left: with <paramref name="IsWholeLine"/> the product stood before that line (after the last one when it equals
/// their count), otherwise that line is what is left of it. <paramref name="Amount"/>: what the units added to the order's
/// total, when that is not <paramref name="UnitPrice"/> for each.
/// </summary>
public sealed record RemovedPackageUnits(string ProductName, int Quantity, decimal UnitPrice, int Line, bool IsWholeLine, decimal? Amount = null);

/// <summary>What a change of an order's products is: the units that are gone, and for each earlier line its place now.</summary>
/// <param name="LineMap">Index: an earlier line. Value: its position now, and whether any of it is left.</param>
public sealed record PackageReplacement(IReadOnlyList<RemovedPackageUnits> Removed, IReadOnlyList<(int Line, bool IsLeft)> LineMap);
