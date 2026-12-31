using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.UnitTests.Deliveries;

/// <summary>One evening of an invented restaurant with three couriers, for the assignment page (WAS-384). Fictional data only.</summary>
internal static class DeliveryPageSeed
{
    public static readonly Guid Emre = Id(1), Kaan = Id(2), Merve = Id(3);
    public static readonly Guid Cash = Id(149), Online = Id(151), Refused = Id(150), Preparing = Id(152), PreparingLater = Id(153);
    public static readonly Guid WithKaan = Id(147), OnTheWay = Id(145), CameBack = Id(141), Unanswered = Id(144);
    public static readonly Guid CameBackDelivery = Id(1041), WithKaanDelivery = Id(1047), OnTheWayDelivery = Id(1045);

    private static Guid Id(int number) => Guid.Parse($"60000000-0000-4000-8000-{number:D12}");

    /// <summary>Replaces the orders that are there. Without <paramref name="busy"/>: two ready orders, two in preparation and couriers with nothing.</summary>
    public static void Fill(TenantDbContext db, DateTime nowUtc, bool busy = true, bool couriers = true)
    {
        db.Orders.RemoveRange(db.Orders.ToList());
        db.SaveChanges();
        var stores = db.PlatformConnections.ToDictionary(c => c.Platform, c => (c.StoreId, c.SupplierId));

        if (couriers)
        {
            db.Couriers.AddRange(
                new Courier { Id = Emre, Name = "Emre Yıldız" },
                new Courier { Id = Kaan, Name = "Kaan Demir" },
                new Courier { Id = Merve, Name = "Merve Aksoy" });
        }

        db.Orders.AddRange(
            Order(Cash, 149, FoodPlatform.Yemeksepeti, OrderStatus.ReadyForPickup, nowUtc.AddMinutes(-14), "Çınar Sokağı", "14", "Caferağa", PaymentMethod.Cash),
            Order(Online, 151, FoodPlatform.TrendyolYemek, OrderStatus.ReadyForPickup, nowUtc.AddMinutes(-11), "Moda Cad. No:52 K:1 D:2, Caferağa", payment: PaymentMethod.OnlinePayment),
            Order(Preparing, 152, FoodPlatform.Yemeksepeti, OrderStatus.Preparing, nowUtc.AddMinutes(-6), "Şair Nefi Sokağı", "7", "Osmanağa", PaymentMethod.CreditCard),
            Order(PreparingLater, 153, FoodPlatform.Yemeksepeti, OrderStatus.Preparing, nowUtc.AddMinutes(-2), "Bademaltı Sokağı", "23", "Osmanağa", PaymentMethod.OnlinePayment),
            // Never on this page: a platform's courier, a pickup, and an order nobody has accepted yet.
            Order(Id(901), 901, FoodPlatform.TrendyolYemek, OrderStatus.ReadyForPickup, nowUtc.AddMinutes(-5), "Platform Sokağı 1", mode: OrderFulfillmentMode.PlatformCourier),
            Order(Id(902), 902, FoodPlatform.Yemeksepeti, OrderStatus.ReadyForPickup, nowUtc.AddMinutes(-5), "", mode: OrderFulfillmentMode.CustomerPickup),
            Order(Id(903), 903, FoodPlatform.TrendyolYemek, OrderStatus.New, nowUtc.AddMinutes(-1), "Yeni Sokak 2"));
        Save();
        if (!busy)
            return;

        db.Orders.AddRange(
            Order(Refused, 150, FoodPlatform.Yemeksepeti, OrderStatus.ReadyForPickup, nowUtc.AddMinutes(-12), "Rasimpaşa Sokağı", "3", "Rasimpaşa", PaymentMethod.Cash),
            Order(WithKaan, 147, FoodPlatform.Yemeksepeti, OrderStatus.ReadyForPickup, nowUtc.AddMinutes(-18), "Nüzhet Efendi Sokağı", "19", "Osmanağa"),
            Order(Id(140), 140, FoodPlatform.Yemeksepeti, OrderStatus.Delivered, nowUtc.AddMinutes(-52), "Karakol Sokağı", "5", "Caferağa"),
            Order(OnTheWay, 145, FoodPlatform.Yemeksepeti, OrderStatus.OnTheWay, nowUtc.AddMinutes(-31), "Sakız Sokağı", "31", "Caferağa"),
            Order(Id(146), 146, FoodPlatform.Yemeksepeti, OrderStatus.OnTheWay, nowUtc.AddMinutes(-28), "Moda Caddesi", "8", "Caferağa"),
            Order(CameBack, 141, FoodPlatform.TrendyolYemek, OrderStatus.OnTheWay, nowUtc.AddMinutes(-62), "Rıhtım Caddesi 9, Osmanağa"),
            Order(Unanswered, 144, FoodPlatform.TrendyolYemek, OrderStatus.ReadyForPickup, nowUtc.AddMinutes(-24), "Halitağa Caddesi 40, Osmanağa", callTarget: OrderStatus.OnTheWay));
        var trip = new DeliveryTrip { Id = Id(3001), CourierId = Merve, StartedAt = nowUtc.AddMinutes(-20) };
        var second = new DeliveryTrip { Id = Id(3002), CourierId = Emre, StartedAt = nowUtc.AddMinutes(-7) };
        db.DeliveryTrips.AddRange(trip, second);
        Save();

        Give(db, Id(1050), Refused, Kaan, DeliveryStatus.Refused, nowUtc.AddMinutes(-9), refusal: DeliveryRefusalReason.VehicleProblem);
        Give(db, WithKaanDelivery, WithKaan, Kaan, DeliveryStatus.Assigned, nowUtc.AddMinutes(-4));
        Give(db, Id(1040), Id(140), Merve, DeliveryStatus.Delivered, nowUtc.AddMinutes(-25), trip.Id);
        Give(db, OnTheWayDelivery, OnTheWay, Merve, DeliveryStatus.OnTheWay, nowUtc.AddMinutes(-24), trip.Id);
        Give(db, Id(1046), Id(146), Merve, DeliveryStatus.OnTheWay, nowUtc.AddMinutes(-23), trip.Id);
        Give(db, CameBackDelivery, CameBack, Merve, DeliveryStatus.Undelivered, nowUtc.AddMinutes(-50));
        Give(db, Id(1044), Unanswered, Emre, DeliveryStatus.OnTheWay, nowUtc.AddMinutes(-12), second.Id);

        // The orders belong to the stores the business has connected, or their steps would be refused.
        void Save()
        {
            foreach (var order in db.Orders.Local)
                (order.StoreId, order.SupplierId) = stores.GetValueOrDefault(order.Platform, ("store-kurye", null));
            db.SaveChanges();
        }
    }

