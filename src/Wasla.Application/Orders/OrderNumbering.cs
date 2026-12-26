using Wasla.Application.Time;
using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>
/// The days and sequences of the restaurant's own order numbers (WAS-358). A numbering day runs from 05:00 to 05:00
/// Turkey time, so a night's orders share one day.
/// </summary>
public static class OrderNumbering
{
    /// <summary>The sequence that never restarts. Daily sequences are the numbering day as yyyyMMdd.</summary>
    public const int CountingOnSequence = 0;

    private static readonly TimeOnly DailyRestart = new(5, 0);

    public static int SequenceAt(OrderNumberingMode mode, DateTime utcNow)
    {
        if (mode != OrderNumberingMode.RestartDaily)
            return CountingOnSequence;

        var day = NumberingDay(utcNow);
        return day.Year * 10_000 + day.Month * 100 + day.Day;
    }

    /// <summary>The first 05:00 Turkey time after <paramref name="utcNow"/>.</summary>
    public static DateTime NextRestartUtc(DateTime utcNow)
    {
        var restart = NumberingDay(utcNow).AddDays(1).ToDateTime(DailyRestart);
        return TimeZoneInfo.ConvertTimeToUtc(restart, TimeZoneHelper.ResolveTurkeyTimeZone());
    }

    private static DateOnly NumberingDay(DateTime utcNow)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), TimeZoneHelper.ResolveTurkeyTimeZone());
        var day = DateOnly.FromDateTime(local);
        return TimeOnly.FromDateTime(local) < DailyRestart ? day.AddDays(-1) : day;
    }
}

/// <summary>
/// The saved choice and when it applies: a change waits for the next 05:00, so the numbers of a running day are never
/// mixed. <paramref name="UntilChange"/> applies before <paramref name="ChangesAtUtc"/>.
/// </summary>
public sealed record OrderNumberingChoice(OrderNumberingMode Mode, OrderNumberingMode UntilChange, DateTime? ChangesAtUtc)
{
    public static readonly OrderNumberingChoice Default = new(OrderNumberingMode.KeepCounting, OrderNumberingMode.KeepCounting, null);

    public OrderNumberingMode ModeAt(DateTime utcNow) => PendingChangeAt(utcNow) is null ? Mode : UntilChange;

    /// <summary>When the chosen mode starts, while it has not started yet; otherwise null.</summary>
    public DateTime? PendingChangeAt(DateTime utcNow) =>
        ChangesAtUtc is { } changesAt && utcNow < changesAt ? DateTime.SpecifyKind(changesAt, DateTimeKind.Utc) : null;

    /// <summary>Choosing what applies now takes a waiting change back; anything else starts at the next 05:00.</summary>
    public OrderNumberingChoice Choose(OrderNumberingMode mode, DateTime utcNow)
    {
        if (mode == Mode)
            return this;

        var current = ModeAt(utcNow);
        return mode == current
            ? new OrderNumberingChoice(current, current, null)
            : new OrderNumberingChoice(mode, current, OrderNumbering.NextRestartUtc(utcNow));
    }
}
