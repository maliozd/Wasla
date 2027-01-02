using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;
using Wasla.Application.Printing;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Platform;
using Wasla.Infrastructure.Printing;
using Wasla.Integrations.Platform.TrendyolGo;
using Wasla.UnitTests.Diagnostics;
using Wasla.UnitTests.Platform;
using Wasla.Web.Models.Orders;
using Wasla.Web.Ui;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// Money still to be collected (WAS-394): the screens and the receipt say it is taken at the door, a pickup order never does,
/// and the receipt has the line whatever its setting says. Yemeksepeti's side runs through the real receiver in
/// <c>YemeksepetiDirectReceiverTests</c>.
/// </summary>
public sealed class OrderPaymentToCollectTests
{
    private const OrderFulfillmentMode Own = OrderFulfillmentMode.RestaurantCourier, Platform = OrderFulfillmentMode.PlatformCourier, Pickup = OrderFulfillmentMode.CustomerPickup;

    /// <summary>The words, and whether the line is printed while the restaurant's setting is off.</summary>
    [Theory]
    [InlineData(PaymentMethod.CreditCard, PaymentStatus.Pending, Own, "Kapıda kredi/banka kartı", true)]
    [InlineData(PaymentMethod.CreditCard, PaymentStatus.Pending, Platform, "Kapıda kredi/banka kartı", true)]
    [InlineData(PaymentMethod.CreditCard, PaymentStatus.Pending, null, "Kapıda kredi/banka kartı", true)]
    [InlineData(PaymentMethod.CreditCard, PaymentStatus.Pending, Pickup, "Kredi/banka kartı", true)]
    [InlineData(PaymentMethod.CreditCard, PaymentStatus.Paid, Own, "Kredi Kartı", false)]
    [InlineData(PaymentMethod.CreditCard, PaymentStatus.Unknown, Own, "Kredi Kartı", false)]
    [InlineData(PaymentMethod.Cash, PaymentStatus.Pending, Own, "Kapıda nakit", true)]
    [InlineData(PaymentMethod.Cash, PaymentStatus.Pending, Pickup, "Nakit", true)]
    [InlineData(PaymentMethod.Cash, PaymentStatus.Paid, Own, "Nakit", false)]
    [InlineData(PaymentMethod.Cash, PaymentStatus.Unknown, Own, "Nakit", false)]
    [InlineData(PaymentMethod.Cash, PaymentStatus.Failed, Own, "Nakit", false)]
    [InlineData(PaymentMethod.OnlinePayment, PaymentStatus.Paid, Own, "Online Ödeme", false)]
    [InlineData(PaymentMethod.OnlinePayment, PaymentStatus.Pending, Own, "Online Ödeme", false)]
    [InlineData(PaymentMethod.OnlinePayment, PaymentStatus.Paid, Pickup, "Online Ödeme", false)]
    [InlineData(PaymentMethod.MealCard, PaymentStatus.Pending, Own, "Kapıda yemek kartı", true)]
    [InlineData(PaymentMethod.MealCard, PaymentStatus.Pending, Pickup, "Yemek kartı", true)]
    [InlineData(PaymentMethod.Unknown, PaymentStatus.Pending, Own, null, false)]
    [InlineData(PaymentMethod.Unknown, PaymentStatus.Unknown, Own, null, false)]
    public void TheScreenAndTheReceipt_SayWhereTheMoneyIsTaken(PaymentMethod method, PaymentStatus status, OrderFulfillmentMode? mode, string? words, bool alwaysPrinted)
    {
        var order = NewOrder(method, status, mode);

        Assert.Equal(words ?? "—", Label(order, "tr-TR"));
        Assert.Equal((words, alwaysPrinted), Receipt(order, setting: false));
        Assert.Equal((words, true), Receipt(order, setting: true));
    }

    [Theory]
    [InlineData(MealCardBrand.Multinet, MealCardForm.Card, Own, "Kapıda Multinet kartı")]
    [InlineData(MealCardBrand.Multinet, MealCardForm.Card, Pickup, "Multinet kartı")]
    [InlineData(MealCardBrand.IWallet, MealCardForm.Code, Pickup, "iWallet kodu")]
    [InlineData(MealCardBrand.Tokenflex, MealCardForm.Mobile, Pickup, "Tokenflex mobil")]
    [InlineData(MealCardBrand.Multinet, null, Pickup, "Multinet")]
    public void AMealCard_KeepsItsBrand_AndIsNotAtTheDoorOfAPickup(MealCardBrand brand, MealCardForm? form, OrderFulfillmentMode mode, string words)
    {
        var order = NewOrder(PaymentMethod.MealCard, PaymentStatus.Pending, mode, brand, form);

        Assert.Equal(words, Label(order, "tr-TR"));
        Assert.Equal((words, true), Receipt(order, setting: false));
        if (OrderUiHelper.PaymentWithLogo(View(order), new Texts("tr-TR")) is { } line)
            Assert.Equal(words, line.Before + MealCardNames.Get(brand) + line.After);
    }

