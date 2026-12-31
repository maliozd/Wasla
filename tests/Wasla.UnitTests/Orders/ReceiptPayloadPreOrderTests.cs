using System.Globalization;
using System.Text.Json;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Printing;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Printing;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// The receipt payload carries a pre-order's mark and time, the door code and the discount and VAT rows, each only when the order has it:
/// the payload of any other order stays as it was, for every version of Print Bridge. Synthetic order data only.
/// </summary>
public sealed class ReceiptPayloadPreOrderTests
{
    private static readonly DateTime CourierPickup = new(2026, 12, 26, 20, 30, 0, DateTimeKind.Unspecified);

    /// <summary>Times read from the database have no kind; the payload must still say that they are UTC.</summary>
    [Theory]
    [InlineData(OrderFulfillmentMode.PlatformCourier, "2026-12-26T20:30:00Z", "CourierPickup")]
    [InlineData(OrderFulfillmentMode.RestaurantCourier, "2026-12-26T20:50:00Z", "Delivery")]
    [InlineData(OrderFulfillmentMode.CustomerPickup, "2026-12-26T20:15:00Z", "CustomerPickup")]
    public void APreOrder_CarriesItsTimeAsUtc_AndWhatHappensThen(OrderFulfillmentMode mode, string time, string kind)
    {
        var order = PreOrder(mode);

        var preOrder = Payload(order).GetProperty("preOrder");

        Assert.Equal(time, preOrder.GetProperty("requestedAtUtc").GetString());
        Assert.Equal(kind, preOrder.GetProperty("kind").GetString());
    }

    [Fact]
    public void APreOrderWithoutAStatedTime_IsStillMarked()
    {
        var order = Order();
        order.IsPreOrder = true;

        var preOrder = Payload(order).GetProperty("preOrder");

        Assert.Empty(preOrder.EnumerateObject());
    }

    /// <summary>WAS-332: who takes the order, for the receipt Print Bridge draws. An order that does not say has no such property.</summary>
    [Theory]
    [InlineData(OrderFulfillmentMode.PlatformCourier, "PlatformCourier")]
    [InlineData(OrderFulfillmentMode.RestaurantCourier, "RestaurantCourier")]
    [InlineData(OrderFulfillmentMode.CustomerPickup, "CustomerPickup")]
    [InlineData(null, null)]
    public void WhoTakesTheOrder_IsCarriedByItsName(OrderFulfillmentMode? mode, string? expected)
    {
        var order = Order();
        order.FulfillmentMode = mode;

        var payload = Payload(order);

        Assert.Equal(expected, payload.TryGetProperty("fulfillmentMode", out var sent) ? sent.GetString() : null);
        Assert.Equal(mode is not null, payload.TryGetProperty("fulfillmentMode", out _));
        Assert.True(payload.GetProperty("template").GetProperty("showWaslaLogo").GetBoolean());
    }

    /// <summary>The text size and weight go to Print Bridge as text, Normal until the restaurant chooses another.</summary>
    [Fact]
    public void TheTextSizeAndWeight_AreCarriedAsText()
    {
        (string?, string?) Sent(ReceiptTemplateSettings settings)
        {
            using var payload = JsonDocument.Parse(ReceiptPayloadBuilder.Build(Order(), null, settings));
            var template = payload.RootElement.GetProperty("template");
            return (template.GetProperty("textSize").GetString(), template.GetProperty("textWeight").GetString());
        }

        Assert.Equal(("normal", "normal"), Sent(new()));
        Assert.Equal(("large", "bold"), Sent(new() { ReceiptTextSize = ReceiptTextSizes.Large, ReceiptTextWeight = ReceiptTextWeights.Bold }));
    }

    /// <summary>A normal order states times too; only a pre-order's is a warning on the receipt.</summary>
    [Fact]
    public void AnOrderWithoutTheData_HasNoneOfTheProperties()
    {
        var order = PreOrder(OrderFulfillmentMode.PlatformCourier);
        order.IsPreOrder = false;
        order.CustomerDoorCode = "  ";

        var payload = Payload(order);

        Assert.DoesNotContain(payload.EnumerateObject(), p => p.Name is "preOrder" or "customerDoorCode" or "vatAmount" or "discountAmount" or "deliveryFee" or "deliveryFeeOutsideTotal");
    }

    [Fact]
    public void TheDoorCode_IsAPropertyOfItsOwn_AndNotPartOfTheAddress()
    {
        var order = Order();
        order.CustomerDoorCode = " 4512 ";

        var payload = Payload(order);

        Assert.Equal("4512", payload.GetProperty("customerDoorCode").GetString());
        Assert.Equal("Deneme Sokak 1", payload.GetProperty("deliveryAddress").GetString());
    }

    /// <summary>
    /// The same rule for the discount, sent as a positive amount beside the order's own total. Its setting is on for every
    /// restaurant until it is switched off, and the payload says so to Print Bridge.
    /// </summary>
    [Theory]
    [InlineData("335.00", null)]
    [InlineData("368.50", "33.5")]
    [InlineData("385.00", null)]
    public void TheDiscountRow_IsCarriedOnlyWhenItExplainsTheTotal(string total, string? vat)
    {
        var order = Order();
        order.DiscountAmount = 50m;
        order.VatAmount = 33.5m;
        order.TotalAmount = decimal.Parse(total, CultureInfo.InvariantCulture);

        var payload = Payload(order);

        Assert.Equal(total == "385.00" ? null : "50", payload.TryGetProperty("discountAmount", out var sent) ? sent.GetRawText() : null);
        Assert.Equal(vat, payload.TryGetProperty("vatAmount", out var sentVat) ? sentVat.GetRawText() : null);
        Assert.Equal((385m, order.TotalAmount), (payload.GetProperty("subtotal").GetDecimal(), payload.GetProperty("totalAmount").GetDecimal()));
        Assert.True(payload.GetProperty("template").GetProperty("showDiscount").GetBoolean());
    }

