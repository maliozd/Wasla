using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Reports;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// The duration report (WAS-202, docs/orders/reporting.md). Each stage is one SQL statement that counts its orders per
/// duration in whole seconds, with the unmeasured and the implausible ones as their own groups, so a stage's counts and
/// times come from one read. A stage returns at most one row per second of four hours; no order row is loaded.
/// </summary>
public sealed class OrderDurationReportService(ITenantDbContextFactory dbFactory) : IOrderDurationReportService
{
    private const int NotMeasured = -1;
    private const int Implausible = -2;
    private const int Apart = -3;

    public async Task<IReadOnlyList<OrderStageDuration>> GetDurationsAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        await using var db = await dbFactory.CreateAsync(tenantId, ct);
        // A pre-order waits for its hour, not for the kitchen.
        var orders = OrderReportService.Cohort(db, filter).Where(o => !o.IsPreOrder);
        return
        [
            await MeasureAsync(OrderDurationStage.Acceptance, Acceptance(orders), ct),
            await MeasureAsync(OrderDurationStage.Preparation, Preparation(orders), ct),
            await MeasureAsync(OrderDurationStage.CourierWait, CourierWait(orders), ct)
        ];
    }

    private sealed class Interval
    {
        /// <summary>Both sources are ones the stage may use.</summary>
        public bool Allowed { get; init; }
        public bool Noted { get; init; }
        /// <summary>Counted beside the stage and part of neither its orders nor its times.</summary>
        public bool Apart { get; init; }
        public DateTime? Start { get; init; }
        public DateTime? End { get; init; }
    }

    // Only what a person approved: an automatic approval takes seconds and would make the restaurant look faster than it is.
    // The platform's own order time only: without one, Wasla knows when it received the order, not when it was placed.
    private static IQueryable<Interval> Acceptance(IQueryable<Order> orders) => orders
        .Where(o => o.AcceptedAt != null
                    || o.InternalStatus == OrderStatus.Preparing || o.InternalStatus == OrderStatus.ReadyForPickup
                    || o.InternalStatus == OrderStatus.OnTheWay || o.InternalStatus == OrderStatus.Delivered)
        .Select(o => new Interval
        {
            Allowed = o.AcceptedAtSource == OrderMilestoneSource.OperatorAction,
            Noted = false,
            Apart = o.AcceptedAtSource == OrderMilestoneSource.AutomaticApproval,
            Start = o.CreatedAtPlatform,
            End = o.AcceptedAt
        });

    private static IQueryable<Interval> Preparation(IQueryable<Order> orders) => orders
        .Where(o => o.ReadyAt != null
                    || o.InternalStatus == OrderStatus.ReadyForPickup || o.InternalStatus == OrderStatus.OnTheWay || o.InternalStatus == OrderStatus.Delivered)
        .Select(o => new Interval
        {
            Allowed = (o.AcceptedAtSource == OrderMilestoneSource.OperatorAction || o.AcceptedAtSource == OrderMilestoneSource.AutomaticApproval)
                      && o.ReadyAtSource == OrderMilestoneSource.OperatorAction,
            Noted = false,
            Apart = false,
            Start = o.AcceptedAt,
            End = o.ReadyAt
        });

    // Only the platform knows when its courier left, so that end is a time Wasla saw; the page says so.
    private static IQueryable<Interval> CourierWait(IQueryable<Order> orders) => orders
        .Where(o => o.FulfillmentMode == null || o.FulfillmentMode != OrderFulfillmentMode.CustomerPickup)
        .Where(o => o.OnTheWayAt != null || o.InternalStatus == OrderStatus.OnTheWay || o.InternalStatus == OrderStatus.Delivered)
        .Select(o => new Interval
        {
            Allowed = o.ReadyAtSource == OrderMilestoneSource.OperatorAction
                      && (o.OnTheWayAtSource == OrderMilestoneSource.OperatorAction || o.OnTheWayAtSource == OrderMilestoneSource.ObservedBySync),
            Noted = o.OnTheWayAtSource == OrderMilestoneSource.ObservedBySync,
            Apart = false,
            Start = o.ReadyAt,
            End = o.OnTheWayAt
        });

    private static async Task<OrderStageDuration> MeasureAsync(OrderDurationStage stage, IQueryable<Interval> intervals, CancellationToken ct)
    {
        var longest = (int)OrderDurations.LongestPlausible.TotalSeconds;
        var groups = await intervals
            .Select(i => new
            {
                i.Noted,
                Seconds = i.Apart ? Apart : !i.Allowed || i.Start == null || i.End == null
                    ? NotMeasured
                    : i.End < i.Start || i.End > i.Start.Value.AddSeconds(longest)
                        ? Implausible
                        : EF.Functions.DateDiffSecond(i.Start, i.End)!.Value
            })
            .GroupBy(i => new { i.Seconds, i.Noted })
            .Select(g => new { g.Key.Seconds, g.Key.Noted, Orders = g.Count() })
            .ToListAsync(ct);

        var measured = groups.Where(g => g.Seconds >= 0).ToList();
        var count = measured.Sum(g => g.Orders);
        var perSecond = measured.GroupBy(g => g.Seconds).ToDictionary(g => g.Key, g => g.Sum(x => x.Orders));
        var enough = count >= OrderDurations.MinimumSample;
        return new OrderStageDuration(
            stage,
            groups.Where(g => g.Seconds != Apart).Sum(g => g.Orders),
            count,
            groups.Where(g => g.Seconds == Implausible).Sum(g => g.Orders),
            groups.Where(g => g.Seconds == Apart || (g.Seconds >= 0 && g.Noted)).Sum(g => g.Orders),
            enough ? OrderDurations.Percentile(perSecond, 0.5m) : null,
            enough ? OrderDurations.Percentile(perSecond, 0.9m) : null);
    }
}
