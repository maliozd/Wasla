using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The fictional orders of the approved Focus frames (Figma 3031:2008): a pre-order and a plain order in New, a long and a
/// Trendyol GO order in Preparing, a customer pickup in Ready, two orders on the way and fifteen delivered ones. No real
/// customer data. They replace the standard seed's orders, so the counts are those of the frames.
/// </summary>
internal static class LiveScreenFocusSeed
{
    public static readonly Guid PreOrderId = Guid.Parse("88000000-0000-4000-8000-000000000151");
    public static readonly Guid PlainNewId = Guid.Parse("88000000-0000-4000-8000-000000000150");
    public static readonly Guid LongId = Guid.Parse("88000000-0000-4000-8000-000000000149");
    public static readonly Guid PreparingId = Guid.Parse("88000000-0000-4000-8000-000000000148");
    public static readonly Guid OnTheWayId = Guid.Parse("88000000-0000-4000-8000-000000000147");
    public static readonly Guid OnTheWaySecondId = Guid.Parse("88000000-0000-4000-8000-000000000146");
    public static readonly Guid PickupId = Guid.Parse("88000000-0000-4000-8000-000000000145");

    public const int DeliveredCount = 15;

    public static Guid DeliveredId(int index) => Guid.Parse($"88000000-0000-4000-8000-0000000001{index:00}");

    public static void Add(TenantDbContext db, DateTime now)
    {
        db.PrintJobs.RemoveRange(db.PrintJobs);
        db.Orders.RemoveRange(db.Orders);
        db.SaveChanges();

        var preOrder = Order(PreOrderId, 151, FoodPlatform.Yemeksepeti, "a1b2-2652-x7k9", "417", OrderStatus.New, now.AddMinutes(-2), 396m,
            Item("Adana Kebap", 2, 280m, "Acısız"), Item("Mercimek Çorbası", 1, 80m));
        preOrder.IsPreOrder = true;
        preOrder.ExpectedDeliveryAt = now.AddMinutes(290);
        preOrder.CustomerNote = "Kapıda zil çalmayın, telefonla arayın.";
        preOrder.CustomerDoorCode = "1907#";
        preOrder.CustomerAddressDirections = "Arka giriş, B blok";
        preOrder.VatAmount = 36m;
        foreach (var item in preOrder.Items)
            item.UnavailabilityHandling = OrderItemUnavailabilityHandling.CallCustomerAndReplace;

        var longOrder = Order(LongId, 149, FoodPlatform.Yemeksepeti, "a1b2-2652-m3p5", "418", OrderStatus.Preparing, now.AddMinutes(-6), 1850.20m,
            Item("Izgara Köfte", 2, 560m, "Az pişmiş"), Item("Lahmacun", 2, 240m, "Bol limon", "Maydanoz ayrı"), Item("Karışık Izgara Tabağı", 1, 420m),
            Item("Közlenmiş Biber", 1, 90m), Item("Çoban Salata", 1, 130m, "Soğan (çıkarıldı)"), Item("Ayran", 3, 132m), Item("Fırın Sütlaç", 1, 110m));
        longOrder.CustomerName = "Deneme Müşteri";
        longOrder.CustomerAddress = "Örnek Mah. Deneme Cad. No: 12, Kadıköy / İstanbul";
        longOrder.CustomerNote = "Zile basmayın, telefonla arayın.";
        longOrder.CustomerAddressDirections = "Eczanenin üstü, 2. kat";
        longOrder.VatAmount = 168.20m;

        var preparing = Order(PreparingId, 148, FoodPlatform.TrendyolYemek, "11900000482", "1E1", OrderStatus.Preparing, now.AddMinutes(-8), 336.40m,
            Item("Tavuk Dürüm", 2, 190m, "Acılı", "Lavaş", "Cheddar", "Soğan (çıkarıldı)"), Item("Künefe", 1, 82.50m), Item("Ayran", 1, 44m));
        preparing.Items[0].Options[2].Price = 10m;
        preparing.CustomerName = "Selin Okur";
        preparing.CustomerPhone = "0850 000 00 00";
        preparing.CustomerCallCode = "900000557";
        preparing.CustomerAddress = "Kontrat Sokak 1, Moda, Kadıköy / İstanbul";
        preparing.CustomerNote = "Ekstra ketçap ve peçete lütfen.";
        preparing.CustomerAddressDirections = "Arka kapı, 3. kat";
        preparing.DeliveryFee = 19.90m;

        var pickup = Order(PickupId, 145, FoodPlatform.TrendyolYemek, "11900000397", "1B7", OrderStatus.ReadyForPickup, now.AddMinutes(-38), 214m,
            Item("Tavuk Dürüm", 2, 170m, "Acısız"), Item("Ayran", 1, 44m));
        pickup.FulfillmentMode = OrderFulfillmentMode.CustomerPickup;
        pickup.PickupCode = "Q-7314";
        pickup.PickupAt = now.AddMinutes(5);
        pickup.CustomerName = "Kurgu Müşteri";
        pickup.CustomerPhone = "0850 000 00 00";
        pickup.CustomerAddress = string.Empty;

        // On its way with the platform's courier: no address, and its receipt still waits for the printer.
        var platformCourier = Order(OnTheWaySecondId, 146, FoodPlatform.TrendyolYemek, "11900000401", "1C2", OrderStatus.OnTheWay, now.AddMinutes(-30), 430m, Item("Tavuk Kanat", 1, 430m));
        platformCourier.CustomerAddress = string.Empty;

        db.Orders.AddRange(
            preOrder,
            Order(PlainNewId, 150, FoodPlatform.TrendyolYemek, "11900000490", "1F4", OrderStatus.New, now.AddMinutes(-4), 389m,
                Item("Lahmacun", 3, 360m), Item("Şalgam", 1, 29m)),
            longOrder,
            preparing,
            pickup,
            Order(OnTheWayId, 147, FoodPlatform.Yemeksepeti, "a1b2-2652-q8r2", "416", OrderStatus.OnTheWay, now.AddMinutes(-19), 290m, Item("Mercimek Çorbası", 2, 290m)),
            platformCourier);
        for (var i = 0; i < DeliveredCount; i++)
        {
            // Delivered a minute ago, so the tests also hold right after midnight; the order times run back in time.
            var delivered = Order(DeliveredId(i), 144 - i, i % 2 == 0 ? FoodPlatform.Yemeksepeti : FoodPlatform.TrendyolYemek, $"{11900000300 + i}", $"2A{i}", OrderStatus.Delivered,
                now.AddMinutes(-45 - i), 240m, Item("Lahmacun", 2, 240m));
            delivered.DeliveredAt = now.AddMinutes(-1);
            db.Orders.Add(delivered);
        }

        db.PrintJobs.AddRange(
            Printed(LongId, now.AddMinutes(-5)),
            Printed(PreparingId, now.AddMinutes(-7)),
            Printed(PickupId, now.AddMinutes(-37)),
            new PrintJob { OrderId = OnTheWaySecondId, Type = PrintJobType.Receipt, Status = PrintJobStatus.Pending, PayloadJson = "{}", CreatedAt = now, UpdatedAt = now, StatusVersion = 1 });
    }

