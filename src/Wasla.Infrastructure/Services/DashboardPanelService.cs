using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Dashboard;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Orders;
using Wasla.Application.PlatformConnections;
using Wasla.Application.Reports;
using Wasla.Application.Time;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.PlatformManagement;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// The Web Panel (docs/orders/reporting.md, "The Panel"). Its figures are the shared reports of today and its states are the
/// Live Screen's own, so the Panel never says anything else than those screens. What it adds are two aggregate statements:
/// the orders in work by stage, and the same weekday of last week.
/// </summary>
public sealed class DashboardPanelService(
    ITenantDbContextFactory dbFactory,
    IOrderHoursReportService hours,
    IProductReportService products,
    IPlatformConnectionService connections,
    IYemeksepetiOrderIntakeReader yemeksepetiIntake,
    ILiveScreenPrintStatusReader printStatus,
    IPrintBridgeDeviceManagementService devices,
    TimeProvider time,
    ILogger<DashboardPanelService> logger) : IDashboardPanelService
{
    internal const int RecentOrderCount = 7;
    internal const int BestSellerCount = 4;

    public async Task<DashboardPanel> GetAsync(Guid tenantId, CancellationToken ct)
    {
        var nowUtc = time.GetUtcNow().UtcDateTime;
        var zone = TimeZoneHelper.ResolveTurkeyTimeZone();
        var today = new OrderReportFilter(OrderReportFilters.ForPreset(OrderReportPreset.Today, nowUtc, zone), Platform: null);

        async Task<T?> PartAsync<T>(string part, Func<Task<T>> read) where T : class
        {
            try
            {
                return await read();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("The Panel's part {Part} could not be read: {ExceptionType}. TenantId={TenantId}", part, ex.GetType().Name, tenantId);
                return null;
            }
        }

        return new DashboardPanel(
            nowUtc,
            await PartAsync("Today", async () =>
            {
                var report = await hours.GetHoursAsync(tenantId, today, ct);
                return new DashboardDay(report.Report, report.HourTotals);
            }),
            await PartAsync("WeekAgo", () => ReadWeekAgoAsync(tenantId, nowUtc, zone, ct)),
            await PartAsync("Kitchen", () => ReadKitchenAsync(tenantId, ct)),
            await PartAsync("RecentOrders", async () =>
            {
                await using var db = await dbFactory.CreateAsync(tenantId, ct);
                return await DashboardService.RecentOrdersAsync(db, RecentOrderCount, ct);
            }),
            await PartAsync<IReadOnlyList<DashboardProduct>>("BestSellers", async () =>
                (await products.GetProductsAsync(tenantId, today, ct)).Products
                    .Take(BestSellerCount)
                    .Select(product => new DashboardProduct(product.Name, product.Quantity))
                    .ToList()),
            await PartAsync("Platforms", () => ReadPlatformsAsync(tenantId, nowUtc, ct)),
            await PartAsync("Printing", () => ReadPrintingAsync(tenantId, nowUtc, ct)));
    }

    /// <summary>One statement: the orders of that day by local hour, and of those the ones placed until the same clock time.</summary>
    private async Task<DashboardWeekAgo> ReadWeekAgoAsync(Guid tenantId, DateTime nowUtc, TimeZoneInfo zone, CancellationToken ct)
    {
        var untilUtc = nowUtc.AddDays(-7);
        var period = OrderReportFilters.ForPreset(OrderReportPreset.Today, untilUtc, zone);

        await using var db = await dbFactory.CreateAsync(tenantId, ct);
        var groups = await OrderReportService.Cohort(db, new OrderReportFilter(period, Platform: null))
            .Select(OrderReportService.WithLocalHour(period, (o, hour) => new OrderOfHour { Hour = hour, OrderedAt = o.OrderedAt, Value = o.TotalAmount }))
            .GroupBy(o => o.Hour)
            .Select(g => new
            {
                Hour = g.Key,
                Count = g.Count(),
                CountUntilNow = g.Count(o => o.OrderedAt <= untilUtc),
                ValueUntilNow = g.Where(o => o.OrderedAt <= untilUtc).Sum(o => o.Value)
            })
            .ToListAsync(ct);

        var perHour = new int[24];
        foreach (var group in groups)
            perHour[group.Hour] = group.Count;
        return new DashboardWeekAgo(period.StartDate, groups.Sum(g => g.CountUntilNow), groups.Sum(g => g.ValueUntilNow), perHour);
    }

    private sealed class OrderOfHour
    {
        public int Hour { get; init; }
        public DateTime OrderedAt { get; init; }
        public decimal Value { get; init; }
    }

    /// <summary>One statement: the orders in work by stage, with the time each stage's oldest order waits since.</summary>
    private async Task<DashboardKitchen> ReadKitchenAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateAsync(tenantId, ct);
        var stages = await db.Orders.AsNoTracking()
            .Where(o => o.InternalStatus == OrderStatus.New || o.InternalStatus == OrderStatus.Preparing
                || o.InternalStatus == OrderStatus.ReadyForPickup || o.InternalStatus == OrderStatus.OnTheWay)
            .GroupBy(o => o.InternalStatus)
            .Select(g => new
            {
                Status = g.Key,
                Count = g.Count(),
                FirstOrderedAt = g.Min(o => o.OrderedAt),
                FirstAcceptedAt = g.Min(o => o.IsPreOrder ? null : o.AcceptedAt),
                WithoutAcceptedAt = g.Count(o => !o.IsPreOrder && o.AcceptedAt == null),
                FirstReadyAt = g.Min(o => o.IsPreOrder ? null : o.ReadyAt),
                WithoutReadyAt = g.Count(o => !o.IsPreOrder && o.ReadyAt == null)
            })
            .ToListAsync(ct);

        DashboardStage Stage(OrderStatus status)
        {
            if (stages.FirstOrDefault(s => s.Status == status) is not { } stage)
                return DashboardStage.Empty;
            // The oldest order is known only when every order of the stage has its time.
            var since = status switch
            {
                OrderStatus.New => stage.FirstOrderedAt,
                OrderStatus.Preparing when stage.WithoutAcceptedAt == 0 => stage.FirstAcceptedAt,
                OrderStatus.ReadyForPickup when stage.WithoutReadyAt == 0 => stage.FirstReadyAt,
                _ => (DateTime?)null
            };
            return new DashboardStage(stage.Count, since is { } utc ? DateTime.SpecifyKind(utc, DateTimeKind.Utc) : null);
        }

        return new DashboardKitchen(
            Stage(OrderStatus.New), Stage(OrderStatus.Preparing), Stage(OrderStatus.ReadyForPickup), Stage(OrderStatus.OnTheWay));
    }

    /// <summary>
    /// The Live Screen's connection states, and for a healthy platform whether its last reading showed the restaurant as
    /// open (WAS-282). The Worker reads it about every five minutes; an older reading says nothing about now.
    /// </summary>
    private async Task<IReadOnlyList<DashboardPlatform>> ReadPlatformsAsync(Guid tenantId, DateTime nowUtc, CancellationToken ct)
    {
        var list = await connections.GetListAsync(tenantId, ct);
        if (list.Count == 0)
            return [];

        var intake = list.Any(c => c.Platform == FoodPlatform.Yemeksepeti) ? await yemeksepetiIntake.GetAsync(tenantId, ct) : null;
        var states = LiveScreenSyncRules.Evaluate(list, intake, nowUtc).Platforms;

        var readSince = nowUtc - PlatformBranchStatusHistory.LongestPause;
        await using var db = await dbFactory.CreateAsync(tenantId, ct);
        var readings = await db.PlatformBranchStatusPeriods.AsNoTracking()
            .Where(p => p.IsCurrent && p.Until >= readSince)
            .Select(p => new { p.ConnectionId, p.StoreId, p.Status })
            .ToListAsync(ct);

        return list
            .Zip(states, (connection, sync) =>
            {
                if (sync.State == LiveScreenSyncState.SettingUp)
                    return new DashboardPlatform(connection.Platform, DashboardPlatformState.SettingUp);

                if (sync.State != LiveScreenSyncState.Live)
                {
                    var isNew = connection.Platform != FoodPlatform.Yemeksepeti
                        && PlatformConnectionListRules.Describe(connection, nowUtc).State == PlatformConnectionListState.AwaitingFirstSync;
                    return new DashboardPlatform(connection.Platform, isNew ? DashboardPlatformState.AwaitingFirstSync : DashboardPlatformState.Problem);
                }

                var reading = readings.FirstOrDefault(r => r.ConnectionId == connection.Id && string.Equals(r.StoreId, connection.StoreId, StringComparison.Ordinal));
                return new DashboardPlatform(connection.Platform, reading?.Status switch
                {
                    PlatformTargetStatus.Open => DashboardPlatformState.Open,
                    PlatformTargetStatus.Closed => DashboardPlatformState.Closed,
                    _ => DashboardPlatformState.Connected
                });
            })
            .ToList();
    }

    /// <summary>
    /// The Live Screen's printing status. That one keeps the devices for some seconds, which is right for a screen that asks
    /// again and again; before the Panel, opened once, says that the printer is not connected, it reads them now. So a
    /// printer that has just connected is connected, and the state never contradicts the last contact beside it.
    /// </summary>
    private async Task<DashboardPrinting> ReadPrintingAsync(Guid tenantId, DateTime nowUtc, CancellationToken ct)
    {
        var status = (await printStatus.ReadAsync(tenantId, [], nowUtc, ct)).Status;
        if (status.PrintBridge is LiveScreenPrintBridgePresence.Seen or LiveScreenPrintBridgePresence.Unknown)
            return new DashboardPrinting(status, null, NeverConnected: false);

        try
        {
            var active = (await devices.ListDevicesAsync(tenantId, ct)).Where(device => device.IsActive).ToList();
            status = status with { PrintBridge = LiveScreenPrintRules.Presence(active.Select(device => (device.IsActive, device.LastSeenAtUtc)), nowUtc) };
            if (status.PrintBridge != LiveScreenPrintBridgePresence.NotSeen)
                return new DashboardPrinting(status, null, NeverConnected: false);

            var seen = active.Where(device => device.LastSeenAtUtc is not null).MaxBy(device => device.LastSeenAtUtc);
            return new DashboardPrinting(
                status,
                seen is null ? null : new DashboardPrintDevice(seen.Name, DateTime.SpecifyKind(seen.LastSeenAtUtc!.Value, DateTimeKind.Utc)),
                NeverConnected: active.Count > 0 && seen is null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("The Panel could not read the printer computer's name: {ExceptionType}. TenantId={TenantId}", ex.GetType().Name, tenantId);
            return new DashboardPrinting(status, null, NeverConnected: false);
        }
    }
}
