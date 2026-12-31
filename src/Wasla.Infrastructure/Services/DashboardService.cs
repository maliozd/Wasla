using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Dashboard;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Orders;
using Wasla.Application.Reports;
using Wasla.Application.Time;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// The API's Dashboard. Today's figures are the shared order report for today (WAS-182); this service adds the latest
/// orders and the synchronization statistics, which are not report figures. The Web Panel is <see cref="DashboardPanelService"/>.
/// </summary>
public sealed class DashboardService : IDashboardService
{
    private const int RecentOrderCount = 10;

    private readonly ITenantDbContextFactory _dbFactory;
    private readonly IOrderReportService _reports;
    private readonly TimeProvider _time;

    public DashboardService(ITenantDbContextFactory dbFactory, IOrderReportService reports, TimeProvider time)
    {
        _dbFactory = dbFactory;
        _reports = reports;
        _time = time;
    }

    public async Task<DashboardResult> GetTodayAsync(Guid tenantId, CancellationToken ct)
    {
        var period = TodayPeriod();
        var report = await _reports.GetAsync(tenantId, new OrderReportFilter(period, Platform: null), ct);

        await using var db = await _dbFactory.CreateAsync(tenantId, ct);
        var recent = await RecentOrdersAsync(db, RecentOrderCount, ct);

        var summary = report.Summary;
        return new DashboardResult
        {
            Today = report,
            TodayOrderCount = summary.OrderCount,
            TodayOrderValue = summary.OrderValue,
            ActiveOrderCount = summary.InProgressOrderCount,
            CancelledOrderCount = summary.CancelledOrderCount,
            PlatformSummary = report.Platforms
                .Select(p => new DashboardResult.PlatformSummaryRow(p.Platform, p.Figures.OrderCount, p.Figures.OrderValue))
                .ToList(),
            RecentOrders = recent
        };
    }

    /// <summary>The latest orders of any day by the operational order time (WAS-125), like Orders and Live Screen.</summary>
    internal static async Task<IReadOnlyList<DashboardResult.RecentOrderRow>> RecentOrdersAsync(TenantDbContext db, int count, CancellationToken ct)
    {
        var recent = await db.Orders.AsNoTracking()
            .OrderByDescending(o => o.OrderedAt)
            .ThenBy(o => o.Id)
            .Take(count)
            .Select(o => new
            {
                o.Id,
                o.Platform,
                o.ExternalOrderId,
                o.ExternalOrderCode,
                o.ShortOrderCode,
                o.WaslaOrderNumber,
                o.InternalStatus,
                o.PlatformStatus,
                o.CustomerName,
                CustomerDataRemoved = o.CustomerDataRemovedAt != null,
                o.TotalAmount,
                TotalIsUnknown = o.ItemRemovalState == OrderItemRemovalState.AmountsUnknown,
                o.CreatedAtPlatform,
                o.ReceivedAt,
                o.OrderedAt
            })
            .ToListAsync(ct);

        return recent
            .Select(o => new DashboardResult.RecentOrderRow(
                o.Id,
                o.Platform,
                o.ExternalOrderCode,
                o.InternalStatus,
                o.CustomerName,
                o.TotalAmount,
                o.OrderedAt,
                o.CreatedAtPlatform != null)
            {
                ExternalOrderId = o.ExternalOrderId,
                TotalIsUnknown = o.TotalIsUnknown,
                ShortOrderCode = ShortOrderCodes.ApartFrom(o.ExternalOrderCode, o.ShortOrderCode),
                WaslaOrderNumber = o.WaslaOrderNumber,
                CustomerDataRemoved = o.CustomerDataRemoved,
                PlatformStatus = o.PlatformStatus,
                CreatedAtPlatformUtc = o.CreatedAtPlatform,
                ReceivedAtUtc = o.ReceivedAt
            })
            .ToList();
    }

    public async Task<DashboardSyncStatistics> GetTodaySyncStatisticsAsync(Guid tenantId, CancellationToken ct)
    {
        var period = TodayPeriod();
        var start = period.UtcStartInclusive;
        var end = period.UtcEndExclusive;

        await using var db = await _dbFactory.CreateAsync(tenantId, ct);
        var runs = db.SyncLogs.AsNoTracking().Where(s => s.StartedAt >= start && s.StartedAt < end);
        var total = await runs.CountAsync(ct);
        var succeeded = await runs.CountAsync(s => s.Status == SyncStatus.Success, ct);
        return new DashboardSyncStatistics(succeeded, total);
    }

    private OrderReportPeriod TodayPeriod() =>
        OrderReportFilters.ForPreset(OrderReportPreset.Today, _time.GetUtcNow().UtcDateTime, TimeZoneHelper.ResolveTurkeyTimeZone());
}
