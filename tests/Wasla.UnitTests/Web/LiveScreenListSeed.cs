using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The 15 orders of the approved drawing of the Live Screen's List ("Tabela", 2026-12-31): 3 New, 7 Preparing, 3 Ready and 2
/// on the way, plus one delivered a minute ago, which the List does not show. Fictional people and addresses.
/// </summary>
internal static class LiveScreenListSeed
{
    public static Guid Id(int number) => Guid.Parse($"88200000-0000-4000-8000-{number:D12}");

    /// <summary>The orders as the List shows them, from top to bottom.</summary>
    public static readonly int[] TopToBottom = [243, 244, 245, 235, 238, 239, 240, 241, 242, 232, 234, 236, 237, 231, 233];

    public const int Delivered = 230;

    public static void Add(TenantDbContext db, DateTime now)
    {
        db.PrintJobs.RemoveRange(db.PrintJobs);
        db.Orders.RemoveRange(db.Orders);
        db.SaveChanges();

        // Half a minute into its minute, so that no minute passes while a test looks.
        Order Make(int number, FoodPlatform platform, OrderStatus status, int minutes, params OrderItem[] items)
        {
            var code = platform == FoodPlatform.Yemeksepeti ? $"d3n3-2653-{number}k" : $"119{number:D8}";
            var order = LiveScreenFocusSeed.Order(Id(number), number, platform, code, $"2A{number}", status, now.AddMinutes(-minutes).AddSeconds(-20), 100m * number, items);
            order.ChangeVersion = 1;
            db.Orders.Add(order);
            return order;
        }

        static OrderItem Item(string name, int quantity = 1, params string[] options) => LiveScreenFocusSeed.Item(name, quantity, 100m * quantity, options);
        const FoodPlatform ys = FoodPlatform.Yemeksepeti;
        const FoodPlatform tgo = FoodPlatform.TrendyolYemek;

        Make(245, ys, OrderStatus.New, 1, Item("Mercimek Çorbası"), Item("Kıymalı Pide"));
        Make(244, tgo, OrderStatus.New, 4, Item("Lahmacun", 3), Item("Şalgam")).CustomerNote = "Kapıda zil çalmayın, telefonla arayın.";
        Make(243, ys, OrderStatus.New, 8, Item("Adana Kebap", 2, "Acısız"), Item("Ayran"));

        Make(242, tgo, OrderStatus.Preparing, 7, Item("Izgara Köfte"), Item("Çoban Salata"));
        Make(241, ys, OrderStatus.Preparing, 12, Item("Urfa Kebap", 2), Item("Ayran", 2));
        Make(240, ys, OrderStatus.Preparing, 15, Item("Karışık Izgara Tabağı"), Item("Mercimek Çorbası", 2), Item("Çoban Salata"), Item("Ayran", 3), Item("Fırın Sütlaç")).CustomerNote = "Ekstra peçete lütfen.";
        Make(239, tgo, OrderStatus.Preparing, 19, Item("Beyti Sarma"), Item("Künefe"));
        Make(238, tgo, OrderStatus.Preparing, 24, Item("Tavuk Dürüm", 2, "Acılı", "Soğan (çıkarıldı)"), Item("Künefe"), Item("Ayran"));
        Make(235, ys, OrderStatus.Preparing, 32, Item("Et Çökertme"), Item("Patates Kızartması"), Item("Ayran", 2), Item("Künefe"));
        var preOrder = Make(232, ys, OrderStatus.Preparing, 41, Item("Kuşbaşılı Pide", 4), Item("Mevsim Salata"));
        preOrder.IsPreOrder = true;
        preOrder.ExpectedDeliveryAt = now.AddMinutes(80);

        Make(237, ys, OrderStatus.ReadyForPickup, 25, Item("İskender"), Item("Yayık Ayranı")).FulfillmentMode = OrderFulfillmentMode.RestaurantCourier;
        Make(236, tgo, OrderStatus.ReadyForPickup, 28, Item("Közlenmiş Patlıcanlı Ali Nazik Kebabı"), Item("Fıstıklı Katmer"), Item("Şalgam"));
        Make(234, ys, OrderStatus.ReadyForPickup, 34, Item("Tavuk Şiş", 2), Item("Pilav")).FulfillmentMode = OrderFulfillmentMode.RestaurantCourier;

        Make(233, tgo, OrderStatus.OnTheWay, 44, Item("Tavuk Kanat"), Item("Ayran", 2));
        Make(231, ys, OrderStatus.OnTheWay, 52, Item("Mercimek Çorbası", 2), Item("Kaşarlı Pide")).FulfillmentMode = OrderFulfillmentMode.RestaurantCourier;
        Make(Delivered, tgo, OrderStatus.Delivered, 60, Item("Lahmacun")).DeliveredAt = now.AddMinutes(-1);
    }

    /// <summary>The words a line can say besides its products: courier, receipt, pickup, a pre-order for another day, a long number.</summary>
    public static void SayEverything(TenantDbContext db, DateTime now)
    {
        var orders = db.Orders.ToDictionary(o => o.Id);
        Order Of(int number) => orders[Id(number)];
        void Courier(int number, OrderCourierArrivalState state)
        {
            Of(number).FulfillmentMode = OrderFulfillmentMode.PlatformCourier;
            Of(number).CourierArrivalState = state;
        }

        Courier(238, OrderCourierArrivalState.AtRestaurant);
        Of(238).CustomerNote = "Kapıda zil çalmayın.";
        Courier(240, OrderCourierArrivalState.Waiting);
        Courier(241, OrderCourierArrivalState.NotAssigned);
        (Of(242).WaslaOrderNumber, Of(242).WaslaOrderNumberSequence) = (null, null);
        Of(236).FulfillmentMode = OrderFulfillmentMode.CustomerPickup;
        Of(236).PickupAt = now.AddMinutes(25);
        foreach (var number in new[] { 232, 245 })
        {
            Of(number).IsPreOrder = true;
            // Another day, whatever the hour of the run.
            Of(number).ExpectedDeliveryAt = Of(number).PickupAt = now.AddHours(26);
        }

        Of(245).FulfillmentMode = OrderFulfillmentMode.CustomerPickup;
        db.PrintJobs.Add(new PrintJob
        {
            OrderId = Id(239), Type = PrintJobType.Receipt, Status = PrintJobStatus.Failed, PayloadJson = "{}", AttemptCount = 1,
            CreatedAt = now.AddMinutes(-4), UpdatedAt = now.AddMinutes(-3), StatusVersion = 3
        });
    }
}
