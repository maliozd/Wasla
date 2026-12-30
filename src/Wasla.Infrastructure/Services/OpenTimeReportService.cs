using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.PlatformManagement;
using Wasla.Application.Reports;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// The open time report (WAS-282, docs/orders/reporting.md) from the stored stretches of branch status. A stretch counts as
/// what the platform showed; the time between stretches is not measured, never open or closed.
/// </summary>
public sealed class OpenTimeReportService(ITenantDbContextFactory dbFactory, TimeProvider time) : IOpenTimeReportService
{
    public async Task<IReadOnlyList<PlatformOpenTime>> GetOpenTimeAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var nowUtc = time.GetUtcNow().UtcDateTime;
        var start = filter.Period.UtcStartInclusive;
        var end = filter.Period.UtcEndExclusive;

        await using var db = await dbFactory.CreateAsync(tenantId, ct);
        var connected = await db.PlatformConnections.AsNoTracking().Where(c => c.IsActive).Select(c => c.Platform).Distinct().ToListAsync(ct);
        var reports = new List<PlatformOpenTime>();
        foreach (var platform in filter.Platform is { } one ? [one] : Enum.GetValues<FoodPlatform>())
        {
            var stretches = db.PlatformBranchStatusPeriods.AsNoTracking().Where(p => p.Platform == platform);
            var inPeriod = await stretches
                .Where(p => p.StartedAt < end && p.Until >= start)
                .OrderBy(p => p.StartedAt)
                .Select(p => new Stretch(p.StartedAt, p.Until, p.Status, p.WorkingHours))
                .ToListAsync(ct);
            // What was known before the period: from then on, an unread hour is one Wasla missed, not one before it measured.
            var before = await stretches
                .Where(p => p.Until < start)
                .OrderByDescending(p => p.Until)
                .Select(p => new Stretch(p.StartedAt, p.Until, p.Status, p.WorkingHours))
                .FirstOrDefaultAsync(ct);

            var isConnected = connected.Contains(platform);
            if (!isConnected && inPeriod.Count == 0)
                continue;
            if (before is not null)
                inPeriod.Insert(0, before);
            reports.Add(Build(filter.Period, platform, inPeriod, isConnected, nowUtc));
        }

        return reports;
    }

    internal sealed record Stretch(DateTime StartedAt, DateTime Until, PlatformTargetStatus Status, string? WorkingHours);

    /// <param name="stretches">In time order. The first may lie before the period.</param>
    /// <param name="isConnected">Without a connection nothing is read any more, so the time after the last stretch is not a gap.</param>
    internal static PlatformOpenTime Build(
        OrderReportPeriod period, FoodPlatform platform, IReadOnlyList<Stretch> stretches, bool isConnected, DateTime nowUtc)
    {
        var days = new OpenTimeFigures[period.DayCount];
        Array.Fill(days, OpenTimeFigures.Empty);
        var usesWorkingHours = true;

        void Add(DateTime from, DateTime until, string? workingHours, Func<TimeSpan, OpenTimeFigures> figures)
        {
            from = from < period.UtcStartInclusive ? period.UtcStartInclusive : from;
            until = until > period.UtcEndExclusive ? period.UtcEndExclusive : until;
            if (from >= until)
                return;
            usesWorkingHours &= workingHours is not null;
            foreach (var (opens, closes) in WorkingTime(period.TimeZone, workingHours, from, until))
            {
                for (var day = 0; day < days.Length; day++)
                {
                    var dayFrom = opens > period.DayStartsUtc[day] ? opens : period.DayStartsUtc[day];
                    var dayUntil = closes < period.DayStartsUtc[day + 1] ? closes : period.DayStartsUtc[day + 1];
                    if (dayFrom < dayUntil)
                        days[day] += figures(dayUntil - dayFrom);
                }
            }
        }

        static OpenTimeFigures Missed(TimeSpan t) => new(TimeSpan.Zero, TimeSpan.Zero, t);
        for (var i = 0; i < stretches.Count; i++)
        {
            var stretch = stretches[i];
            // Two connections of the platform could overlap only by a stored error; no moment is counted twice.
            var from = i > 0 && stretches[i - 1].Until > stretch.StartedAt ? stretches[i - 1].Until : stretch.StartedAt;
            Add(from, stretch.Until, stretch.WorkingHours, stretch.Status switch
            {
                PlatformTargetStatus.Open => t => new(t, TimeSpan.Zero, TimeSpan.Zero),
                PlatformTargetStatus.Closed => t => new(TimeSpan.Zero, t, TimeSpan.Zero),
                _ => Missed
            });

            // The unread time after it, by the hours known last.
            if (i + 1 < stretches.Count)
                Add(stretch.Until, stretches[i + 1].StartedAt, stretch.WorkingHours, Missed);
            else if (isConnected)
                Add(stretch.Until, nowUtc, stretch.WorkingHours, Missed);
        }

        return new PlatformOpenTime(
            platform,
            usesWorkingHours,
            days.Aggregate(OpenTimeFigures.Empty, (sum, day) => sum + day),
            days.Select((figures, i) => new OpenTimeDay(period.StartDate.AddDays(i), figures)).ToList());
    }

    /// <summary>The parts of a stretch that lie in the weekly working hours, without overlaps; all of it when the hours are not known.</summary>
    private static IEnumerable<(DateTime From, DateTime Until)> WorkingTime(TimeZoneInfo zone, string? workingHours, DateTime from, DateTime until)
    {
        if (workingHours is null)
            return [(from, until)];

        var hours = BranchWorkingHours.Parse(workingHours);
        var firstDay = OrderReportFilters.LocalToday(from, zone).AddDays(-1);
        var lastDay = OrderReportFilters.LocalToday(until, zone);
        var open = new List<(DateTime From, DateTime Until)>();
        for (var day = firstDay; day <= lastDay; day = day.AddDays(1))
        {
            foreach (var period in hours.Where(h => h.Day == day.DayOfWeek))
            {
                var opens = ToUtc(day.ToDateTime(period.Opens), zone);
                var closes = ToUtc((period.Closes <= period.Opens ? day.AddDays(1) : day).ToDateTime(period.Closes), zone);
                opens = opens < from ? from : opens;
                closes = closes > until ? until : closes;
                if (opens < closes)
                    open.Add((opens, closes));
            }
        }

        var merged = new List<(DateTime From, DateTime Until)>();
        foreach (var part in open.OrderBy(p => p.From))
        {
            if (merged.Count > 0 && part.From <= merged[^1].Until)
                merged[^1] = (merged[^1].From, part.Until > merged[^1].Until ? part.Until : merged[^1].Until);
            else
                merged.Add(part);
        }

        return merged;
    }

    /// <summary>A local clock time as UTC; one that the clock skips is read as the time it jumps to.</summary>
    private static DateTime ToUtc(DateTime local, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTimeToUtc(zone.IsInvalidTime(local) ? local.AddHours(1) : local, zone);
}