    public static Order Order(Guid id, int number, FoodPlatform platform, string code, string shortCode, OrderStatus status, DateTime orderedAt, decimal total,
        params OrderItem[] items) => new()
    {
        Id = id,
        Platform = platform,
        ExternalOrderId = code,
        ExternalOrderCode = code,
        ShortOrderCode = shortCode,
        WaslaOrderNumber = number,
        WaslaOrderNumberSequence = 0,
        IdempotencyKey = $"{platform}:{code}",
        StoreId = TenantVisualWebHost.StoreIdOf(platform),
        SupplierId = TenantVisualWebHost.SupplierIdOf(platform),
        InternalStatus = status,
        PlatformStatus = status.ToString(),
        CustomerName = "Örnek Müşteri",
        CustomerPhone = "+90 500 000 00 00",
        CustomerAddress = "Örnek Mah. Örnek Sok. No: 1, Kadıköy / İstanbul",
        TotalAmount = total,
        PaymentMethod = PaymentMethod.OnlinePayment,
        PaymentStatus = PaymentStatus.Paid,
        CreatedAtPlatform = orderedAt,
        ReceivedAt = orderedAt,
        AcceptedAt = status is OrderStatus.New ? null : orderedAt.AddMinutes(1),
        RawPayloadJson = "{}",
        Items = items.Select((item, index) => { item.Sequence = index; return item; }).ToList()
    };

    public static OrderItem Item(string name, int quantity, decimal total, params string[] options) => new()
    {
        ProductName = name,
        Quantity = quantity,
        UnitPrice = total / quantity,
        TotalPrice = total,
        Options = options.Select((o, index) => new OrderItemOption { Name = o, Price = 0m, Sequence = index }).ToList()
    };

    private static PrintJob Printed(Guid orderId, DateTime printedAt) => new()
    {
        OrderId = orderId,
        Type = PrintJobType.Receipt,
        Status = PrintJobStatus.Printed,
        PayloadJson = "{}",
        AttemptCount = 1,
        CreatedAt = printedAt,
        UpdatedAt = printedAt,
        PrintedAt = printedAt,
        StatusVersion = 3
    };
}
