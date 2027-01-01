using System.Globalization;

namespace Wasla.Application.OwnChannel;

/// <summary>One day's opening time. A close at or before the open is on the next day; the same time means the whole day.</summary>
public sealed record OwnChannelDayHours(TimeOnly Opens, TimeOnly Closes);

/// <summary>
/// The week's opening hours of the own channel, in the restaurant's local time, one range a day. Stored as one text,
/// <c>1=11:00-23:30;5=11:00-02:00</c>, with <see cref="DayOfWeek"/> numbers; a day that is missing is closed.
/// </summary>
public sealed class OwnChannelOpeningHours
{
    private readonly SortedDictionary<DayOfWeek, OwnChannelDayHours> _days;

    public OwnChannelOpeningHours(IEnumerable<KeyValuePair<DayOfWeek, OwnChannelDayHours>> days) =>
        _days = new SortedDictionary<DayOfWeek, OwnChannelDayHours>(days.ToDictionary(d => d.Key, d => d.Value));

    /// <summary>The days as people list them here: Monday first.</summary>
    public static IReadOnlyList<DayOfWeek> Week { get; } =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];

    public bool IsEmpty => _days.Count == 0;

    public OwnChannelDayHours? On(DayOfWeek day) => _days.GetValueOrDefault(day);

    public bool IsOpenAt(DateTime localTime)
    {
        var time = TimeOnly.FromDateTime(localTime);
        if (On(localTime.DayOfWeek) is { } today && time >= today.Opens && (today.Closes <= today.Opens || time < today.Closes))
            return true;

        // Yesterday's hours may reach into today.
        return On(localTime.AddDays(-1).DayOfWeek) is { } yesterday && yesterday.Closes <= yesterday.Opens && time < yesterday.Closes;
    }

    public override string ToString() => string.Join(';', _days.Select(d =>
        string.Create(CultureInfo.InvariantCulture, $"{(int)d.Key}={d.Value.Opens:HH\\:mm}-{d.Value.Closes:HH\\:mm}")));

    /// <summary>Reads the stored text. A part that cannot be read counts as a closed day.</summary>
    public static OwnChannelOpeningHours Parse(string? stored)
    {
        var days = new Dictionary<DayOfWeek, OwnChannelDayHours>();
        foreach (var part in (stored ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Length == 13 && part[1] == '=' && part[7] == '-'
                && part[0] is >= '0' and <= '6'
                && TryTime(part[2..7], out var opens)
                && TryTime(part[8..], out var closes))
                days[(DayOfWeek)(part[0] - '0')] = new OwnChannelDayHours(opens, closes);
        }

        return new OwnChannelOpeningHours(days);
    }

    public static bool TryTime(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
}
