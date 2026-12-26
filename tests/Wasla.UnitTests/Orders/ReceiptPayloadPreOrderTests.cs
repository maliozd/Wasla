using System.Globalization;
using System.Text.Json;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Printing;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Printing;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// The receipt payload carries a pre-order's mark and time, the door code and the VAT row, each only when the order has it:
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

    /// <summary>A normal order states times too; only a pre-order's is a warning on the receipt.</summary>
    [Fact]
    public void AnOrderWithoutTheData_HasNoneOfTheProperties()
    {
        var order = PreOrder(OrderFulfillmentMode.PlatformCourier);
        order.IsPreOrder = false;
        order.CustomerDoorCode = "  ";

        var payload = Payload(order);

        Assert.DoesNotContain(payload.EnumerateObject(), p => p.Name is "preOrder" or "customerDoorCode" or "vatAmount");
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

    /// <summary>The screens' rule (<c>OrderVat.Row</c>): the row only when it is what the lines lack to the total.</summary>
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
