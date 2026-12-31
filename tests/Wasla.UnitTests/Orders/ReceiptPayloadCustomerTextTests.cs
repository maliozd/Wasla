using System.Text.Json;
using System.Xml.Linq;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Printing;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Printing;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// The receipt payload carries the address directions, the call code and the order note beside the address and phone, with
/// the template's visibility settings Print Bridge applies to them. <c>deliveryAddress</c> has the directions joined, for a
/// Print Bridge that knows no other address property; the address alone stands beside them for one that does. Blank values
/// are left out, as for the other customer fields. Synthetic order data only.
/// </summary>
public sealed class ReceiptPayloadCustomerTextTests
{
    [Fact]
    public void Payload_CarriesTheDirectionsAndTheCallCode_WithTheTemplateSettings()
    {
        var order = Order(directions: "  Arka kapı, 3. kat  ", callCode: "73941205");
        var template = new ReceiptTemplateSettings { ShowDeliveryAddress = false, ShowCustomerPhone = true };

        using var payload = JsonDocument.Parse(ReceiptPayloadBuilder.Build(order, "Deneme Restoran", template));
        var root = payload.RootElement;

        Assert.Equal("Kontrat Sokak 1, Moda, İstanbul / Arka kapı, 3. kat", root.GetProperty("deliveryAddress").GetString());
        Assert.Equal("Kontrat Sokak 1, Moda, İstanbul", root.GetProperty("deliveryAddressWithoutDirections").GetString());
        Assert.Equal("Arka kapı, 3. kat", root.GetProperty("deliveryAddressDirections").GetString());
        Assert.Equal("0212 000 00 00", root.GetProperty("customerPhone").GetString());
        Assert.Equal("73941205", root.GetProperty("customerCallCode").GetString());
        Assert.False(root.GetProperty("template").GetProperty("showDeliveryAddress").GetBoolean());
        Assert.True(root.GetProperty("template").GetProperty("showCustomerPhone").GetBoolean());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("   ", "")]
    public void Payload_LeavesOutBlankDirectionsAndCallCode(string? directions, string? callCode)
    {
        var order = Order(directions, callCode);

        using var payload = JsonDocument.Parse(ReceiptPayloadBuilder.Build(order, null));

        Assert.False(payload.RootElement.TryGetProperty("deliveryAddressDirections", out _));
        Assert.False(payload.RootElement.TryGetProperty("deliveryAddressWithoutDirections", out _));
        Assert.False(payload.RootElement.TryGetProperty("customerCallCode", out _));
        Assert.Equal("Kontrat Sokak 1, Moda, İstanbul", payload.RootElement.GetProperty("deliveryAddress").GetString());
    }

    /// <summary>The code is a property of its own: an older Print Bridge prints the phone as it is, with no code in it.</summary>
    [Theory]
    [InlineData("0212 000 00 00")]
    [InlineData("")]
    public void Payload_KeepsTheCallCodeApartFromThePhone(string phone)
    {
        var order = Order(null, " 73941205 ");
        order.CustomerPhone = phone;

        using var payload = JsonDocument.Parse(ReceiptPayloadBuilder.Build(order, null));

        Assert.Equal("73941205", payload.RootElement.GetProperty("customerCallCode").GetString());
        Assert.Equal(phone.Length > 0, payload.RootElement.TryGetProperty("customerPhone", out var sent));
        if (phone.Length > 0)
            Assert.Equal(phone, sent.GetString());
    }

    /// <summary>The receipt calls the code and the directions what the order screens call them, in every language.</summary>
    [Theory]
    [InlineData("tr", "tr-TR")]
    [InlineData("en", "en-US")]
    [InlineData("ar", "ar-SA")]
    [InlineData("ru", "ru-RU")]
    public void TheReceiptsLabels_AreTheOrderScreensWords(string language, string culture)
    {
        Assert.Equal(Resource(culture, "Orders.Details.CallCode"), ReceiptLabelLocalizer.GetLabel(language, ReceiptLabelLocalizer.CallCode));
        Assert.Equal(Resource(culture, "Orders.Details.AddressDirections"), ReceiptLabelLocalizer.GetLabel(language, ReceiptLabelLocalizer.AddressDirections));
        Assert.Equal(Resource(culture, "Orders.Details.CourierNote"), ReceiptLabelLocalizer.GetLabel(language, ReceiptLabelLocalizer.CourierNote));
    }