    private static Order Order(
        Guid id, int number, FoodPlatform platform, OrderStatus status, DateTime atUtc, string address, string? houseNumber = null, string? area = null,
        PaymentMethod payment = PaymentMethod.OnlinePayment, OrderFulfillmentMode mode = OrderFulfillmentMode.RestaurantCourier, OrderStatus? callTarget = null) => new()
    {
        Id = id,
        WaslaOrderNumber = number,
        WaslaOrderNumberSequence = 1,
        Platform = platform,
        FulfillmentMode = mode,
        ExternalOrderId = $"kurye-{number}",
        ExternalOrderCode = $"9000{number}",
        IdempotencyKey = $"{platform}:kurye-{number}",
        StoreId = "store-kurye",
        InternalStatus = status,
        PlatformStatus = "synthetic",
        ProviderCallTarget = callTarget,
        ProviderCallStartedAt = callTarget is null ? null : atUtc,
        CustomerName = "Kurgu Müşteri",
        CustomerPhone = "0850 000 00 00",
        CustomerCallCode = platform == FoodPlatform.TrendyolYemek ? "4821" : null,
        CustomerAddress = houseNumber is null ? address : $"{address} {houseNumber}, {area}, Kat 2, Daire 5",
        CustomerAddressStreet = houseNumber is null ? null : address,
        CustomerAddressHouseNumber = houseNumber,
        CustomerAddressArea = area,
        PaymentMethod = payment,
        PaymentStatus = payment == PaymentMethod.OnlinePayment ? PaymentStatus.Paid : PaymentStatus.Pending,
        TotalAmount = 310m,
        CreatedAtPlatform = atUtc,
        ReceivedAt = atUtc,
        AcceptedAt = status == OrderStatus.New ? null : atUtc.AddMinutes(1),
        DeliveredAt = status == OrderStatus.Delivered ? atUtc.AddMinutes(40) : null,
        RawPayloadJson = "{}",
        ChangeVersion = 1,
        Items = [new OrderItem { ProductName = "Tavuk Pilav", Quantity = 2, UnitPrice = 155m, TotalPrice = 310m }]
    };

    private static void Give(
        TenantDbContext db, Guid id, Guid orderId, Guid courierId, DeliveryStatus status, DateTime atUtc, Guid? tripId = null, DeliveryRefusalReason? refusal = null)
    {
        var left = status is DeliveryStatus.OnTheWay or DeliveryStatus.Delivered or DeliveryStatus.Undelivered;
        db.Deliveries.Add(new Delivery
        {
            Id = id,
            OrderId = orderId,
            CourierId = courierId,
            TripId = tripId,
            Attempt = 1,
            Status = status,
            AssignedAt = atUtc,
            DepartedAt = left ? atUtc.AddMinutes(5) : null,
            DeliveredAt = status == DeliveryStatus.Delivered ? atUtc.AddMinutes(12) : null,
            Recipient = status == DeliveryStatus.Delivered ? DeliveryRecipient.LeftAtDoor : null,
            UndeliveredAt = status == DeliveryStatus.Undelivered ? atUtc.AddMinutes(20) : null,
            UndeliveredReason = status == DeliveryStatus.Undelivered ? UndeliveredReason.CustomerUnreachable : null,
            RefusalReason = refusal
        });
        db.SaveChanges();
        Event(DeliveryEventKind.Assigned, 0);
        if (left)
            Event(DeliveryEventKind.Departed, 5);
        if (status == DeliveryStatus.Undelivered)
            Event(DeliveryEventKind.Undelivered, 20);
        if (status == DeliveryStatus.Delivered)
            Event(DeliveryEventKind.Delivered, 12);
        if (refusal is not null)
            Event(DeliveryEventKind.Refused, 1);

        void Event(DeliveryEventKind kind, int minutes)
        {
            db.DeliveryEvents.Add(new DeliveryEvent
            {
                DeliveryId = id,
                Kind = kind,
                ActorKind = kind == DeliveryEventKind.Assigned ? DeliveryActorKind.Restaurant : DeliveryActorKind.Courier,
                OccurredAt = atUtc.AddMinutes(minutes)
            });
            db.SaveChanges();
        }
    }
}
