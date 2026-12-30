using System.Text.Json.Nodes;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// WAS-394: Yemeksepeti writes the order's own <c>payment.type</c> into the note and at the end of the directions. Only
/// that text is left out, and what the customer typed stays as it is. The shapes are those of real orders, every value
/// is invented.
/// </summary>
public sealed class YemeksepetiPaymentWordsTests
{
    private const string Door = "Kapıda Kredi/Banka Kartı";

    [Theory]
    [InlineData(Door, null)]
    [InlineData("  " + Door + " ", null)]
    [InlineData("; " + Door, null)]
    [InlineData("Zile basmayın; " + Door, "Zile basmayın")]
    [InlineData("Zile basmayın", "Zile basmayın")]
    [InlineData("Not; iki satır\nburada | sol; " + Door, "Not; iki satır\nburada | sol")]
    // Not this order's exact words, or not the ending.
    [InlineData(Door + " olsun", Door + " olsun")]
    [InlineData("Ödeme " + Door, "Ödeme " + Door)]
    [InlineData("Lütfen; " + Door + "; acele", "Lütfen; " + Door + "; acele")]
    [InlineData("kapıda kredi/banka kartı", "kapıda kredi/banka kartı")]
    [InlineData("Kapıda Nakit", "Kapıda Nakit")]
    // Cut once: the customer's own words before it stay.
    [InlineData(Door + "; " + Door, Door)]
    public void Note(string sent, string? expected)
    {
        Assert.Equal(expected, Map(note: sent).CustomerNote);
        Assert.Equal(expected, Map(note: sent, pickup: true).CustomerNote);
    }

    [Theory]
    [InlineData("1 | zil bozuk, arayın; " + Door, "zil bozuk, arayın")]
    // Nothing typed.
    [InlineData("1; " + Door, null)]
    [InlineData("1 | " + Door, null)]
    [InlineData("1 | ; " + Door, null)]
    [InlineData(Door, null)]
    [InlineData("; " + Door, null)]
    [InlineData("1", null)]
    // The entrance counts like the floor.
    [InlineData("B | yan kapı; " + Door, "yan kapı")]
    // Another first part may be the customer's own.
    [InlineData("2 | zil bozuk; " + Door, "2 | zil bozuk")]
    [InlineData("2 | " + Door, "2")]
    [InlineData("2 | ; " + Door, "2")]
    [InlineData("mavi kapı; " + Door, "mavi kapı")]
    [InlineData("site girişi | sağ blok", "site girişi | sağ blok")]
    // Only the first part and the ending go; the rest is not touched.
    [InlineData("1 | sol | 1 | üst;  kat; " + Door, "sol | 1 | üst;  kat")]
    [InlineData("1 | ödeme " + Door + " ile; arayın; " + Door, "ödeme " + Door + " ile; arayın")]
    [InlineData("1 | sol | " + Door, "sol | " + Door)]
    [InlineData("10 | arayın", "10 | arayın")]
    public void Directions(string sent, string? expected) =>
        Assert.Equal(expected, Map(directions: sent).CustomerAddressDirections);

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void WithoutAPaymentType_NothingIsCut(string? type)
    {
        var order = Map(note: Door, directions: "1 | arayın; " + Door, type: type);

        Assert.Equal(Door, order.CustomerNote);
        Assert.Equal("1 | arayın; " + Door, order.CustomerAddressDirections);
    }

    [Fact]
    public void AnyPaymentType_IsComparedAsItIs_AndAFloorSentAsANumberCounts()
    {
        var body = Body("Bilinmeyen Ödeme", "4 | arayın; Bilinmeyen Ödeme", " Bilinmeyen Ödeme ", pickup: false);
        body["delivery"]!["address"]!["floor"] = 4;

        var order = Map(body);

        Assert.Null(order.CustomerNote);
        Assert.Equal("arayın", order.CustomerAddressDirections);
    }

    [Fact]
    public void ThePaymentTheAddressAndTheBody_StayAsTheyWere()
    {
        var body = Body(Door, "1 | arayın; " + Door, Door, pickup: false);

        var order = Map(body);

        Assert.Equal(ProviderPaymentMethod.CreditCard, order.PaymentMethod);
        Assert.Equal("Örnek Cd. 5 / B, 1 / Örnekköy", order.CustomerAddress);
        Assert.Equal(("1", "B"), (order.AddressParts!.Floor, order.AddressParts.Entrance));
        Assert.Equal(body.ToJsonString(), order.RawPayloadJson);
    }

    [Fact]
    public void ALongText_LosesTheEnding_BeforeItIsCutToTheColumn()
    {
        var typed = new string('y', 495);

        Assert.Equal(typed, Map(directions: "1 | " + typed + "; " + Door).CustomerAddressDirections);
    }

    private static ExternalOrderDto Map(string note = "", string directions = "", string? type = Door, bool pickup = false) =>
        Map(Body(note, directions, type, pickup));

    private static ExternalOrderDto Map(JsonObject body)
    {
        var order = YemeksepetiDispatchMapper.TryMap("wasla-test", body.ToJsonString(), out var problem);
        Assert.Null(problem);
        return order!;
    }

    private static JsonObject Body(string note, string directions, string? type, bool pickup) => new()
    {
        ["token"] = "tok-1",
        ["comments"] = new JsonObject { ["customerComment"] = note },
        ["expeditionType"] = pickup ? "pickup" : "delivery",
        ["delivery"] = pickup
            ? null
            : new JsonObject
            {
                ["address"] = new JsonObject
                {
                    ["street"] = "Örnek Cd.", ["number"] = "5", ["entrance"] = "B", ["floor"] = "1", ["city"] = "Örnekköy",
                    ["deliveryInstructions"] = directions
                },
                ["riderPickupTime"] = null
            },
        ["payment"] = new JsonObject { ["status"] = "pending", ["type"] = type },
        ["products"] = new JsonArray(new JsonObject { ["id"] = "p1", ["name"] = "A", ["quantity"] = "1", ["paidPrice"] = "90" })
    };
}
