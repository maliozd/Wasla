using System.Globalization;
using Wasla.Application.Time;

namespace Wasla.Web.Ui;

/// <summary>
/// Shows a stored UTC timestamp on the tenant and signup pages: in Turkey time, as the order screens show theirs. Wasla
/// has no tenant or user time zone setting yet. The value never follows the server's own time zone.
/// </summary>
public static class UtcTimestampPresentation
{
    /// <summary>Round-trip ISO 8601 value with a "Z" suffix, for <c>&lt;time datetime&gt;</c> and sort keys.</summary>
    public static string ToIso(DateTime value) =>
        AsUtc(value).ToString("O", CultureInfo.InvariantCulture);

    /// <summary>Short date and time in Turkey time and the current culture.</summary>
    public static string ToTurkeyDisplay(DateTime value) =>
        TimeZoneInfo.ConvertTimeFromUtc(AsUtc(value), TimeZoneHelper.ResolveTurkeyTimeZone())
            .ToString("g", CultureInfo.CurrentCulture);

    // SQL Server datetime2 values come back with DateTimeKind.Unspecified; they are stored as UTC.
    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}