    /// <summary>
    /// Every language says the same on the screen and on paper, and a payment that names no brand fits the 32 characters at
    /// which a Print Bridge from before WAS-354 cuts the line.
    /// </summary>
    [Theory]
    [InlineData("tr", "tr-TR", "Kapıda")]
    [InlineData("en", "en-US", "at the door")]
    [InlineData("ar", "ar-SA", "عند الباب")]
    [InlineData("ru", "ru-RU", "при получении")]
    public void EveryLanguage_SaysItOnTheScreenAndOnTheReceipt(string language, string culture, string door)
    {
        var room = ReceiptPreOrderBlock.ReceiptWidth - (ReceiptLabelLocalizer.GetLabel(language, ReceiptLabelLocalizer.Payment) + ": ").Length;
        foreach (var mode in new[] { Own, Pickup })
        {
            foreach (var method in new[] { PaymentMethod.Cash, PaymentMethod.CreditCard })
            {
                var order = NewOrder(method, PaymentStatus.Pending, mode);
                var (words, _) = Receipt(order, setting: false, language);
                Assert.Equal(Label(order, culture), words);
                Assert.Equal(mode == Own, words!.Contains(door, StringComparison.Ordinal));
                Assert.True(words.Length <= room, words);
            }

            foreach (var brand in Enum.GetValues<MealCardBrand>().Cast<MealCardBrand?>().Append(null))
            {
                foreach (var form in Enum.GetValues<MealCardForm>().Cast<MealCardForm?>().Append(null))
                {
                    var order = NewOrder(PaymentMethod.MealCard, PaymentStatus.Pending, mode, brand, brand is null ? null : form);
                    var (words, _) = Receipt(order, setting: false, language);
                    Assert.Equal(Label(order, culture), words);
                    Assert.Equal(mode == Own, words!.Contains(door, StringComparison.Ordinal));
                }
            }
        }
    }

    /// <summary>From a Trendyol Go package to the receipt: the restaurant's own courier, the platform's and a pickup.</summary>
    [Theory]
    [InlineData("""{ "paymentType": "PAY_WITH_ON_DELIVERY", "onDelivery": { "paymentType": "CARD" } }""", "STORE", false, "Kapıda kredi/banka kartı", true)]
    [InlineData("""{ "paymentType": "PAY_WITH_ON_DELIVERY", "onDelivery": { "paymentType": "CASH" } }""", "GO", false, "Kapıda nakit", true)]
    [InlineData("""{ "paymentType": "PAY_WITH_ON_DELIVERY", "onDelivery": { "paymentType": "CARD" } }""", "STORE", true, "Kredi/banka kartı", true)]
    [InlineData("""{ "paymentType": "PAY_WITH_ON_DELIVERY", "onDelivery": { "paymentType": "CASH" } }""", "STORE", true, "Nakit", true)]
    [InlineData("""{ "paymentType": "PAY_WITH_ON_DELIVERY", "onDelivery": { "paymentType": "MULTINET_CARD" } }""", "STORE", false, "Kapıda Multinet kartı", true)]
    [InlineData("""{ "paymentType": "PAY_WITH_CARD" }""", "STORE", false, "Online Ödeme", false)]
    [InlineData("""{ "paymentType": "SOMETHING_NEW" }""", "STORE", false, null, false)]
    public async Task ATrendyolGoOrder_SaysItOnTheReceipt(string payment, string deliveryType, bool pickup, string? words, bool alwaysPrinted)
    {
        var external = Assert.Single(await TrendyolGoClientFetch.PackagesAsync(
            new CollectingLogger<TrendyolGoFoodPlatformClient>(),
            $$"""
            {
              "id": "pkg-1", "orderNumber": "9876543210", "deliveryType": "{{deliveryType}}", "storePickupSelected": {{(pickup ? "true" : "false")}},
              "packageStatus": "Created", "totalPrice": 100, "customer": { "firstName": "Deneme", "lastName": "Musteri" }, "payment": {{payment}},
              "lines": [ { "name": "Deneme Menü", "unitSellingPrice": 100, "items": [ { "packageItemId": "1", "lineItemId": 1, "isCancelled": false } ] } ]
            }
            """));
        Assert.Equal(pickup, external.FulfillmentMode?.ToOrderFulfillmentMode() == Pickup);
        var order = NewOrder(
            external.PaymentMethod.ToPaymentMethod(), external.PaymentStatus.ToPaymentStatus(), external.FulfillmentMode?.ToOrderFulfillmentMode(),
            external.MealCard?.Brand.ToMealCardBrand(), external.MealCard?.Form?.ToMealCardForm());

        Assert.Equal((words, alwaysPrinted), Receipt(order, setting: false));
        Assert.Equal((words, true), Receipt(order, setting: true));
    }

    /// <summary>The two values every Print Bridge version reads: the text, and the switch of its payment line.</summary>
    private static (string? Words, bool Shown) Receipt(Order order, bool setting, string language = "tr")
    {
        using var payload = JsonDocument.Parse(ReceiptPayloadBuilder.Build(
            order, "Deneme", new ReceiptTemplateSettings { ShowPaymentMethod = setting, ReceiptLanguage = language }));
        return (
            payload.RootElement.TryGetProperty("paymentMethod", out var words) ? words.GetString() : null,
            payload.RootElement.GetProperty("template").GetProperty("showPaymentMethod").GetBoolean());
    }

