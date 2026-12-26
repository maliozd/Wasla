using System.Text.Json.Nodes;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The optional order fields of the Yemeksepeti dispatch (pluginOrder.yaml): the pre-order flag, the planned times, the
/// short code, the door code, the VAT and what to do when an item is not available. Each one present, missing and
/// malformed: a value that cannot be read is absent and never refuses the order. Every value is synthetic.
/// </summary>
public sealed class YemeksepetiOrderFieldsMapperTests
{
    [Fact]
    public void EveryField_IsRead()
    {
        var order = Map(Body());

        Assert.True(order.IsPreOrder);
        Assert.Equal(new DateTime(2026, 12, 27, 16, 30, 0, DateTimeKind.Utc), order.ExpectedDeliveryAtUtc);
        Assert.Equal(DateTimeKind.Utc, order.ExpectedDeliveryAtUtc!.Value.Kind);
        Assert.Equal(new DateTime(2026, 12, 27, 16, 0, 0, DateTimeKind.Utc), order.CourierPickupAtUtc);
        Assert.Equal("417", order.ShortOrderCode);
        Assert.Equal("A 1907#", order.CustomerDoorCode);
        Assert.Equal(36.36m, order.VatAmount);
        Assert.Equal(396.36m, order.Total);
        Assert.Equal(
            [ProviderItemUnavailabilityHandling.Remove, ProviderItemUnavailabilityHandling.ReduceQuantity,
                ProviderItemUnavailabilityHandling.CallCustomerAndReplace, ProviderItemUnavailabilityHandling.CancelOrder],
            order.Items.Select(i => i.UnavailabilityHandling!.Value));
        // The door code has no label of its own and stays out of the address.
        Assert.DoesNotContain("1907", order.CustomerAddress, StringComparison.Ordinal);
    }

