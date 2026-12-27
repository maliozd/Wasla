using System.Globalization;
using Wasla.Application.Abstractions.PlatformManagement;

namespace Wasla.Application.PlatformManagement;

/// <summary>
/// Weekly working hours as one short text, so that a branch's history can keep the hours each stretch had (WAS-282):
/// <c>1 10:00-22:00;5 10:00-02:00</c>, the day as its <see cref="DayOfWeek"/> number, in day and opening order. A closing
/// time at or before the opening is on the next day, as in <see cref="PlatformWorkingPeriodView"/>.
/// </summary>
public static class BranchWorkingHours
{
    /// <summary>The longest text that is stored; no real week comes near it.</summary>
    public const int MaxLength = 1000;

    /// <summary>
    /// The text, or null for hours the platform did not report or that do not fit. Hours without any period give an empty
    /// text: a branch that never opens.
    /// </summary>
    public static string? Format(IReadOnlyList<PlatformWorkingPeriodView>? periods)
    {
        if (periods is null)
            return null;
        var text = string.Join(';', periods
            .Distinct()
            .OrderBy(p => p.Day).ThenBy(p => p.Opens).ThenBy(p => p.Closes)
            .Select(p => string.Create(CultureInfo.InvariantCulture, $"{(int)p.Day} {p.Opens:HH\\:mm}-{p.Closes:HH\\:mm}")));
        return text.Length <= MaxLength ? text : null;
    }

    public static IReadOnlyList<PlatformWorkingPeriodView> Parse(string text) => text
        .Split(';', StringSplitOptions.RemoveEmptyEntries)
        .Select(p => new PlatformWorkingPeriodView(
            (DayOfWeek)int.Parse(p[..1], CultureInfo.InvariantCulture),
            TimeOnly.ParseExact(p[2..7], "HH:mm", CultureInfo.InvariantCulture),
            TimeOnly.ParseExact(p[8..13], "HH:mm", CultureInfo.InvariantCulture)))
        .ToList();
}