    /// <summary>
    /// WAS-410: under the payment, what the customer will hand over and the change, in every language. A Print Bridge from
    /// before WAS-354 cuts the text at the paper's width; no half of an amount may stand there.
    /// </summary>
    [Theory]
    [InlineData("tr", "Müşterinin vereceği: ₺1.500,00", "Para üstü: ₺400,00")]
    [InlineData("en", "The customer gives: ₺1,500.00", "Change: ₺400.00")]
    [InlineData("ar", "المبلغ الذي سيدفعه: ₺1٬500٫00", "الباقي له: ₺400٫00")]
    [InlineData("ru", "Клиент заплатит: ₺1\u00A0500,00", "Сдача: ₺400,00")]
    public void TheReceipt_SaysTheCashAndTheChange(string language, string given, string change)
    {
        var room = ReceiptPreOrderBlock.ReceiptWidth - (ReceiptLabelLocalizer.GetLabel(language, ReceiptLabelLocalizer.Payment) + ": ").Length;
        foreach (var mode in new[] { Own, Pickup })
        {
            var order = NewOrder(PaymentMethod.Cash, PaymentStatus.Pending, mode);
            order.TotalAmount = 1100m;
            var (method, _) = Receipt(order, setting: false, language);
            order.CashGiven = 1500m;

            var (words, printed) = Receipt(order, setting: false, language);

            Assert.True(printed);
            Assert.Equal([method!, given, change], words!.Split('\n'));
            Assert.All(words.Split('\n'), line => Assert.True(line.Length <= ReceiptPreOrderBlock.ReceiptWidth, line));
            Assert.DoesNotContain(words[..room], char.IsDigit);
        }
    }

    /// <summary>Nothing is said about change when the order is paid, is not paid in cash, or costs more than the customer said, or what it costs is not known.</summary>
    [Fact]
    public void WithoutCashToCollect_OrAKnownChange_TheReceiptSaysOnlyTheMethod()
    {
        Order Cash(Action<Order> change)
        {
            var order = NewOrder(PaymentMethod.Cash, PaymentStatus.Pending, Own);
            order.CashGiven = 200m;
            change(order);
            return order;
        }

        Assert.Equal("Kapıda nakit\nMüşterinin vereceği: ₺200,00\nPara üstü: ₺100,00", Receipt(Cash(_ => { }), setting: false).Words);
        Assert.Equal("Kapıda nakit", Receipt(Cash(o => o.CashGiven = null), setting: false).Words);
        Assert.Equal("Kapıda nakit", Receipt(Cash(o => o.TotalAmount = 200.01m), setting: false).Words);
        Assert.Equal("Kapıda nakit", Receipt(Cash(o => o.ItemRemovalState = OrderItemRemovalState.AmountsUnknown), setting: false).Words);
        Assert.Equal("Nakit", Receipt(Cash(o => o.PaymentStatus = PaymentStatus.Paid), setting: false).Words);
        Assert.Equal("Kapıda kredi/banka kartı", Receipt(Cash(o => o.PaymentMethod = PaymentMethod.CreditCard), setting: false).Words);
    }

    private static string Label(Order order, string culture) => OrderUiHelper.PaymentMethodLabel(View(order), new Texts(culture));

    private static OrderDetailViewModel View(Order order) => new()
    {
        PaymentMethod = order.PaymentMethod,
        PaymentStatus = order.PaymentStatus,
        FulfillmentMode = order.FulfillmentMode,
        MealCardBrand = order.MealCardBrand,
        MealCardForm = order.MealCardForm
    };

    private static Order NewOrder(
        PaymentMethod method, PaymentStatus status, OrderFulfillmentMode? mode, MealCardBrand? brand = null, MealCardForm? form = null) => new()
    {
        Platform = FoodPlatform.TrendyolYemek,
        ExternalOrderId = "pkg-1",
        ExternalOrderCode = "9876543210",
        TotalAmount = 100m,
        PaymentMethod = method,
        PaymentStatus = status,
        FulfillmentMode = mode,
        MealCardBrand = brand,
        MealCardForm = form,
        Items = [new OrderItem { ProductName = "Deneme Menü", Quantity = 1, UnitPrice = 100m, TotalPrice = 100m }]
    };

    /// <summary>The Web resources of one language, as the screens read them.</summary>
    private sealed class Texts(string culture) : IStringLocalizer
    {
        public LocalizedString this[string name] => new(name, ReceiptPayloadCustomerTextTests.Resource(culture, name) ?? throw new InvalidOperationException($"{culture} has no {name}"));

        public LocalizedString this[string name, params object[] arguments] => new(name, string.Format(CultureInfo.InvariantCulture, this[name].Value, arguments));

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => throw new NotSupportedException();
    }
}