    [Fact]
    public void ABodyWithoutTheFields_IsReadAsBefore()
    {
        var body = Body();
        body.Remove("preOrder");
        body.Remove("shortCode");
        body["delivery"]!.AsObject().Remove("expectedDeliveryTime");
        body["delivery"]!.AsObject().Remove("riderPickupTime");
        body["delivery"]!["address"]!.AsObject().Remove("intercom");
        body["price"]!.AsObject().Remove("vatTotal");
        foreach (var product in body["products"]!.AsArray())
            product!.AsObject().Remove("itemUnavailabilityHandling");

        AssertNoFields(Map(body));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("[{\"a\":1}]")]
    // An unpaired surrogate: valid JSON, but not a text .NET can read.
    [InlineData("\"\\ud800\"")]
    public void AnUnusableValue_IsAbsent_AndNeverRefusesTheOrder(string value)
    {
        // Put in as text: a JsonNode cannot write an unpaired surrogate.
        const string placeholder = "raw-value";
        var body = Body();
        body["preOrder"] = placeholder;
        body["shortCode"] = placeholder;
        body["delivery"]!["expectedDeliveryTime"] = placeholder;
        body["delivery"]!["riderPickupTime"] = placeholder;
        body["delivery"]!["address"]!["intercom"] = placeholder;
        body["price"]!["vatTotal"] = placeholder;
        foreach (var product in body["products"]!.AsArray())
            product!["itemUnavailabilityHandling"] = placeholder;

        AssertNoFields(Map(body.ToJsonString().Replace($"\"{placeholder}\"", value, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("\"true\"", null)]
    [InlineData("1", null)]
    public void PreOrder_IsOnlyABoolean(string value, bool? expected)
    {
        var body = Body();
        body["preOrder"] = JsonNode.Parse(value);

        Assert.Equal(expected, Map(body).IsPreOrder);
    }

    [Theory]
    [InlineData("2026-12-27T19:30:00+03:00", "2026-12-27T16:30:00Z")]
    [InlineData("2026-12-27T16:30:00", "2026-12-27T16:30:00Z")]
    [InlineData("0001-01-01T00:00:00Z", null)]
    [InlineData("9999-12-31T23:59:59Z", null)]
    [InlineData("1970-01-01T00:00:00Z", null)]
    [InlineData("in an hour", null)]
    public void PlannedTimes_AreUtc_AndAPlaceholderIsAbsent(string value, string? expected)
    {
        var body = Body();
        body["delivery"]!["expectedDeliveryTime"] = value;
        body["delivery"]!["riderPickupTime"] = value;

        var order = Map(body);

        var time = expected is null ? (DateTime?)null : DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime;
        Assert.Equal(time, order.ExpectedDeliveryAtUtc);
        Assert.Equal(time, order.CourierPickupAtUtc);
    }

    [Fact]
    public void Codes_AreTrimmed_AndAbsentWhenTooLong_NeverCut()
    {
        var body = Body();
        body["shortCode"] = " 417 ";
        body["delivery"]!["address"]!["intercom"] = " Zil 3 ";
        var trimmed = Map(body);
        Assert.Equal(("417", "Zil 3"), (trimmed.ShortOrderCode, trimmed.CustomerDoorCode));

        body["shortCode"] = 417;
        body["delivery"]!["address"]!["intercom"] = 1907;
        var numbers = Map(body);
        Assert.Equal(("417", "1907"), (numbers.ShortOrderCode, numbers.CustomerDoorCode));

        body["shortCode"] = new string('1', ExternalOrderDto.ShortOrderCodeMaxLength);
        body["delivery"]!["address"]!["intercom"] = new string('2', ExternalOrderDto.CustomerDoorCodeMaxLength);
        var longest = Map(body);
        Assert.Equal((ExternalOrderDto.ShortOrderCodeMaxLength, ExternalOrderDto.CustomerDoorCodeMaxLength), (longest.ShortOrderCode!.Length, longest.CustomerDoorCode!.Length));

        body["shortCode"] = new string('1', ExternalOrderDto.ShortOrderCodeMaxLength + 1);
        body["delivery"]!["address"]!["intercom"] = new string('2', ExternalOrderDto.CustomerDoorCodeMaxLength + 1);
        var tooLong = Map(body);
        Assert.Null(tooLong.ShortOrderCode);
        Assert.Null(tooLong.CustomerDoorCode);
    }

    [Theory]
    [InlineData("\"36.36\"", 36.36)]
    [InlineData("36.36", 36.36)]
    [InlineData("\"0.00\"", 0.0)]
    [InlineData("\"-5.00\"", null)]
    [InlineData("\"99999999999999999999\"", null)]
    [InlineData("1e400", null)]
    [InlineData("\"yok\"", null)]
    public void Vat_IsAPlausibleAmount_OrAbsent(string value, double? expected)
    {
        var body = Body();
        body["price"]!["vatTotal"] = JsonNode.Parse(value);

        var order = Map(body);

        Assert.Equal((decimal?)expected, order.VatAmount);
        Assert.Equal(396.36m, order.Total);
    }

    [Theory]
    [InlineData("\" remove \"", ProviderItemUnavailabilityHandling.Remove)]
    [InlineData("\"Call_Customer_And_Replace\"", ProviderItemUnavailabilityHandling.CallCustomerAndReplace)]
    [InlineData("\"REPLACE_WITH_SIMILAR\"", null)]
    [InlineData("1", null)]
    public void ItemUnavailability_KnownValuesOnly(string value, ProviderItemUnavailabilityHandling? expected)
    {
        var body = Body();
        body["products"]![0]!["itemUnavailabilityHandling"] = JsonNode.Parse(value);

        var order = Map(body);

        Assert.Equal(expected, order.Items.First().UnavailabilityHandling);
        Assert.Equal(4, order.Items.Count);
    }

    [Fact]
    public void AnOrderWithoutADeliveryOrAnAddress_IsStillRead()
    {
        var noAddress = Body();
        noAddress["delivery"]!["address"] = null;
        Assert.Null(Map(noAddress).CustomerDoorCode);
        Assert.NotNull(Map(noAddress).ExpectedDeliveryAtUtc);

        var noDelivery = Body();
        noDelivery["delivery"] = null;
        var order = Map(noDelivery);
        Assert.Null(order.CustomerDoorCode);
        Assert.Null(order.ExpectedDeliveryAtUtc);
        Assert.Null(order.CourierPickupAtUtc);
        Assert.True(order.IsPreOrder);
    }

    private static void AssertNoFields(ExternalOrderDto order)
    {
        Assert.Null(order.IsPreOrder);
        Assert.Null(order.ExpectedDeliveryAtUtc);
        Assert.Null(order.CourierPickupAtUtc);
        Assert.Null(order.ShortOrderCode);
        Assert.Null(order.CustomerDoorCode);
        Assert.Null(order.VatAmount);
        Assert.All(order.Items, item => Assert.Null(item.UnavailabilityHandling));
        Assert.Equal(4, order.Items.Count);
        Assert.Equal("ys-code-1", order.ExternalOrderCode);
        Assert.Equal(396.36m, order.Total);
        Assert.Equal("Örnek Cd. 5 / Örnek Mah., Örnekköy", order.CustomerAddress);
    }

    private static ExternalOrderDto Map(JsonObject body) => Map(body.ToJsonString());

    private static ExternalOrderDto Map(string body)
    {
        var order = YemeksepetiDispatchMapper.TryMap("wasla-test", body, out var problem);
        Assert.Null(problem);
        return order!;
    }

    private static JsonObject Body() => JsonNode.Parse("""
        {"token":"tok-1","code":"ys-code-1","shortCode":"417","preOrder":true,"createdAt":"2026-12-26T09:00:00Z",
         "customer":{"firstName":"Örnek","lastName":"Müşteri"},"comments":{"customerComment":""},
         "delivery":{"address":{"street":"Örnek Cd.","number":"5","deliveryArea":"Örnek Mah.","city":"Örnekköy","intercom":"A 1907#"},
           "expectedDeliveryTime":"2026-12-27T16:30:00Z","riderPickupTime":"2026-12-27T16:00:00Z"},
         "expeditionType":"delivery","payment":{"status":"paid","type":"online"},
         "price":{"deliveryFees":[],"grandTotal":"396.36","subTotal":"360.00","vatTotal":"36.36"},
         "products":[
           {"id":"p1","name":"A","quantity":"1","unitPrice":"90","paidPrice":"90","itemUnavailabilityHandling":"REMOVE"},
           {"id":"p2","name":"B","quantity":"1","unitPrice":"90","paidPrice":"90","itemUnavailabilityHandling":"REDUCE_QUANTITY"},
           {"id":"p3","name":"C","quantity":"1","unitPrice":"90","paidPrice":"90","itemUnavailabilityHandling":"CALL_CUSTOMER_AND_REPLACE"},
           {"id":"p4","name":"D","quantity":"1","unitPrice":"90","paidPrice":"90","itemUnavailabilityHandling":"CANCEL_ORDER"}]}
        """)!.AsObject();
}
