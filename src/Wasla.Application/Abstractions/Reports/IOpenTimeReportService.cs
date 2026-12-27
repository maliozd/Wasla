using Wasla.Application.Reports;
using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Reports;

/// <summary>
/// How long each platform showed the restaurant as open during its working hours, as Wasla read it (WAS-282). Not the
/// platforms' own figure. See docs/orders/reporting.md.
/// </summary>
public interface IOpenTimeReportService
{
    /// <summary>One entry per connected platform and per platform with a history in the period, in platform order.</summary>
    Task<IReadOnlyList<PlatformOpenTime>> GetOpenTimeAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct);
}

/// <param name="UsesWorkingHours">False when the platform reported no working hours for some of the time: then all of that time counts, day and night.</param>
/// <param name="Days">Every local day of the period, oldest first.</param>
public sealed record PlatformOpenTime(FoodPlatform Platform, bool UsesWorkingHours, OpenTimeFigures Total, IReadOnlyList<OpenTimeDay> Days)
{
    /// <summary>How often the Worker reads a branch's status; the page says so.</summary>
    public const int ReadEveryMinutes = 5;
}

public sealed record OpenTimeDay(DateOnly Date, OpenTimeFigures Figures);

/// <summary>
/// Working time split into what Wasla saw. Time outside the working hours, before the platform's first read and after now
/// is in none of the three.
/// </summary>
/// <param name="NotMeasured">Working time without a read close enough: the Worker was down, a read failed or showed a state Wasla does not know.</param>
public sealed record OpenTimeFigures(TimeSpan Open, TimeSpan Closed, TimeSpan NotMeasured)
{
    public static OpenTimeFigures Empty { get; } = new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);

    public TimeSpan Measured => Open + Closed;

    public TimeSpan Expected => Measured + NotMeasured;

    /// <summary>Open time out of measured time, from 0 to 1; null when nothing was measured.</summary>
    public decimal? OpenShare => Share(Open, Measured);

    /// <summary>Measured time out of all working time, from 0 to 1; null without working time.</summary>
    public decimal? Coverage => Share(Measured, Expected);

    public static OpenTimeFigures operator +(OpenTimeFigures a, OpenTimeFigures b) =>
        new(a.Open + b.Open, a.Closed + b.Closed, a.NotMeasured + b.NotMeasured);

    private static decimal? Share(TimeSpan part, TimeSpan whole) => whole == TimeSpan.Zero ? null : (decimal)part.Ticks / whole.Ticks;
}
