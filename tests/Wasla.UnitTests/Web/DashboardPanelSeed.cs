using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.UnitTests.Web;

/// <summary>What the restaurant of the Panel's drawing looks like when its page opens.</summary>
public enum PanelScene
{
    /// <summary>A busy evening: two orders to approve, two receipts not printed.</summary>
    Working,

    /// <summary>The same day with nothing to do.</summary>
    Calm,

    /// <summary>The printer computer was last seen eleven minutes ago.</summary>
    PrinterGone,

    /// <summary>
    /// Not drawn: long content. Amounts in millions, long product and customer names, orders of the day before, one without
    /// the restaurant's own number, one without the platform's time, one with a refund request, and a cancelled one.
    /// </summary>
    Long,

    /// <summary>A new business without a platform.</summary>
    New,

    /// <summary>A new business with Trendyol Go connected and no printer.</summary>
    NewWithPlatform
}

/// <summary>
/// The evening of the owner's drawing (Wednesday 30 December 2026, 19:42 in Türkiye) in <see cref="TenantVisualWebHost"/>:
/// 64 orders of the day, 87 of the Wednesday before (57 of them until 19:42), with fake names. The clock stands still, so
/// every figure of the page is known.
/// </summary>
internal static class DashboardPanelSeed
{
    public static readonly DateTime Now = new(2026, 12, 30, 16, 42, 0, DateTimeKind.Utc);

    public const string PrinterName = "KASA-PC";

    // Local hours from 10:00.
    private static readonly int[] TodayPerHour = [2, 4, 10, 12, 6, 3, 2, 5, 9, 11];
    private static readonly int[] WeekAgoPerHour = [1, 5, 9, 10, 7, 2, 3, 4, 8, 12, 11, 8, 5, 2];

    private static readonly (string Name, decimal Total, int MinutesAgo)[] Latest =
    [
        ("Burak D.", 412.50m, 4), ("Elif K.", 286.00m, 6), ("Mert A.", 534.00m, 7), ("Zeynep T.", 198.50m, 9),
        ("Can Y.", 745.00m, 11), ("Selin Ö.", 322.00m, 13), ("Deniz P.", 410.00m, 18)
    ];

