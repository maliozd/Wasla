using System.Globalization;
using Wasla.Application.Abstractions.Printing;

namespace Wasla.Application.Printing;

/// <summary>
/// Receipt field labels for printed receipts and preview. Independent from web UI culture.
/// </summary>
public static class ReceiptLabelLocalizer
{
    public const string Order = "order";
    /// <summary>The platform's own codes for the order, below the restaurant's number (WAS-358).</summary>
    public const string PlatformCodes = "platformCodes";
    public const string Received = "received";
    /// <summary>Marks an order for a later time (<see cref="ReceiptPreOrderBlock"/>), in capitals.</summary>
    public const string PreOrder = "preOrder";
    /// <summary>What happens at a pre-order's time: the customer expects the delivery, or one of the two pickups.</summary>
    public const string RequestedDelivery = "requestedDelivery";
    public const string RequestedCourierPickup = "requestedCourierPickup";
    public const string RequestedCustomerPickup = "requestedCustomerPickup";
    /// <summary>Marks a receipt that replaces one with other products (WAS-375), in capitals.</summary>
    public const string ChangedOrder = "changedOrder";
    public const string ChangedAt = "changedAt";
    /// <summary>Above the products that were taken out of the order, in capitals.</summary>
    public const string TakenOut = "takenOut";
    public const string Customer = "customer";
    public const string Phone = "phone";
    /// <summary>The number to dial when <see cref="CallCode"/> has to be entered after it (the image receipt, WAS-332).</summary>
    public const string Call = "call";
    /// <summary>The code to enter after dialling the phone, right under it; the order screens' word for it.</summary>
    public const string CallCode = "callCode";
    public const string Address = "address";
    /// <summary>The code to type or the name to ring at the customer's door, under the address.</summary>
    public const string DoorCode = "doorCode";
    /// <summary>The directions to the delivery address, under it.</summary>
    public const string AddressDirections = "addressDirections";
    /// <summary>The same text's label when the customer wrote it as a note for the courier (<see cref="Orders.AddressDirectionsWording"/>).</summary>
    public const string CourierNote = "courierNote";
    /// <summary>The customer's note for the whole order, above the products; <see cref="Note"/> is one product's.</summary>
    public const string OrderNote = "orderNote";
    public const string Line = "line";
    public const string Note = "note";
    public const string Subtotal = "subtotal";
    public const string Delivery = "delivery";
    /// <summary>A delivery fee the total does not contain, below the total (WAS-355).</summary>
    public const string DeliveryOutsideTotal = "deliveryOutsideTotal";
    public const string Discount = "discount";
    public const string Vat = "vat";
    public const string Total = "total";
    public const string Payment = "payment";
    /// <summary>In front of the platform whose courier takes the order (the image receipt, WAS-332).</summary>
    public const string Courier = "courier";
    /// <summary>The customer collects the order; the order screens' word for it.</summary>
    public const string Pickup = "pickup";

    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Labels =
        new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
        {
            [ReceiptLanguageCodes.Turkish] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [Order] = "Sipariş",
                [PlatformCodes] = "Platform",
                [Received] = "Alınma",
                [PreOrder] = "ÖN SİPARİŞ",
                [RequestedDelivery] = "Beklenen teslimat",
                [RequestedCourierPickup] = "Kuryenin alacağı saat",
                [RequestedCustomerPickup] = "Müşterinin alacağı saat",
                [ChangedOrder] = "DEĞİŞEN SİPARİŞ",
                [ChangedAt] = "Değişti",
                [TakenOut] = "SİPARİŞTEN ÇIKARILDI",
                [Customer] = "Müşteri",
                [Phone] = "Telefon",
                [Call] = "Arama",
                [CallCode] = "Kod",
                [Address] = "Adres",
                [DoorCode] = "Kapı kodu / zil",
                [AddressDirections] = "Adres tarifi",
                [CourierNote] = "Kuryeye not",
                [OrderNote] = "Sipariş notu",
                [Line] = "Satır",
                [Note] = "Not",
                [Subtotal] = "Ara Toplam",
                [Delivery] = "Teslimat",
                [DeliveryOutsideTotal] = "Teslimat (toplam dışı)",
                [Discount] = "İndirim",
                [Vat] = "KDV",
                [Total] = "TOPLAM",
                [Payment] = "Ödeme",
                [Courier] = "Kurye",
                [Pickup] = "Gel Al"
            },
            [ReceiptLanguageCodes.English] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [Order] = "Order",
                [PlatformCodes] = "Platform",
                [Received] = "Received",
                [PreOrder] = "PRE-ORDER",
                [RequestedDelivery] = "Expected delivery",
                [RequestedCourierPickup] = "Courier pickup",
                [RequestedCustomerPickup] = "Customer pickup",
                [ChangedOrder] = "CHANGED ORDER",
                [ChangedAt] = "Changed",
                [TakenOut] = "TAKEN OUT OF THE ORDER",
                [Customer] = "Customer",
                [Phone] = "Phone",
                [Call] = "Call",
                [CallCode] = "Code",
                [Address] = "Address",
                [DoorCode] = "Door code / bell",
                [AddressDirections] = "Address directions",
                [CourierNote] = "Note for the courier",
                [OrderNote] = "Order note",
                [Line] = "Line",
                [Note] = "Note",
                [Subtotal] = "Subtotal",
                [Delivery] = "Delivery",
                [DeliveryOutsideTotal] = "Delivery (not in total)",
                [Discount] = "Discount",
                [Vat] = "VAT",
                [Total] = "TOTAL",
                [Payment] = "Payment",
                [Courier] = "Courier",
                [Pickup] = "Pickup"
            },
            [ReceiptLanguageCodes.Arabic] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [Order] = "الطلب",
                [PlatformCodes] = "المنصة",
                [Received] = "وقت الاستلام",
                [PreOrder] = "طلب مسبق",
                [RequestedDelivery] = "التسليم المتوقع",
                [RequestedCourierPickup] = "موعد استلام المندوب",
                [RequestedCustomerPickup] = "موعد استلام العميل",
                [ChangedOrder] = "طلب معدّل",
                [ChangedAt] = "تم التعديل",
                [TakenOut] = "أُزيل من الطلب",
                [Customer] = "العميل",
                [Phone] = "الهاتف",
                [Call] = "الهاتف",
                [CallCode] = "الرمز",
                [Address] = "العنوان",
                [DoorCode] = "رمز الباب / الجرس",
                [AddressDirections] = "إرشادات العنوان",
                [CourierNote] = "ملاحظة للمندوب",
                [OrderNote] = "ملاحظة الطلب",
                [Line] = "السطر",
                [Note] = "ملاحظة",
                [Subtotal] = "المجموع الفرعي",
                [Delivery] = "رسوم التوصيل",
                [DeliveryOutsideTotal] = "التوصيل (خارج الإجمالي)",
                [Discount] = "الخصم",
                [Vat] = "ضريبة القيمة المضافة",
                [Total] = "الإجمالي",
                [Payment] = "الدفع",
                [Courier] = "المندوب",
                [Pickup] = "استلام ذاتي"
            },
            [ReceiptLanguageCodes.Russian] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [Order] = "Заказ",
                [PlatformCodes] = "Платформа",
                [Received] = "Получен",
                [PreOrder] = "ПРЕДЗАКАЗ",
                [RequestedDelivery] = "Ожидаемая доставка",
                [RequestedCourierPickup] = "Курьер заберёт",
                [RequestedCustomerPickup] = "Клиент заберёт",
                [ChangedOrder] = "ЗАКАЗ ИЗМЕНЁН",
                [ChangedAt] = "Изменён",
                [TakenOut] = "УБРАНО ИЗ ЗАКАЗА",
                [Customer] = "Клиент",
                [Phone] = "Телефон",
                [Call] = "Звонок",
                [CallCode] = "Код",
                [Address] = "Адрес",
                [DoorCode] = "Домофон / звонок",
                [AddressDirections] = "Указания к адресу",
                [CourierNote] = "Комментарий для курьера",
                [OrderNote] = "Примечание к заказу",
                [Line] = "Строка",
                [Note] = "Примечание",
                [Subtotal] = "Промежуточный итог",
                [Delivery] = "Доставка",
                [DeliveryOutsideTotal] = "Доставка (вне итога)",
                [Discount] = "Скидка",
                [Vat] = "НДС",
                [Total] = "ИТОГО",
                [Payment] = "Оплата",
                [Courier] = "Курьер",
                [Pickup] = "Самовывоз"
            }
        };

    private static readonly IReadOnlyDictionary<string, string> DefaultFooters =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ReceiptLanguageCodes.Turkish] = "Bizi tercih ettiğiniz için teşekkür ederiz.",
            [ReceiptLanguageCodes.English] = "Thank you for your order.",
            [ReceiptLanguageCodes.Arabic] = "شكراً لطلبكم.",
            [ReceiptLanguageCodes.Russian] = "Спасибо за ваш заказ."
        };

    public static string GetLabel(string language, string key)
    {
        var lang = ReceiptLanguageCodes.Normalize(language);
        if (Labels.TryGetValue(lang, out var map) && map.TryGetValue(key, out var value))
            return value;
        return Labels[ReceiptLanguageCodes.Turkish][key];
    }

    public static string GetDefaultFooter(string? language) =>
        DefaultFooters.TryGetValue(ReceiptLanguageCodes.Normalize(language), out var footer)
            ? footer
            : DefaultFooters[ReceiptLanguageCodes.Turkish];

    public static bool IsKnownDefaultFooter(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        var normalized = text.Trim();
        return DefaultFooters.Values.Any(v => string.Equals(v, normalized, StringComparison.Ordinal));
    }

    /// <summary>Receipt culture with the Gregorian calendar, so printed order times match provider records.</summary>
    public static CultureInfo GetCulture(string? language) =>
        GregorianCulture.For(ReceiptLanguageCodes.Normalize(language) switch
        {
            ReceiptLanguageCodes.English => CultureInfo.GetCultureInfo("en-US"),
            ReceiptLanguageCodes.Arabic => CultureInfo.GetCultureInfo("ar-SA"),
            ReceiptLanguageCodes.Russian => CultureInfo.GetCultureInfo("ru-RU"),
            _ => CultureInfo.GetCultureInfo("tr-TR")
        });

    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> GetAllLabels() => Labels;

    public static IReadOnlyDictionary<string, string> GetDefaultFooters() => DefaultFooters;
}
