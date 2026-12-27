using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Orders;
using Wasla.Application.Reports;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// The order report (WAS-182, docs/orders/reporting.md). One SQL statement groups the cohort by platform, stored
/// status, local day and how a cancelled order ended (origin and reason code) and returns at most one row per group;
/// summary, platform rows, day rows, days per platform and reason counts are summed from those rows, so they reconcile and
/// come from one consistent read. No order, item or payload is loaded.
/// </summary>
public sealed class OrderReportService : IOrderReportService, IOrderHoursReportService
{
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    private readonly ITenantDbContextFactory _dbFactory;
    private readonly TimeProvider _time;

    public OrderReportService(ITenantDbContextFactory dbFactory, TimeProvider time)
    {
        _dbFactory = dbFactory;
        _time = time;
    }

    public async Task<OrderReport> GetAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        await using var db = await _dbFactory.CreateAsync(tenantId, ct);
        var groups = await QueryGroupsAsync(db, filter, ct);
        return Build(filter, groups, _time.GetUtcNow().UtcDateTime);
    }

    public async Task<OrderHoursReport> GetHoursAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        await using var db = await _dbFactory.CreateAsync(tenantId, ct);
        var groups = await QueryHourGroupsAsync(db, filter, ct);
        return BuildHours(filter, groups, _time.GetUtcNow().UtcDateTime);
    }

    internal sealed record Group(
        FoodPlatform Platform,
        OrderStatus Status,
        DateOnly Day,
        int Count,
        decimal Value,
        OrderCancellationOrigin? Origin = null,
        FoodPlatform? ReasonPlatform = null,
        int? ReasonCode = null,
        int Hour = 0);

    /// <summary>The report's orders: placed inside the period, on the filter's platform when it names one.</summary>
    internal static IQueryable<Order> Cohort(TenantDbContext db, OrderReportFilter filter)
    {
        var start = filter.Period.UtcStartInclusive;
        var end = filter.Period.UtcEndExclusive;
        var orders = db.Orders.AsNoTracking().Where(o => o.OrderedAt >= start && o.OrderedAt < end);
        return filter.Platform is { } platform ? orders.Where(o => o.Platform == platform) : orders;
    }

    internal static async Task<IReadOnlyList<Group>> QueryGroupsAsync(TenantDbContext db, OrderReportFilter filter, CancellationToken ct)
    {
        var period = filter.Period;
        var key = WithLocalDay(
            (o, day) => new { o.Platform, o.InternalStatus, Day = day, o.CancellationOrigin, o.CancellationReasonPlatform, o.CancellationReasonCode },
            LocalDayExpression(period));
        var rows = await Cohort(db, filter)
            .GroupBy(key)
            .Select(g => new
            {
                g.Key.Platform,
                g.Key.InternalStatus,
                g.Key.Day,
                g.Key.CancellationOrigin,
                g.Key.CancellationReasonPlatform,
                g.Key.CancellationReasonCode,
                Count = g.Count(),
                Value = g.Sum(o => o.TotalAmount)
            })
            .ToListAsync(ct);

        return rows
            .Select(r => new Group(
                r.Platform, r.InternalStatus, DateOnly.FromDateTime(r.Day), r.Count, r.Value,
                r.CancellationOrigin, r.CancellationReasonPlatform, r.CancellationReasonCode))
            .ToList();
    }

    /// <summary>
    /// The groups of <see cref="QueryGroupsAsync"/> split by local hour too (WAS-197), from one statement, so the hours and
    /// the report they belong to count the same orders. At most 24 times as many rows, whatever the order volume.
    /// </summary>
    internal static async Task<IReadOnlyList<Group>> QueryHourGroupsAsync(TenantDbContext db, OrderReportFilter filter, CancellationToken ct)
    {
        var period = filter.Period;
        var key = WithLocalDayAndHour(
            (o, day, hour) => new { o.Platform, o.InternalStatus, Day = day, Hour = hour, o.CancellationOrigin, o.CancellationReasonPlatform, o.CancellationReasonCode },
            LocalClockExpression<DateTime>(period, nameof(DateTime.Date)),
            LocalClockExpression<int>(period, nameof(DateTime.Hour)));
        var rows = await Cohort(db, filter)
            .GroupBy(key)
            .Select(g => new
            {
                g.Key.Platform,
                g.Key.InternalStatus,
                g.Key.Day,
                g.Key.Hour,
                g.Key.CancellationOrigin,
                g.Key.CancellationReasonPlatform,
                g.Key.CancellationReasonCode,
                Count = g.Count(),
                Value = g.Sum(o => o.TotalAmount)
            })
            .ToListAsync(ct);

        return rows
            .Select(r => new Group(
                r.Platform, r.InternalStatus, DateOnly.FromDateTime(r.Day), r.Count, r.Value,
                r.CancellationOrigin, r.CancellationReasonPlatform, r.CancellationReasonCode, r.Hour))
            .ToList();
    }

    internal static OrderHoursReport BuildHours(OrderReportFilter filter, IReadOnlyList<Group> groups, DateTime generatedAtUtc)
    {
        var period = filter.Period;
        var counts = new int[7, 24];
        foreach (var group in groups)
            counts[(int)group.Day.DayOfWeek, group.Hour] += group.Count;

        var weekdays = Enumerable.Range(0, Math.Min(period.DayCount, 7))
            .Select(i => period.StartDate.AddDays(i).DayOfWeek)
            .OrderBy(OrderHoursReport.WeekOrder)
            .Select(weekday => new OrderHoursWeekday(
                weekday,
                Enumerable.Range(0, period.DayCount).Count(i => period.StartDate.AddDays(i).DayOfWeek == weekday),
                Enumerable.Range(0, 24).Select(hour => counts[(int)weekday, hour]).ToList()))
            .ToList();
        return new OrderHoursReport(Build(filter, groups, generatedAtUtc), weekdays);
    }

    internal static OrderReport Build(OrderReportFilter filter, IReadOnlyList<Group> groups, DateTime generatedAtUtc)
    {
        var period = filter.Period;
        var days = EmptyDays(period);
        var platforms = new Dictionary<FoodPlatform, OrderReportFigures>();
        var platformDays = new Dictionary<FoodPlatform, OrderReportFigures[]>();
        var reasons = new Dictionary<(FoodPlatform Platform, int Code), int>();
        var summary = OrderReportFigures.Empty;

        foreach (var group in groups)
        {
            var index = group.Day.DayNumber - period.StartDate.DayNumber;
            if (index < 0 || index >= days.Length)
                throw new InvalidOperationException(
                    $"An order group was dated {group.Day:yyyy-MM-dd}, outside the report period {period.StartDate:yyyy-MM-dd}..{period.EndDate:yyyy-MM-dd}.");

            var reason = group.ReasonPlatform is { } reasonPlatform && group.ReasonCode is { } reasonCode
                ? (reasonPlatform, reasonCode)
                : ((FoodPlatform, int)?)null;
            var figures = OrderReportFigures.ForStatus(group.Status, group.Count, group.Value, group.Origin, reason is not null);
            if (reason is { } recorded && group.Status == OrderStatus.Cancelled)
                reasons[recorded] = reasons.GetValueOrDefault(recorded) + group.Count;

            summary += figures;
            days[index] += figures;
            platforms[group.Platform] = platforms.TryGetValue(group.Platform, out var sum) ? sum + figures : figures;
            if (!platformDays.TryGetValue(group.Platform, out var ofPlatform))
                platformDays[group.Platform] = ofPlatform = EmptyDays(period);
            ofPlatform[index] += figures;
        }

        var platformRows = platforms
            .OrderByDescending(p => p.Value.OrderCount)
            .ThenBy(p => (int)p.Key)
            .Select(p => new OrderReportPlatformRow(p.Key, p.Value))
            .ToList();
        var platformDayRows = platformRows
            .Select(p => new OrderReportPlatformDays(p.Platform, DayRows(period, platformDays[p.Platform])))
            .ToList();
        var reasonRows = reasons
            .OrderByDescending(r => r.Value)
            .ThenBy(r => (int)r.Key.Platform)
            .ThenBy(r => r.Key.Code)
            .Select(r => new OrderReportCancellationReasonRow(r.Key.Platform, r.Key.Code, r.Value))
            .ToList();

        return new OrderReport(filter, OrderCurrency.Code, generatedAtUtc, summary, platformRows, DayRows(period, days), platformDayRows, reasonRows);
    }

    private static OrderReportFigures[] EmptyDays(OrderReportPeriod period)
    {
        var days = new OrderReportFigures[period.DayCount];
        Array.Fill(days, OrderReportFigures.Empty);
        return days;
    }

    private static List<OrderReportDayRow> DayRows(OrderReportPeriod period, OrderReportFigures[] days) => days
        .Select((figures, i) => new OrderReportDayRow(
            period.StartDate.AddDays(i), period.DayStartsUtc[i], period.DayStartsUtc[i + 1], figures))
        .ToList();

    /// <summary>
    /// The local day of <c>Order.OrderedAt</c> as SQL, for orders inside the period. A stretch of 24-hour days with one
    /// UTC offset is <c>CONVERT(date, DATEADD(minute, offset, OrderedAt))</c>; a day that is not 24 hours long (a
    /// daylight-saving change) is matched by its own UTC bounds. Stretches are chained by their UTC end, so every order
    /// lands on the day whose bounds hold it. A Türkiye period after 2016 is one stretch at +180 minutes.
    /// </summary>
    internal static Expression<Func<Order, DateTime>> LocalDayExpression(OrderReportPeriod period)
    {
        var order = Expression.Parameter(typeof(Order), "o");
        var orderedAt = Expression.Property(order, nameof(Order.OrderedAt));
        var stretches = Stretches(period);

        Expression DayOf(Stretch s) => s.OffsetMinutes is { } minutes
            ? Expression.Property(
                Expression.Call(orderedAt, typeof(DateTime).GetMethod(nameof(DateTime.AddMinutes))!, Expression.Constant((double)minutes)),
                nameof(DateTime.Date))
            : Expression.Constant(s.FirstDay.ToDateTime(TimeOnly.MinValue));

        Expression body = DayOf(stretches[^1]);
        for (var i = stretches.Count - 2; i >= 0; i--)
            body = Expression.Condition(Expression.LessThan(orderedAt, Expression.Constant(stretches[i].UtcEndExclusive)), DayOf(stretches[i]), body);

        return Expression.Lambda<Func<Order, DateTime>>(body, order);
    }

    /// <summary>
    /// The local <c>Date</c> or <c>Hour</c> of <c>Order.OrderedAt</c> as SQL, for orders inside the period: what a calendar
    /// and a clock on the wall showed. Each stretch with one UTC offset is that part of
    /// <c>DATEADD(minute, offset, OrderedAt)</c>; when clocks go back, both passes of the repeated hour count in it. A
    /// Türkiye period after 2016 is one stretch at +180 minutes.
    /// </summary>
    private static Expression<Func<Order, T>> LocalClockExpression<T>(OrderReportPeriod period, string part)
    {
        var order = Expression.Parameter(typeof(Order), "o");
        var orderedAt = Expression.Property(order, nameof(Order.OrderedAt));
        var offsets = OffsetStretches(period);

        Expression PartAt(int minutes) => Expression.Property(
            Expression.Call(orderedAt, typeof(DateTime).GetMethod(nameof(DateTime.AddMinutes))!, Expression.Constant((double)minutes)),
            part);

        Expression body = PartAt(offsets[^1].OffsetMinutes);
        for (var i = offsets.Count - 2; i >= 0; i--)
            body = Expression.Condition(Expression.LessThan(orderedAt, Expression.Constant(offsets[i].UtcEndExclusive)), PartAt(offsets[i].OffsetMinutes), body);

        return Expression.Lambda<Func<Order, T>>(body, order);
    }

    /// <summary>The period cut where the zone's UTC offset changes. Offsets change on quarter hours, so those are looked at.</summary>
    internal static IReadOnlyList<(DateTime UtcEndExclusive, int OffsetMinutes)> OffsetStretches(OrderReportPeriod period)
    {
        var step = TimeSpan.FromMinutes(15);
        var stretches = new List<(DateTime UtcEndExclusive, int OffsetMinutes)>();
        for (var at = period.UtcStartInclusive; at < period.UtcEndExclusive; at += step)
        {
            var minutes = (int)period.TimeZone.GetUtcOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)).TotalMinutes;
            var end = at + step < period.UtcEndExclusive ? at + step : period.UtcEndExclusive;
            if (stretches.Count > 0 && stretches[^1].OffsetMinutes == minutes)
                stretches[^1] = (end, minutes);
            else
                stretches.Add((end, minutes));
        }

        return stretches;
    }

    /// <param name="OffsetMinutes">The stretch's UTC offset, or null for a single day that is not 24 hours long.</param>
    internal sealed record Stretch(DateOnly FirstDay, DateTime UtcEndExclusive, int? OffsetMinutes);

    internal static IReadOnlyList<Stretch> Stretches(OrderReportPeriod period)
    {
        var stretches = new List<Stretch>();
        for (var i = 0; i < period.DayCount; i++)
        {
            var date = period.StartDate.AddDays(i);
            var startUtc = period.DayStartsUtc[i];
            var endUtc = period.DayStartsUtc[i + 1];
            var offset = date.ToDateTime(TimeOnly.MinValue) - startUtc;
            int? minutes = endUtc - startUtc == Day && offset.Ticks % TimeSpan.TicksPerMinute == 0
                ? (int)offset.TotalMinutes
                : null;

            if (minutes is not null && stretches.Count > 0 && stretches[^1].OffsetMinutes == minutes)
                stretches[^1] = stretches[^1] with { UtcEndExclusive = endUtc };
            else
                stretches.Add(new Stretch(date, endUtc, minutes));
        }

        return stretches;
    }

    /// <summary>Puts <paramref name="localDay"/> in place of the second parameter of <paramref name="key"/>.</summary>
    private static Expression<Func<Order, TKey>> WithLocalDay<TKey>(
        Expression<Func<Order, DateTime, TKey>> key,
        Expression<Func<Order, DateTime>> localDay)
    {
        var order = key.Parameters[0];
        var day = new ReplaceParameter(localDay.Parameters[0], order).Visit(localDay.Body);
        var body = new ReplaceParameter(key.Parameters[1], day).Visit(key.Body);
        return Expression.Lambda<Func<Order, TKey>>(body, order);
    }

    /// <summary>Puts the local hour of the order time in place of the second parameter of <paramref name="selector"/>.</summary>
    internal static Expression<Func<Order, TResult>> WithLocalHour<TResult>(OrderReportPeriod period, Expression<Func<Order, int, TResult>> selector)
    {
        var order = selector.Parameters[0];
        var localHour = LocalClockExpression<int>(period, nameof(DateTime.Hour));
        var hour = new ReplaceParameter(localHour.Parameters[0], order).Visit(localHour.Body);
        return Expression.Lambda<Func<Order, TResult>>(new ReplaceParameter(selector.Parameters[1], hour).Visit(selector.Body), order);
    }

    /// <summary>Puts the local day and hour in place of the second and third parameters of <paramref name="key"/>.</summary>
    private static Expression<Func<Order, TKey>> WithLocalDayAndHour<TKey>(
        Expression<Func<Order, DateTime, int, TKey>> key,
        Expression<Func<Order, DateTime>> localDay,
        Expression<Func<Order, int>> localHour)
    {
        var order = key.Parameters[0];
        var day = new ReplaceParameter(localDay.Parameters[0], order).Visit(localDay.Body);
        var hour = new ReplaceParameter(localHour.Parameters[0], order).Visit(localHour.Body);
        var body = new ReplaceParameter(key.Parameters[2], hour).Visit(new ReplaceParameter(key.Parameters[1], day).Visit(key.Body));
        return Expression.Lambda<Func<Order, TKey>>(body, order);
    }

    private sealed class ReplaceParameter(ParameterExpression from, Expression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
