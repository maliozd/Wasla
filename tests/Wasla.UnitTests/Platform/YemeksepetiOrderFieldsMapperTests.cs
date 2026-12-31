using System.Text.Json.Nodes;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The optional order fields of the Yemeksepeti dispatch (pluginOrder.yaml): the pre-order flag, the planned times, the
/// short code, the door code, the VAT, the discount, the workplace of the address and what to do when an item is not
/// available. Each one present, missing and malformed: a value that cannot be read is absent and never refuses the order. Every value is synthetic.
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
        Assert.Equal(12.5m, order.DiscountAmount);
        Assert.Equal(396.36m, order.Total);
        Assert.Equal("Örnek Cd. No: 5 / Örnek Teknoloji / Örnek Mah., Örnekköy", order.CustomerAddress);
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
        body["delivery"]!["address"]!.AsObject().Remove("company");
        body["price"]!.AsObject().Remove("vatTotal");
        body.Remove("discounts");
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
        body["delivery"]!["address"]!["company"] = placeholder;
        body["price"]!["vatTotal"] = placeholder;
        body["price"]!["discountAmountTotal"] = placeholder;
        body["discounts"] = placeholder;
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

    /// <summary>
    /// The sum of the order's own discounts. One that cannot be read would make the sum wrong, so there is none. The items'
    /// discounts are not further ones, and the total is the platform's in every case.
    /// </summary>
    [Theory]
    [InlineData("[{\"name\":\"Kampanya\",\"amount\":\"25.00\"}]", 25.0)]
    [InlineData("[{\"amount\":\"25.00\"},{\"name\":null,\"amount\":10.5}]", 35.5)]
    [InlineData("[{\"amount\":\"25.00\"},{\"amount\":\"0\"}]", 25.0)]
    [InlineData("[{\"name\":\"Kampanya\",\"amount\":\"0\"}]", null)]
    [InlineData("[{\"amount\":\"25.00\"},{\"name\":\"Kampanya\"}]", null)]
    [InlineData("[{\"amount\":\"25.00\"},{\"amount\":\"-5.00\"}]", null)]
    [InlineData("[{\"amount\":\"25.00\"},{\"amount\":\"yok\"}]", null)]
    [InlineData("[{\"amount\":\"25.00\"},null]", null)]
    [InlineData("[{\"amount\":1e400}]", null)]
    [InlineData("[{\"amount\":\"999999999\"},{\"amount\":\"999999999\"}]", null)]
    [InlineData("[\"25.00\"]", null)]
    public void Discount_IsTheSumOfTheOrdersOwn_OrAbsent(string discounts, double? expected)
    {
        var body = Body();
        body["discounts"] = JsonNode.Parse(discounts);
        // Never read while the list has entries.
        body["price"]!["discountAmountTotal"] = "99.00";
        body["products"]![0]!["discounts"] = JsonNode.Parse("[{\"name\":\"Kampanya\",\"amount\":\"7.00\"}]");
        body["products"]![0]!["selectedToppings"] = JsonNode.Parse("[{\"name\":\"Sos\",\"price\":\"0\",\"quantity\":1,\"discounts\":[{\"amount\":\"3.00\"}]}]");

        var order = Map(body);

        Assert.Equal((decimal?)expected, order.DiscountAmount);
        Assert.Equal(396.36m, order.Total);
        Assert.Equal(90m, order.Items.First().TotalPrice);
    }

    /// <summary>The deprecated total stands in only when the list is missing or empty.</summary>
    [Theory]
    [InlineData("[]", "\"25.00\"", 25.0)]
    [InlineData("null", "25", 25.0)]
    [InlineData(null, "\"25.00\"", 25.0)]
    [InlineData("[]", "\"0.00\"", null)]
    [InlineData("[]", "\"-25.00\"", null)]
    [InlineData("[]", "\"yok\"", null)]
    [InlineData("[]", null, null)]
    public void WithoutAList_TheDeprecatedTotalIsTheDiscount(string? discounts, string? total, double? expected)
    {
        var body = Body();
        body.Remove("discounts");
        if (discounts is not null)
            body["discounts"] = JsonNode.Parse(discounts);
        if (total is not null)
            body["price"]!["discountAmountTotal"] = JsonNode.Parse(total);

        Assert.Equal((decimal?)expected, Map(body).DiscountAmount);
    }

    /// <summary>The workplace is a part of its own after the flat, unless another part already says the same.</summary>
    [Theory]
    [InlineData("Örnek Teknoloji", "Örnek Cd. No: 5, A Blok, Kat: 3 / Örnek Teknoloji / Örnek Mah., Örnekköy")]
    [InlineData("  Örnek Teknoloji ", "Örnek Cd. No: 5, A Blok, Kat: 3 / Örnek Teknoloji / Örnek Mah., Örnekköy")]
    [InlineData("a blok", "Örnek Cd. No: 5, A Blok, Kat: 3 / Örnek Mah., Örnekköy")]
    [InlineData(" ÖRNEK MAH. ", "Örnek Cd. No: 5, A Blok, Kat: 3 / Örnek Mah., Örnekköy")]
    [InlineData("A", "Örnek Cd. No: 5, A Blok, Kat: 3 / A / Örnek Mah., Örnekköy")]
    [InlineData("", "Örnek Cd. No: 5, A Blok, Kat: 3 / Örnek Mah., Örnekköy")]
    public void TheWorkplace_StandsAfterTheFlat_AndNeverTwice(string company, string expected)
    {
        var body = Body();
        body["delivery"]!["address"]!["company"] = company;
        body["delivery"]!["address"]!["building"] = "A Blok";
        body["delivery"]!["address"]!["floor"] = "3";

        Assert.Equal(expected, Map(body).CustomerAddress);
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

    /// <summary>
    /// WAS-365: every part of the address and its location, beside the address text. Text and number values are
    /// both read.
    /// </summary>
    [Fact]
    public void AddressParts_AreReadOneByOne()
    {
        var order = Map(RestaurantDelivery("""
            {"street":" Örnek Cd. ","number":"5","building":"A Blok","entrance":"B","floor":3,"flatNumber":"8",
             "deliveryArea":"Örnek Mah.","deliveryMainArea":"Örnek İlçe","city":"Örnekköy","postcode":"00001",
             "latitude":40.123456,"longitude":"29.5"}
            """));

        Assert.Equal(
            ExternalAddressParts.From("Örnek Cd.", "5", "A Blok", "B", "3", "8", "Örnek Mah.", "Örnek İlçe", "Örnekköy", "00001", "40.123456", "29.5"),
            order.AddressParts);
        Assert.Equal((40.123456m, 29.5m), (order.AddressParts!.Latitude, order.AddressParts.Longitude));
        Assert.Null(order.AddressParts.MapUrl);
        Assert.Equal("Örnek Cd. No: 5, A Blok, B, Kat: 3, Daire: 8 / Örnek Mah. Örnek İlçe, Örnekköy 00001", order.CustomerAddress);
    }

    /// <summary>Some parts, as in a real order: the empty ones are absent, never filled from another one or from the text.</summary>
    [Fact]
    public void AddressParts_ThatAreMissing_StayEmpty()
    {
        var parts = Map(RestaurantDelivery("""
            {"street":"Örnek Cd. 5 Kat 3 Daire 8","number":"","flatNumber":null,"deliveryArea":"","deliveryMainArea":"Örnek İlçe","line1":"x"}
            """)).AddressParts;

        Assert.Equal(ExternalAddressParts.From(street: "Örnek Cd. 5 Kat 3 Daire 8", mainArea: "Örnek İlçe"), parts);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("\"Örnek Cd. 5\"")]
    [InlineData("""{"street":"","number":null,"latitude":0,"longitude":0}""")]
    public void AnAddressWithoutUsableParts_HasNone(string address) =>
        Assert.Null(Map(RestaurantDelivery(address)).AddressParts);

    [Theory]
    [InlineData("91")]
    [InlineData("\"yok\"")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("\"\\ud800\"")]
    public void AnUnusableLatitude_DropsTheLocation_AndKeepsTheOrder(string latitude)
    {
        var body = RestaurantDelivery("""{"street":"Örnek Cd.","latitude":"raw-value","longitude":29.5}""")
            .ToJsonString().Replace("\"raw-value\"", latitude, StringComparison.Ordinal);

        Assert.Equal(ExternalAddressParts.From(street: "Örnek Cd."), Map(body).AddressParts);
    }

    /// <summary>
    /// The platform's rider or the customer collects the order: no parts and no location, whatever the address object
    /// holds. An order type Wasla does not know keeps them, like the address text.
    /// </summary>
    [Fact]
    public void PlatformCourierAndPickupOrders_HaveNoAddressParts()
    {
        const string address = """{"street":"Örnek Cd.","number":"5","latitude":40.1,"longitude":29.5}""";

        var courier = RestaurantDelivery(address);
        courier["delivery"]!["riderPickupTime"] = "2026-12-27T16:00:00Z";
        Assert.Equal(ProviderFulfillmentMode.PlatformCourier, Map(courier).FulfillmentMode);
        Assert.Null(Map(courier).AddressParts);

        var pickup = RestaurantDelivery(address);
        pickup["expeditionType"] = "pickup";
        Assert.Equal(ProviderFulfillmentMode.CustomerPickup, Map(pickup).FulfillmentMode);
        Assert.Null(Map(pickup).AddressParts);

        var unknown = RestaurantDelivery(address);
        unknown["delivery"]!.AsObject().Remove("riderPickupTime");
        Assert.Null(Map(unknown).FulfillmentMode);
        Assert.Equal("5", Map(unknown).AddressParts!.HouseNumber);
    }

    private static JsonObject RestaurantDelivery(string address)
    {
        var body = Body();
        body["delivery"]!["riderPickupTime"] = null;
        body["delivery"]!["address"] = JsonNode.Parse(address);
        return body;
    }

    private static void AssertNoFields(ExternalOrderDto order)
    {
        Assert.Null(order.IsPreOrder);
        Assert.Null(order.ExpectedDeliveryAtUtc);
        Assert.Null(order.CourierPickupAtUtc);
        Assert.Null(order.ShortOrderCode);
        Assert.Null(order.CustomerDoorCode);
        Assert.Null(order.VatAmount);
        Assert.Null(order.DiscountAmount);
        Assert.All(order.Items, item => Assert.Null(item.UnavailabilityHandling));
        Assert.Equal(4, order.Items.Count);
        Assert.Equal("ys-code-1", order.ExternalOrderCode);
        Assert.Equal(396.36m, order.Total);
        Assert.Equal("Örnek Cd. No: 5 / Örnek Mah., Örnekköy", order.CustomerAddress);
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
         "delivery":{"address":{"street":"Örnek Cd.","number":"5","deliveryArea":"Örnek Mah.","city":"Örnekköy","company":"Örnek Teknoloji","intercom":"A 1907#"},
           "expectedDeliveryTime":"2026-12-27T16:30:00Z","riderPickupTime":"2026-12-27T16:00:00Z"},
         "expeditionType":"delivery","payment":{"status":"paid","type":"online"},
         "price":{"deliveryFees":[],"grandTotal":"396.36","subTotal":"360.00","vatTotal":"36.36"},
         "discounts":[{"name":"Kampanya","amount":"12.50"}],
         "products":[
           {"id":"p1","name":"A","quantity":"1","unitPrice":"90","paidPrice":"90","itemUnavailabilityHandling":"REMOVE"},
           {"id":"p2","name":"B","quantity":"1","unitPrice":"90","paidPrice":"90","itemUnavailabilityHandling":"REDUCE_QUANTITY"},
           {"id":"p3","name":"C","quantity":"1","unitPrice":"90","paidPrice":"90","itemUnavailabilityHandling":"CALL_CUSTOMER_AND_REPLACE"},
           {"id":"p4","name":"D","quantity":"1","unitPrice":"90","paidPrice":"90","itemUnavailabilityHandling":"CANCEL_ORDER"}]}
        """)!.AsObject();
}