    /// <summary>
    /// A fee the total contains goes as <c>deliveryFee</c>, as before. One it does not contain goes under a name of its own
    /// (WAS-355), which an older Print Bridge skips: its lines keep adding up to the total.
    /// </summary>
    [Theory]
    [InlineData("400.99", "15.99", null)]
    [InlineData("385.00", null, "15.99")]
    [InlineData("390.00", "15.99", null)]
    public void TheDeliveryFee_IsCarriedApart_WhenTheTotalDoesNotContainIt(string total, string? inTotal, string? outside)
    {
        var order = Order();
        order.DeliveryFee = 15.99m;
        order.TotalAmount = decimal.Parse(total, CultureInfo.InvariantCulture);

        var payload = Payload(order);

        Assert.Equal(inTotal, payload.TryGetProperty("deliveryFee", out var fee) ? fee.GetRawText() : null);
        Assert.Equal(outside, payload.TryGetProperty("deliveryFeeOutsideTotal", out var apart) ? apart.GetRawText() : null);
    }

    /// <summary>The screens' rule (<c>OrderTotalRows</c>): the row only when it is what the lines lack to the total.</summary>
    [Theory]
    [InlineData("38.50", "423.50", "38.50")]
    [InlineData("38.50", "385.00", null)]
    [InlineData(null, "423.50", null)]
    public void TheVatRow_IsCarriedOnlyWhenItExplainsTheTotal(string? vat, string total, string? row)
    {
        var order = Order();
        order.VatAmount = vat is null ? null : decimal.Parse(vat, CultureInfo.InvariantCulture);
        order.TotalAmount = decimal.Parse(total, CultureInfo.InvariantCulture);

        var payload = Payload(order);

        Assert.Equal(row is not null, payload.TryGetProperty("vatAmount", out var sent));
        if (row is not null)
            Assert.Equal(decimal.Parse(row, CultureInfo.InvariantCulture), sent.GetDecimal());
    }

    /// <summary>The receipt names them as the order screens do, in every language; the pre-order mark in capitals.</summary>
    [Theory]
    [InlineData("tr", "tr-TR")]
    [InlineData("en", "en-US")]
    [InlineData("ar", "ar-SA")]
    [InlineData("ru", "ru-RU")]
    public void TheReceiptsLabels_AreTheOrderScreensWords(string language, string culture)
    {
        string Screen(string key) => ReceiptPayloadCustomerTextTests.Resource(culture, key)!;
        string Receipt(string key) => ReceiptLabelLocalizer.GetLabel(language, key);

        Assert.Equal(Screen("Orders.PreOrder.Badge").ToUpper(CultureInfo.GetCultureInfo(culture)), Receipt(ReceiptLabelLocalizer.PreOrder));
        Assert.Equal(Screen("Orders.RequestedTime.Delivery"), Receipt(ReceiptLabelLocalizer.RequestedDelivery));
        Assert.Equal(Screen("Orders.RequestedTime.CourierPickup"), Receipt(ReceiptLabelLocalizer.RequestedCourierPickup));
        Assert.Equal(Screen("Orders.RequestedTime.CustomerPickup"), Receipt(ReceiptLabelLocalizer.RequestedCustomerPickup));
        Assert.Equal(Screen("Orders.Details.DoorCode"), Receipt(ReceiptLabelLocalizer.DoorCode));
        Assert.Equal(Screen("Orders.Details.Vat"), Receipt(ReceiptLabelLocalizer.Vat));
        Assert.Equal(Screen("Orders.Details.Discount"), Receipt(ReceiptLabelLocalizer.Discount));
    }

    private static JsonElement Payload(Order order)
    {
        using var payload = JsonDocument.Parse(ReceiptPayloadBuilder.Build(order, "Deneme Restoran", new ReceiptTemplateSettings()));
        return payload.RootElement.Clone();
    }

    private static Order PreOrder(OrderFulfillmentMode mode)
    {
        var order = Order();
        order.IsPreOrder = true;
        order.FulfillmentMode = mode;
        order.CourierPickupAt = CourierPickup;
        order.ExpectedDeliveryAt = CourierPickup.AddMinutes(20);
        order.PickupAt = CourierPickup.AddMinutes(-15);
        return order;
    }

    private static Order Order() => new()
    {
        Platform = FoodPlatform.Yemeksepeti,
        ExternalOrderId = "token-1",
        ExternalOrderCode = "a1b2-c3d4",
        CustomerAddress = "Deneme Sokak 1",
        TotalAmount = 385m,
        ReceivedAt = new DateTime(2026, 12, 26, 13, 40, 0, DateTimeKind.Utc),
        Items = [new OrderItem { ProductName = "Deneme Menü", Quantity = 1, UnitPrice = 385m, TotalPrice = 385m }]
    };
}
