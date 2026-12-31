using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Integrations.Platform.Refunds;
using Wasla.UnitTests.Web;

namespace Wasla.UnitTests.Refunds;

/// <summary>One order for each state of a refund request, for the pages (WAS-379). Every name, number and text is invented.</summary>
internal static class OrderRefundScreenSeed
{
    public const int Waiting = 138, TimeIsUp = 131, UnderReview = 127, Accepted = 124, Rejected = 119, Partly = 116, SentAgain = 112, NotDecided = 108, Unnamed = 104;

    public static Guid Order(int number) => Guid.Parse($"79000000-0000-4000-8000-{number:D12}");

    public static void Fill(TenantDbContext db, DateTime now)
    {
        db.PrintJobs.RemoveRange(db.PrintJobs);
        db.Orders.RemoveRange(db.Orders);
        foreach (var connection in db.PlatformConnections)
        {
            connection.LastSuccessfulSync = now;
            connection.ConsecutiveFailures = 0;
            connection.CircuitOpenUntil = null;
        }
        db.SaveChanges();

        db.Orders.AddRange(
            Active(153, OrderStatus.New, now.AddMinutes(-3), "Lahmacun", 3, 360m),
            Active(151, OrderStatus.Preparing, now.AddMinutes(-9), "Izgara Köfte", 2, 560m),
            Active(149, OrderStatus.ReadyForPickup, now.AddMinutes(-19), "Tavuk Dürüm", 1, 175m));

        Add(Waiting, now.AddMinutes(-18), OrderRefundSettlement.Money, 155m,
            Item("Künefe", 120m, OrderRefundItemState.WaitingForRestaurant, 4005, "Künefe ve ayranın biri paketten çıkmadı.", photo: true, id: "piece-1"),
            Item("Ayran", 35m, OrderRefundItemState.WaitingForRestaurant, 4005, "Künefe ve ayranın biri paketten çıkmadı.", id: "piece-2"));
        Add(TimeIsUp, now.AddHours(-5), OrderRefundSettlement.Money, 120m, Item("Künefe", 120m, OrderRefundItemState.WaitingForRestaurant, 4020, "Tatlı soğuk geldi."));
        Add(UnderReview, now.AddHours(-3), OrderRefundSettlement.Money, 35m, Item("Ayran", 35m, OrderRefundItemState.UnderReview, 4005));
        Add(Accepted, now.AddHours(-6), OrderRefundSettlement.Money, 120m, Item("Künefe", 120m, OrderRefundItemState.Accepted, 4003, "Kutusu ezilmiş.", paidByRestaurant: true, completedAt: now.AddHours(-5)));
        Add(Rejected, now.AddHours(-9), OrderRefundSettlement.Money, 35m, Item("Ayran", 35m, OrderRefundItemState.Rejected, 4006, completedAt: now.AddHours(-2)));
        Add(Partly, now.AddHours(-10), OrderRefundSettlement.Money, 155m,
            Item("Künefe", 120m, OrderRefundItemState.Accepted, 4003, "Kutusu ezilmiş.", paidByRestaurant: true, completedAt: now.AddHours(-3)),
            Item("Ayran", 35m, OrderRefundItemState.Rejected, 4005, completedAt: now.AddHours(-3)));
        Add(SentAgain, now.AddHours(-2), OrderRefundSettlement.ProductSentAgain, null, Item("Künefe", null, OrderRefundItemState.UnderReview, 4003));
        Add(NotDecided, now.AddHours(-3), OrderRefundSettlement.Unknown, null, Item("Künefe", null, OrderRefundItemState.Unknown, 9999, reasonText: "Platformun kendi nedeni"));
        Add(Unnamed, now.AddHours(-7), OrderRefundSettlement.Money, 40m, Item(null, 40m, OrderRefundItemState.Accepted, null, paidByRestaurant: false, completedAt: now.AddHours(-6)));

        // Their notices belong to the tests that ask for them.
        void Add(int number, DateTime openedAt, OrderRefundSettlement settlement, decimal? amount, params OrderRefundItem[] items)
        {
            var order = LiveScreenFocusSeed.Order(Order(number), number, FoodPlatform.TrendyolYemek, $"12345678{number}", "4D1", OrderStatus.Delivered, openedAt.AddMinutes(-50), 190m,
                LiveScreenFocusSeed.Item("Künefe", 1, 120m), LiveScreenFocusSeed.Item("Ayran", 2, 70m));
            order.DeliveredAt = openedAt.AddMinutes(-10);
            db.Orders.Add(order);
            db.OrderRefundRequests.Add(new OrderRefundRequest
            {
                Id = Order(1000 + number), Platform = FoodPlatform.TrendyolYemek, ExternalRequestId = "request-" + number, OrderId = order.Id, OrderNumber = order.ExternalOrderCode,
                OpenedAt = openedAt, CreatedAt = openedAt.AddMinutes(2), TotalAmount = amount, Settlement = settlement, Items = [.. items]
            });
        }

        static Order Active(int number, OrderStatus status, DateTime at, string product, int quantity, decimal amount) =>
            LiveScreenFocusSeed.Order(Order(number), number, FoodPlatform.TrendyolYemek, $"12345678{number}", "1F4", status, at, amount, LiveScreenFocusSeed.Item(product, quantity, amount));
    }

    /// <summary>The platform's side of the waiting request, for a test that answers it.</summary>
    public static PlatformRefundRequest OnThePlatform(DateTime now) => new("request-" + Waiting,
    [
        new("piece-1", PlatformRefundItemState.WaitingForRestaurant) { PlatformState = "WaitingInAction", Amount = 120m, ReasonCode = 4005 },
        new("piece-2", PlatformRefundItemState.WaitingForRestaurant) { PlatformState = "WaitingInAction", Amount = 35m, ReasonCode = 4005 }
    ])
    {
        OrderNumber = $"12345678{Waiting}", OpenedAtUtc = now.AddMinutes(-18), TotalAmount = 155m, Settlement = PlatformRefundSettlement.Money
    };

    /// <summary>A waiting request whose order Wasla does not have.</summary>
    public static async Task AddWithoutOrderAsync(TenantDbContext db, DateTime openedAt, CancellationToken ct)
    {
        db.OrderRefundRequests.Add(new OrderRefundRequest
        {
            Id = Order(1999), Platform = FoodPlatform.TrendyolYemek, ExternalRequestId = "request-alone", OrderNumber = "98765432109", OpenedAt = openedAt, CreatedAt = openedAt,
            TotalAmount = 85m, Settlement = OrderRefundSettlement.Money, Items = [Item(null, 85m, OrderRefundItemState.WaitingForRestaurant, 4005)]
        });
        await db.SaveChangesAsync(ct);
    }

    private static OrderRefundItem Item(
        string? product, decimal? amount, OrderRefundItemState state, int? reason, string? note = null, bool photo = false, string? reasonText = null,
        bool? paidByRestaurant = null, DateTime? completedAt = null, string? id = null) => new()
    {
        ExternalItemId = id ?? Guid.NewGuid().ToString("N"), ProductName = product, Amount = amount, State = state, ReasonCode = reason, ReasonText = reasonText, CustomerNote = note,
        CustomerPhotosJson = photo ? """["https://photos.example.invalid/1.jpeg"]""" : null, PaidByRestaurant = paidByRestaurant, CompletedAt = completedAt
    };
}