    /// <summary>Only Yemeksepeti's text needs a label of its own (WAS-394); every text an older Print Bridge reads stays as it was.</summary>
    [Theory]
    [InlineData(FoodPlatform.Yemeksepeti, "Zili çalmayın", "tr", "Kuryeye not")]
    [InlineData(FoodPlatform.Yemeksepeti, "Zili çalmayın", "en", "Note for the courier")]
    [InlineData(FoodPlatform.Yemeksepeti, "Zili çalmayın", "ar", "ملاحظة للمندوب")]
    [InlineData(FoodPlatform.Yemeksepeti, "Zili çalmayın", "ru", "Комментарий для курьера")]
    [InlineData(FoodPlatform.Yemeksepeti, "Zili çalmayın", null, "Kuryeye not")]
    [InlineData(FoodPlatform.Yemeksepeti, " ", "tr", null)]
    [InlineData(FoodPlatform.TrendyolYemek, "Zili çalmayın", "tr", null)]
    public void Payload_NamesTheNoteForTheCourier(FoodPlatform platform, string directions, string? language, string? label)
    {
        var order = Order(directions, null);
        order.Platform = platform;

        using var payload = JsonDocument.Parse(ReceiptPayloadBuilder.Build(
            order, null, language is null ? null : new ReceiptTemplateSettings { ReceiptLanguage = language }));

        Assert.Equal(label, payload.RootElement.TryGetProperty("deliveryAddressDirectionsLabel", out var sent) ? sent.GetString() : null);
        if (!string.IsNullOrWhiteSpace(directions))
            Assert.Equal("Kontrat Sokak 1, Moda, İstanbul / " + directions, payload.RootElement.GetProperty("deliveryAddress").GetString());
    }

    /// <summary>An empty address alone tells Print Bridge that <c>deliveryAddress</c> holds only the directions.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Payload_WithDirectionsAndNoAddress_SaysThatTheAddressIsEmpty(string address)
    {
        var order = Order("Arka kapı", null);
        order.CustomerAddress = address;

        using var payload = JsonDocument.Parse(ReceiptPayloadBuilder.Build(order, null));

        Assert.Equal("Arka kapı", payload.RootElement.GetProperty("deliveryAddress").GetString());
        Assert.Equal(string.Empty, payload.RootElement.GetProperty("deliveryAddressWithoutDirections").GetString());
        Assert.Equal("Arka kapı", payload.RootElement.GetProperty("deliveryAddressDirections").GetString());
    }

    [Theory]
    [InlineData(FoodPlatform.TrendyolYemek)]
    [InlineData(FoodPlatform.Yemeksepeti)]
    public void Payload_CarriesTheOrderNote_ApartFromTheProductsNote_OnEveryPlatform(FoodPlatform platform)
    {
        var order = Order(null, null);
        order.Platform = platform;
        order.CustomerNote = "  Fıstık alerjim var\nZili çalmayın  ";
        order.Items.Single().Notes = "Az acılı";
        var template = new ReceiptTemplateSettings { ShowProductNotes = false };

        using var payload = JsonDocument.Parse(ReceiptPayloadBuilder.Build(order, null, template));
        var root = payload.RootElement;

        Assert.Equal("Fıstık alerjim var\nZili çalmayın", root.GetProperty("customerNote").GetString());
        Assert.Equal("Az acılı", root.GetProperty("items")[0].GetProperty("notes").GetString());
        Assert.False(root.GetProperty("template").GetProperty("showProductNotes").GetBoolean());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \n ")]
    public void Payload_LeavesOutABlankOrderNote(string? note)
    {
        var order = Order(null, null);
        order.CustomerNote = note;

        using var payload = JsonDocument.Parse(ReceiptPayloadBuilder.Build(order, null));

        Assert.False(payload.RootElement.TryGetProperty("customerNote", out _));
    }

    internal static string? Resource(string culture, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .Single(element => element.Attribute("name")?.Value == key)
            .Element("value")?.Value;

    private static Order Order(string? directions, string? callCode) => new()
    {
        Platform = FoodPlatform.TrendyolYemek,
        ExternalOrderId = "pkg-1",
        ExternalOrderCode = "10000032505",
        CustomerName = "Oms M",
        CustomerPhone = "0212 000 00 00",
        CustomerAddress = "Kontrat Sokak 1, Moda, İstanbul",
        CustomerAddressDirections = directions,
        CustomerCallCode = callCode,
        TotalAmount = 145m,
        ReceivedAt = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc),
        Items =
        [
            new OrderItem { ProductName = "Kontrat Menü", Quantity = 1, UnitPrice = 145m, TotalPrice = 145m }
        ]
    };
}
