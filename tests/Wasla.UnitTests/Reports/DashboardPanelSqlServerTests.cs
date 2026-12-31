using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Dashboard;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Orders;
using Wasla.UnitTests.Web;

namespace Wasla.UnitTests.Reports;

/// <summary>
/// The Panel's own two statements on a real SQL Server: the orders in work by stage with their oldest wait, and the same
/// weekday of last week, whole and until the same clock time. Türkiye is UTC+3, so its day starts at 21:00 UTC the day
/// before. The platforms and the printer are left unreadable here: they come from their own services.
/// </summary>
public sealed class DashboardPanelSqlServerTests(SqlServerTenantDatabase database) : IClassFixture<SqlServerTenantDatabase>
{
    // Wednesday 30 December 2026, 19:42 in Türkiye.
    private static readonly DateTime Now = DashboardPanelSeed.Now;
    private static readonly Guid TenantId = Guid.NewGuid();

    private int _number;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheKitchen_CountsEveryDaysOrdersInWork_WithTheOldestKnownWait()
    {
        await SeedAsync(
            Order(OrderStatus.New, Now.AddMinutes(-6)),
            Order(OrderStatus.New, Now.AddMinutes(-2)),
            Order(OrderStatus.Preparing, Now.AddMinutes(-40), acceptedAt: Now.AddMinutes(-19)),
            Order(OrderStatus.Preparing, Now.AddDays(-1), acceptedAt: Now.AddMinutes(-5)),
            // Accepted this morning for the evening: it waits for its hour, not for the kitchen.
            Order(OrderStatus.Preparing, Now.AddHours(-9), acceptedAt: Now.AddHours(-8), isPreOrder: true),
            Order(OrderStatus.ReadyForPickup, Now.AddMinutes(-50), acceptedAt: Now.AddMinutes(-49), readyAt: Now.AddMinutes(-5)),
            Order(OrderStatus.ReadyForPickup, Now.AddMinutes(-60), acceptedAt: Now.AddMinutes(-59), readyAt: null),
            Order(OrderStatus.OnTheWay, Now.AddMinutes(-70), acceptedAt: Now.AddMinutes(-69), readyAt: Now.AddMinutes(-30)),
            Order(OrderStatus.Delivered, Now.AddMinutes(-90)),
            Order(OrderStatus.Cancelled, Now.AddMinutes(-90)));

        var kitchen = (await PanelAsync()).Kitchen!;

        Assert.Equal(new DashboardStage(2, Now.AddMinutes(-6)), kitchen.New);
        Assert.Equal(new DashboardStage(3, Now.AddMinutes(-19)), kitchen.Preparing);
        Assert.Equal(new DashboardStage(2, null), kitchen.Ready);
        Assert.Equal(new DashboardStage(1, null), kitchen.OnTheWay);
        Assert.Equal(8, kitchen.OrderCount);
    }

    [Fact]
    public async Task LastWeek_StopsAtTheSameClockTime_AndKeepsItsWholeDayByHour()
    {
        var weekAgo = Now.AddDays(-7);
        await SeedAsync(
            // 22 December 23:59:59.9999999 and 24 December 00:00 are other days.
            Order(OrderStatus.Delivered, weekAgo.Date.AddHours(-3).AddTicks(-1), 1000m),
            Order(OrderStatus.Delivered, weekAgo.Date.AddHours(21), 1000m),
            // 23 December: at midnight, cancelled at noon, at 19:42 exactly, one tick later, and at 23:30.
            Order(OrderStatus.Delivered, weekAgo.Date.AddHours(-3), 10.10m),
            Order(OrderStatus.Cancelled, weekAgo.Date.AddHours(9), 20.20m),
            Order(OrderStatus.Delivered, weekAgo, 30.30m),
            Order(OrderStatus.Delivered, weekAgo.AddTicks(1), 40.40m),
            Order(OrderStatus.Delivered, weekAgo.Date.AddHours(20.5), 50.50m),
            Order(OrderStatus.Delivered, Now.AddHours(-1), 70.70m));

        var panel = await PanelAsync();

        var before = panel.WeekAgo!;
        Assert.Equal((new DateOnly(2026, 12, 23), 3, 60.60m, true), (before.Date, before.OrderCountUntilNow, before.OrderValueUntilNow, before.HasOrders));
        Assert.Equal([(0, 1), (12, 1), (19, 2), (23, 1)], Filled(before.Hours));
        Assert.Equal([(18, 1)], Filled(panel.Today!.Hours));
        Assert.Equal(70.70m, panel.Today.Report.Summary.OrderValue);
    }

    [Fact]
    public async Task AnEmptyRestaurant_HasAnEmptyPanel()
    {
        await SeedAsync();

        var panel = await PanelAsync();

        Assert.Equal(0, panel.Kitchen!.OrderCount);
        Assert.False(panel.WeekAgo!.HasOrders);
        Assert.Equal(0m, panel.WeekAgo.OrderValueUntilNow);
        Assert.Empty(panel.RecentOrders!);
        Assert.Empty(panel.BestSellers!);
        // Not read is not "none".
        Assert.Null(panel.Platforms);
        Assert.Null(panel.Printing);
    }

    private static List<(int Hour, int Count)> Filled(IReadOnlyList<int> hours) => hours.Select((count, hour) => (hour, count)).Where(h => h.count > 0).ToList();

    private Task<DashboardPanel> PanelAsync()
    {
        var factory = database.Instance("panel");
        var time = new StoppedClock();
        return new DashboardPanelService(
            factory, new OrderReportService(factory, time), new ProductReportService(factory),
            Unreadable<IPlatformConnectionService>(), Unreadable<IYemeksepetiOrderIntakeReader>(), Unreadable<ILiveScreenPrintStatusReader>(),
            Unreadable<IPrintBridgeDeviceManagementService>(), time, NullLogger<DashboardPanelService>.Instance).GetAsync(TenantId, Ct);
    }

    private static T Unreadable<T>() where T : class => DispatchProxy.Create<T, DashboardPanelWebTests.Unreadable>();

    private Order Order(OrderStatus status, DateTime placedAt, decimal total = 1m, DateTime? acceptedAt = null, DateTime? readyAt = null, bool isPreOrder = false)
    {
        var order = DashboardPanelSeed.Order(++_number, FoodPlatform.TrendyolYemek, placedAt, status, "Örnek Müşteri", total);
        order.AcceptedAt = acceptedAt;
        order.ReadyAt = readyAt;
        order.IsPreOrder = isPreOrder;
        return order;
    }

    private async Task SeedAsync(params Order[] orders)
    {
        await using var db = database.Open();
        await db.Orders.ExecuteDeleteAsync(Ct);
        db.Orders.AddRange(orders);
        await db.SaveChangesAsync(Ct);
    }

    private sealed class StoppedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(Now);
    }
}