    public static async Task<TenantVisualWebHost> StartAsync(PanelScene scene, Action<TenantDbContext>? change = null, Action<IServiceCollection>? configureServices = null)
    {
        var host = await TenantVisualWebHost.StartAsync(
            seed: (db, _) =>
            {
                Seed(db, scene);
                change?.Invoke(db);
            },
            configureServices: services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new StoppedClock());
                configureServices?.Invoke(services);
            });

        await using var scope = host.Services.CreateAsyncScope();
        var central = scope.ServiceProvider.GetRequiredService<CentralDbContext>();
        if (scene is PanelScene.New or PanelScene.NewWithPlatform)
        {
            await central.PrintBridgeDevices.ExecuteDeleteAsync();
        }
        else
        {
            var seen = scene == PanelScene.PrinterGone ? Now.AddMinutes(-11) : Now.AddSeconds(-20);
            await central.PrintBridgeDevices.Where(d => d.Name == "Front desk").ExecuteDeleteAsync();
            await central.PrintBridgeDevices.ExecuteUpdateAsync(set => set.SetProperty(d => d.Name, PrinterName).SetProperty(d => d.LastSeenAt, seen));
        }

        return host;
    }

    private static void Seed(TenantDbContext db, PanelScene scene)
    {
        db.PrintJobs.RemoveRange(db.PrintJobs);
        db.Orders.RemoveRange(db.Orders);
        db.PlatformConnections.RemoveRange(db.PlatformConnections);
        db.PlatformBranchStatusPeriods.RemoveRange(db.PlatformBranchStatusPeriods);
        var isNew = scene is PanelScene.New or PanelScene.NewWithPlatform;
        if (isNew)
            db.TenantOperationalSettings.Single().SetupGuidanceCompletedAtUtc = null;
        if (scene == PanelScene.New)
            return;

        var trendyol = Connect(FoodPlatform.TrendyolYemek);
        db.PlatformConnections.Add(trendyol);
        db.PlatformBranchStatusPeriods.Add(new PlatformBranchStatusPeriod
        {
            ConnectionId = trendyol.Id, Platform = trendyol.Platform, StoreId = trendyol.StoreId, Status = PlatformTargetStatus.Open,
            StartedAt = Now.AddHours(-9), Until = Now.AddMinutes(-3), IsCurrent = true
        });
        if (isNew)
            return;

        db.PlatformConnections.Add(Connect(FoodPlatform.Yemeksepeti));
        if (scene == PanelScene.Long)
        {
            SeedLong(db);
            return;
        }

        var orders = Orders(scene == PanelScene.Calm);
        db.Orders.AddRange(orders);
        if (scene != PanelScene.Calm)
        {
            foreach (var order in orders.Where(o => o.InternalStatus == OrderStatus.Preparing).Take(2))
            {
                db.PrintJobs.Add(new PrintJob
                {
                    OrderId = order.Id, Type = PrintJobType.Receipt, Status = PrintJobStatus.Pending, PayloadJson = "{}",
                    CreatedAt = Now.AddMinutes(-5), UpdatedAt = Now.AddMinutes(-5)
                });
            }
        }
    }

    private static void SeedLong(TenantDbContext db)
    {
        const string name = "Abdurrahman Gazi Mustafa Kemalettin Büyükkaraosmanoğlu";
        var numbered = Order(1, FoodPlatform.TrendyolYemek, Now.AddMinutes(-4), OrderStatus.New, name, 412_500.50m);
        numbered.WaslaOrderNumber = 128_064;
        numbered.WaslaOrderNumberSequence = 0;
        numbered.ShortOrderCode = "4D1";
        numbered.ExternalOrderCode = "10847362951";
        var received = Order(2, FoodPlatform.Yemeksepeti, Now.AddMinutes(-9), OrderStatus.New, name, 98_286.00m);
        received.CreatedAtPlatform = null;
        var refunded = Order(3, FoodPlatform.TrendyolYemek, Now.AddHours(-3), OrderStatus.Delivered, name, 745_000.00m);
        refunded.Items = [Item("Fıstıklı ve Kaymaklı Özel Antep Katmeri (İki Kişilik, Dondurmalı)", 1_240), Item("Ayran", 980)];
        var failed = Order(4, FoodPlatform.Yemeksepeti, Now.AddHours(-4), OrderStatus.Cancelled, name, 1_286_000.00m);
        failed.WaslaOrderNumber = 128_061;
        failed.WaslaOrderNumberSequence = 0;
        db.Orders.AddRange(numbered, received, refunded, failed,
            Order(5, FoodPlatform.TrendyolYemek, Now.AddDays(-1), OrderStatus.ReadyForPickup, name, 322.00m),
            Order(6, FoodPlatform.Yemeksepeti, Now.AddDays(-1).AddHours(-1), OrderStatus.OnTheWay, name, 410.00m),
            Order(7, FoodPlatform.Yemeksepeti, Now.AddDays(-7), OrderStatus.Delivered, name, 1_990_000.00m));
        db.OrderRefundRequests.Add(new OrderRefundRequest
        {
            Id = Guid.NewGuid(), Platform = FoodPlatform.TrendyolYemek, ExternalRequestId = "panel-request", OrderId = refunded.Id, OrderNumber = refunded.ExternalOrderCode,
            OpenedAt = Now.AddMinutes(-18), CreatedAt = Now.AddMinutes(-18), TotalAmount = 120m, Settlement = OrderRefundSettlement.Money,
            Items = [new OrderRefundItem { State = OrderRefundItemState.WaitingForRestaurant, Amount = 120m }]
        });

        static OrderItem Item(string product, int quantity) => new() { ProductName = product, Quantity = quantity, UnitPrice = 1m, TotalPrice = quantity };
    }

    private static PlatformConnection Connect(FoodPlatform platform) => new()
    {
        Id = Guid.NewGuid(), Platform = platform, StoreId = TenantVisualWebHost.StoreIdOf(platform)!, SupplierId = TenantVisualWebHost.SupplierIdOf(platform),
        EncryptedApiKey = "fake-key", EncryptedApiSecret = "fake-secret", IsActive = true, LastSyncAttempt = Now.AddSeconds(-30), LastSuccessfulSync = Now.AddSeconds(-30)
    };

    /// <summary>The day's 64 orders, newest last, then those of the Wednesday before.</summary>
    private static List<Order> Orders(bool calm)
    {
        var day = Now.Date.AddHours(-3);
        var times = TodayPerHour.SelectMany((count, i) => Enumerable.Range(0, count).Select(n => day.AddHours(10 + i).AddMinutes((i == 9 ? 12 : 50) * n / count))).ToList();
        for (var i = 0; i < Latest.Length; i++)
            times[^(i + 1)] = Now.AddMinutes(-Latest[i].MinutesAgo);

        // From the newest: two to approve, six in preparation, three ready, one on the way, four cancelled; the rest delivered.
        OrderStatus Status(int fromNewest) => (calm, fromNewest) switch
        {
            (true, < 3) => OrderStatus.Preparing,
            (true, < 5) => OrderStatus.OnTheWay,
            (true, _) => fromNewest is >= 20 and < 24 ? OrderStatus.Cancelled : OrderStatus.Delivered,
            (_, < 2) => OrderStatus.New,
            (_, < 6 or 7 or 8) => OrderStatus.Preparing,
            (_, 6 or 9 or 10) => OrderStatus.ReadyForPickup,
            (_, 11) => OrderStatus.OnTheWay,
            _ => fromNewest is >= 20 and < 24 ? OrderStatus.Cancelled : OrderStatus.Delivered
        };

        var orders = new List<Order>();
        for (var i = 0; i < times.Count; i++)
        {
            var fromNewest = times.Count - 1 - i;
            // The drawing's logos: Trendyol Go for 64, 62, 60 and 59.
            var platform = fromNewest < Latest.Length ? (fromNewest is 0 or 2 or 4 or 5 ? FoodPlatform.TrendyolYemek : FoodPlatform.Yemeksepeti)
                : fromNewest < 32 + Latest.Length ? FoodPlatform.TrendyolYemek : FoodPlatform.Yemeksepeti;
            var order = Order(i + 1, platform, times[i], Status(fromNewest), fromNewest < Latest.Length ? Latest[fromNewest].Name : "Örnek Müşteri",
                fromNewest < Latest.Length ? Latest[fromNewest].Total : 400m);
            order.WaslaOrderNumber = i + 1;
            order.WaslaOrderNumberSequence = 20261230;
            orders.Add(order);
        }

        // The oldest waits of the drawing, and the exact amounts of each platform.
        Oldest(orders, OrderStatus.Preparing, calm ? 8 : 19, (o, at) => o.AcceptedAt = at);
        Oldest(orders, OrderStatus.ReadyForPickup, 5, (o, at) => o.ReadyAt = at);
        Balance(orders, FoodPlatform.TrendyolYemek, 15_104.00m);
        Balance(orders, FoodPlatform.Yemeksepeti, 11_648.00m);
        var sold = orders.Where(o => o.InternalStatus == OrderStatus.Delivered).ToList();
        foreach (var (product, quantity, at) in new[] { ("Tavuk Döner Dürüm", 38, 0), ("Adana Dürüm", 24, 1), ("Mercimek Çorbası", 19, 2), ("Ayran", 17, 3), ("Künefe", 9, 4) })
            sold[at].Items.Add(new OrderItem { ProductName = product, Quantity = quantity, UnitPrice = 10m, TotalPrice = 10m * quantity });

        var weekAgo = day.AddDays(-7);
        var before = new List<Order>();
        for (var hour = 0; hour < WeekAgoPerHour.Length; hour++)
        {
            for (var n = 0; n < WeekAgoPerHour[hour]; n++)
            {
                // Of the twelve in the hour of the drawing eight came until 19:42.
                var minute = hour == 9 ? (n < 8 ? n * 5 : 43 + n) : n * 4;
                before.Add(Order(1000 + (hour * 20) + n, FoodPlatform.Yemeksepeti, weekAgo.AddHours(10 + hour).AddMinutes(minute), OrderStatus.Delivered, "Örnek Müşteri", 400m));
            }
        }
        var until = before.Where(o => o.CreatedAtPlatform <= Now.AddDays(-7)).ToList();
        until[0].TotalAmount += 23_880.00m - until.Sum(o => o.TotalAmount);
        return [.. orders, .. before];
    }

    private static void Oldest(List<Order> orders, OrderStatus status, int minutes, Action<Order, DateTime> set)
    {
        var stage = orders.Where(o => o.InternalStatus == status).ToList();
        for (var i = 0; i < stage.Count; i++)
            set(stage[i], Now.AddMinutes(-Math.Max(1, minutes - i)));
    }

    private static void Balance(List<Order> orders, FoodPlatform platform, decimal total)
    {
        var own = orders.Where(o => o.Platform == platform).ToList();
        own.First(o => o.InternalStatus == OrderStatus.Delivered).TotalAmount += total - own.Sum(o => o.TotalAmount);
    }

    public static Order Order(int number, FoodPlatform platform, DateTime placedAt, OrderStatus status, string customer, decimal total) => new()
    {
        Id = Guid.NewGuid(),
        Platform = platform,
        ExternalOrderId = $"panel-{number}",
        ExternalOrderCode = platform == FoodPlatform.TrendyolYemek ? $"1000{number:000000}" : $"2652-{number:x4}",
        ShortOrderCode = platform == FoodPlatform.TrendyolYemek ? $"{number:X3}" : null,
        IdempotencyKey = $"panel:{number}",
        StoreId = TenantVisualWebHost.StoreIdOf(platform),
        SupplierId = TenantVisualWebHost.SupplierIdOf(platform),
        InternalStatus = status,
        PlatformStatus = status.ToString(),
        CustomerName = customer,
        TotalAmount = total,
        PaymentMethod = PaymentMethod.OnlinePayment,
        PaymentStatus = PaymentStatus.Paid,
        CreatedAtPlatform = placedAt,
        ReceivedAt = placedAt,
        AcceptedAt = status is OrderStatus.New or OrderStatus.Cancelled ? null : placedAt.AddMinutes(1),
        ReadyAt = status is OrderStatus.ReadyForPickup or OrderStatus.OnTheWay ? placedAt.AddMinutes(9) : null,
        DeliveredAt = status == OrderStatus.Delivered ? placedAt.AddMinutes(30) : null,
        CancelledAt = status == OrderStatus.Cancelled ? placedAt.AddMinutes(4) : null,
        RawPayloadJson = "{}",
        CreatedAt = placedAt,
        UpdatedAt = placedAt
    };

    private sealed class StoppedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(Now);
    }
}
