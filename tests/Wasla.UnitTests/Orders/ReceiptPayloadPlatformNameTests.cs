using System.Text.Json;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Printing;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Printing;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// WAS-327: the receipt payload carries the name the receipt prints, <c>platformDisplayName</c>, beside
/// <c>platform</c>, which stays the enum name. The name is "Trendyol Go by Uber Eats" in full, the same whatever the
/// receipt language. <c>platform</c> keeps its value because Print Bridge's job history looks its text up by it and a
/// Print Bridge before WAS-327 prints it; such a Print Bridge skips the unknown property. Synthetic order data only.
/// </summary>
public sealed class ReceiptPayloadPlatformNameTests
{
    [Theory]
    [InlineData(FoodPlatform.TrendyolYemek, "TrendyolYemek", "Trendyol Go by Uber Eats")]
    [InlineData(FoodPlatform.Yemeksepeti, "Yemeksepeti", "Yemeksepeti")]
    public void Payload_KeepsTheEnumName_AndCarriesTheName_InEveryReceiptLanguage(FoodPlatform platform, string enumName, string name)
    {
        foreach (var language in new[] { ReceiptLanguageCodes.Turkish, ReceiptLanguageCodes.English, ReceiptLanguageCodes.Arabic, ReceiptLanguageCodes.Russian })
        {
            var template = new ReceiptTemplateSettings { ReceiptLanguage = language };

            using var payload = JsonDocument.Parse(ReceiptPayloadBuilder.Build(Order(platform), "Deneme Restoran", template));
            var root = payload.RootElement;

            Assert.Equal(enumName, root.GetProperty("platform").GetString());
            Assert.Equal(name, root.GetProperty("platformDisplayName").GetString());
            Assert.Equal(language, root.GetProperty("template").GetProperty("language").GetString());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Payload_KeepsTheTemplatesPlatformVisibility(bool showPlatformName)
    {
        var template = new ReceiptTemplateSettings { ShowPlatformName = showPlatformName };

        using var payload = JsonDocument.Parse(ReceiptPayloadBuilder.Build(Order(FoodPlatform.TrendyolYemek), null, template));

        Assert.Equal(showPlatformName, payload.RootElement.GetProperty("template").GetProperty("showPlatformName").GetBoolean());
        Assert.Equal(ReceiptPlatformNames.TrendyolGo, payload.RootElement.GetProperty("platformDisplayName").GetString());
    }

    /// <summary>
    /// A platform added to the enum needs its receipt name decided here, or this fails.
    /// </summary>
    [Fact]
    public void EveryPlatform_HasItsReceiptName()
    {
        var expected = new Dictionary<FoodPlatform, string>
        {
            [FoodPlatform.Yemeksepeti] = "Yemeksepeti",
            [FoodPlatform.TrendyolYemek] = "Trendyol Go by Uber Eats",
            [FoodPlatform.OwnChannel] = "Kendi Kanalı"
        };

        Assert.Equal(expected.Keys.Order(), Enum.GetValues<FoodPlatform>().Order());
        Assert.All(expected, e => Assert.Equal(e.Value, ReceiptPlatformNames.Get(e.Key)));
    }

    [Theory]
    [InlineData("TrendyolYemek", ReceiptPlatformNames.TrendyolGo)]
    [InlineData(" Yemeksepeti ", ReceiptPlatformNames.Yemeksepeti)]
    [InlineData("OwnChannel", ReceiptPlatformNames.OwnChannel)]
    [InlineData("trendyolyemek", null)]
    [InlineData("3", null)]
    [InlineData("NewPlatform", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Find_KnowsOnlyTheEnumNames(string? platform, string? expected) =>
        Assert.Equal(expected, ReceiptPlatformNames.Find(platform));

    private static Order Order(FoodPlatform platform) => new()
    {
        Platform = platform,
        ExternalOrderId = "pkg-1",
        ExternalOrderCode = "1000032762",
        TotalAmount = 145m,
        ReceivedAt = new DateTime(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc),
        Items =
        [
            new OrderItem { ProductName = "Kontrat Menü", Quantity = 1, UnitPrice = 145m, TotalPrice = 145m }
        ]
    };
}
