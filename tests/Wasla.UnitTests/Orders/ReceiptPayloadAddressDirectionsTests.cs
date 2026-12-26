using System.Text.Json;
using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Printing;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-330: the receipt payload carries the address directions and the call code beside the address and phone, with
/// the template's visibility settings that layout D2 (WAS-332) is to apply to them (directions follow
/// <c>showDeliveryAddress</c>, the code follows <c>showCustomerPhone</c>). Blank values are left out, as for the other
/// customer fields. Synthetic order data only.
/// </summary>
public sealed class ReceiptPayloadAddressDirectionsTests
{
    [Fact]
    public void Payload_CarriesTheDirectionsAndTheCallCode_WithTheTemplateSettings()
    {
        var order = Order(directions: "  Arka kapı, 3. kat  ", callCode: "673985557");
        var template = new ReceiptTemplateSettings { ShowDeliveryAddress = false, ShowCustomerPhone = true };

        using var payload = JsonDocument.Parse(ReceiptPayloadBuilder.Build(order, "Deneme Restoran", template));
        var root = payload.RootElement;

        Assert.Equal("Kontrat Sokak 1, Moda, İstanbul", root.GetProperty("deliveryAddress").GetString());
        Assert.Equal("Arka kapı, 3. kat", root.GetProperty("deliveryAddressDirections").GetString());
        Assert.Equal("0212 365 34 03", root.GetProperty("customerPhone").GetString());
        Assert.Equal("673985557", root.GetProperty("customerCallCode").GetString());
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
        Assert.False(payload.RootElement.TryGetProperty("customerCallCode", out _));
        Assert.Equal("Kontrat Sokak 1, Moda, İstanbul", payload.RootElement.GetProperty("deliveryAddress").GetString());
    }

    private static Order Order(string? directions, string? callCode) => new()
    {
        Platform = FoodPlatform.TrendyolYemek,
        ExternalOrderId = "pkg-1",
        ExternalOrderCode = "1199521762",
        CustomerName = "Oms M",
        CustomerPhone = "0212 365 34 03",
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
