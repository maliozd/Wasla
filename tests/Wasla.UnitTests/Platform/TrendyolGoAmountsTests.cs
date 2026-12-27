using System.Text.Json;
using Microsoft.Extensions.Logging;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Platform.TrendyolGo;
using Wasla.UnitTests.Diagnostics;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The delivery fee and the discounts of a Trendyol GO package (WAS-355), in the shapes of Get Order Packages and of the
/// webhook's <c>created</c> payload (developers.tgoapps.com, read on 2026-12-27). Synthetic packages: no order with a fee or
/// a discount has been seen, so these prove how Wasla reads the documented shapes, not what Trendyol GO sends.
/// </summary>
public sealed class TrendyolGoAmountsTests
{
    private readonly CollectingLogger<TrendyolGoFoodPlatformClient> _log = new();

    [Theory]
    [InlineData("15.99", 15.99)]
    [InlineData("0", 0.0)]
    [InlineData("null", 0.0)]
    // Another shape is no fee and never fails the page.
    [InlineData("\"15.99\"", 0.0)]
    [InlineData("-5", 0.0)]
    [InlineData("1e30", 0.0)]
    [InlineData("{ \"amount\": 15.99 }", 0.0)]
    public async Task TheDeliveryFee_IsThePackagesOwn_AndNullIsNone(string totalDeliveryPrice, double expected)
    {
        var order = await FetchAsync(Package(100m, $"\"totalDeliveryPrice\": {totalDeliveryPrice}", Line(100m, Unit())));

        Assert.Equal((decimal)expected, order.DeliveryFee);
        Assert.Null(order.DiscountAmount);
        Assert.Equal((100m, 100m, 0m), (order.Total, order.Subtotal, order.ServiceFee));
    }

    [Fact]
    public async Task APackageWithoutAFeeOrADiscount_IsReadAndStoredAsBefore()
    {
        var order = await FetchAsync(Package(100m, "\"coupon\": null, \"promotions\": [], \"totalDeliveryPrice\": null", Line(100m, """{ "packageItemId": "1", "coupon": null, "promotions": [] }""")));

        Assert.Equal(0m, order.DeliveryFee);
        Assert.Null(order.DiscountAmount);
        foreach (var name in new[] { "coupon", "promotions", "totalDeliveryPrice" })
            Assert.DoesNotContain(name, order.RawPayloadJson, StringComparison.Ordinal);
    }

    /// <summary>
    /// The amounts of the documentation's Model 1 example: its lines alone are its <c>totalPrice</c> 602.70, and the fee of
    /// 15.99 stands beside it. The order then says that the total does not contain the fee.
    /// </summary>
    [Fact]
    public async Task TheDocumentedModel1Example_HasItsFeeOutsideTheTotal()
    {
        var order = await FetchAsync(Package(
            602.70m, "\"coupon\": null, \"promotions\": null, \"totalDeliveryPrice\": 15.99",
            Line(145m, Unit(), Unit()), Line(75m, Unit(), Unit()), Line(81.35m, Unit(), Unit())));

        Assert.Equal((602.70m, 15.99m), (order.Subtotal, order.DeliveryFee));
        Assert.Equal(new OrderTotalRows(null, null) { DeliveryFeeOutsideTotal = true }, Rows(order));
    }

    /// <summary>
    /// The coupon and the promotion stand on the unit and on the package, as in the webhook example: each is counted once,
    /// from the units.
    /// </summary>
    [Fact]
    public async Task ADiscountStatedOnTheUnitsAndOnThePackage_IsCountedOnce()
    {
        var order = await FetchAsync(Package(
            85m,
            """
            "coupon": { "couponId": "c-1", "description": "Kupon", "totalSellerAmount": 10 },
            "promotions": [ { "promotionId": 20005, "description": "Promosyon", "totalSellerAmount": 5 } ]
            """,
            Line(50m, Unit(Coupon(6), Promotion(5)), Unit(Coupon(4)))));

        Assert.Equal(15m, order.DiscountAmount);
        Assert.Equal(new OrderTotalRows(15m, null), Rows(order));
        using var payload = JsonDocument.Parse(order.RawPayloadJson);
        Assert.Equal(10, payload.RootElement.GetProperty("coupon").GetProperty("totalSellerAmount").GetInt32());
        Assert.Equal(20005, payload.RootElement.GetProperty("lines")[0].GetProperty("items")[0].GetProperty("promotions")[0].GetProperty("promotionId").GetInt32());
    }

    /// <summary>Each kind is looked up on its own: a coupon only the package states does not hide the units' promotions.</summary>
    [Theory]
    [InlineData("""{ "totalSellerAmount": 10 }""", null, 10.0)]
    [InlineData("""{ "totalSellerAmount": 10 }""", """[ { "totalSellerAmount": 5 }, { "totalSellerAmount": 2.5 } ]""", 17.5)]
    [InlineData("null", """[ { "totalSellerAmount": 0 } ]""", null)]
    [InlineData("\"KUPON\"", "\"yok\"", null)]
    [InlineData("""{ "totalSellerAmount": "10" }""", "[ null, 5, \"x\" ]", null)]
    [InlineData("""{ "totalSellerAmount": -10 }""", "[]", null)]
    public async Task ADiscountOnlyThePackageStates_IsReadThere_InAnyShape(string coupon, string? promotions, double? expected)
    {
        var order = await FetchAsync(Package(100m, $"\"coupon\": {coupon}, \"promotions\": {promotions ?? "null"}", Line(100m, Unit())));

        Assert.Equal((decimal?)expected, order.DiscountAmount);
    }

    [Fact]
    public async Task ACouponOnThePackage_AndAPromotionOnTheUnits_AreBothCounted()
    {
        var order = await FetchAsync(Package(
            85m, """ "coupon": { "totalSellerAmount": 10 }, "promotions": [ { "totalSellerAmount": 5 } ] """, Line(100m, Unit(Promotion(5)))));

        Assert.Equal(15m, order.DiscountAmount);
    }

    /// <summary>The whole discount, not the seller's share: the total is what the customer pays.</summary>
    [Theory]
    [InlineData("""{ "seller": 5, "trendyol": 5, "total": 10 }""", "50", 10.0)]
    [InlineData("""{ "seller": 5, "trendyol": 3, "total": null }""", "50", 8.0)]
    [InlineData("""{ "seller": 5, "trendyol": null, "total": null }""", "50", 10.0)]
    [InlineData("""{ "seller": 1.72, "trendyol": null, "total": null }""", "100", 1.72)]
    [InlineData("""{ "seller": 0.31, "trendyol": null, "total": null }""", "90", 0.34)]
    [InlineData("""{ "seller": 5, "trendyol": null, "total": null }""", "0", 5.0)]
    [InlineData("""{ "seller": 5, "trendyol": null, "total": null }""", "null", 5.0)]
    [InlineData("""{ "seller": 0, "trendyol": null, "total": null }""", "50", null)]
    [InlineData("""{ "seller": "5" }""", "100", null)]
    [InlineData("null", "100", null)]
    [InlineData("5", "100", null)]
    public async Task AUnitsDiscount_IsItsTotal_OrTheSharesPutTogether(string amount, string coverage, double? expected)
    {
        var promotion = $$"""[ { "promotionId": 1, "discountType": "INSTANT_DISCOUNT", "amount": {{amount}}, "sellerCoverageRatio": {{coverage}} } ]""";

        var order = await FetchAsync(Package(100m, "\"coupon\": null", Line(100m, $$"""{ "packageItemId": "1", "promotions": {{promotion}} }""")));

        Assert.Equal((decimal?)expected, order.DiscountAmount);
    }

    /// <summary>A cancelled unit is in no line, and the package's own sum must not bring its discount back.</summary>
    [Fact]
    public async Task ACancelledUnitsDiscount_IsNotCounted()
    {
        const string package = """ "promotions": [ { "totalSellerAmount": 20 } ] """;

        var one = await FetchAsync(Package(40m, package, Line(50m, Unit(Promotion(10)), Unit(Promotion(10), cancelled: true))));
        var all = await FetchAsync(Package(0m, package, Line(50m, Unit(Promotion(10), cancelled: true))));

        Assert.Equal((50m, 10m), (one.Subtotal, one.DiscountAmount));
        Assert.Null(all.DiscountAmount);
    }

    /// <summary>
    /// What the documentation leaves open is decided order by order: the rows are shown when the total contains the fee, the
    /// discount or both, and a discount the total does not show has no row.
    /// </summary>
    [Theory]
    [InlineData(105.0, 10.0, false)] // 100 + 15 - 10
    [InlineData(115.0, null, false)] // 100 + 15: the discount is not in the total
    [InlineData(90.0, 10.0, true)] // 100 - 10: the fee is not in the total
    [InlineData(100.0, null, true)] // the lines alone
    [InlineData(97.0, null, false)] // nothing explains it
    public async Task TheRows_AppearOnlyWhereTheyReachTheTotal(double total, double? discountRow, bool feeOutside)
    {
        var order = await FetchAsync(Package((decimal)total, "\"totalDeliveryPrice\": 15", Line(100m, Unit(Coupon(10)))));

        Assert.Equal((15m, 10m), (order.DeliveryFee, order.DiscountAmount));
        Assert.Equal(new OrderTotalRows((decimal?)discountRow, null) { DeliveryFeeOutsideTotal = feeOutside }, Rows(order));
    }

    private static OrderTotalRows Rows(ExternalOrderDto order) => OrderTotalRows.For(new Order
    {
        TotalAmount = order.Total,
        DeliveryFee = order.DeliveryFee,
        ServiceFee = order.ServiceFee,
        DiscountAmount = order.DiscountAmount,
        Items = [.. order.Items.Select(i => new OrderItem { TotalPrice = i.TotalPrice })]
    });

    private async Task<ExternalOrderDto> FetchAsync(string package)
    {
        var order = Assert.Single(await TrendyolGoClientFetch.PackagesAsync(_log, package));
        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Warning);
        return order;
    }

    private static string Package(decimal total, string fields, params string[] lines) => $$"""
        {
          "id": "pkg-1", "orderNumber": "9876543210", "deliveryType": "STORE", "packageStatus": "Created", "totalPrice": {{Json(total)}},
          "payment": { "paymentType": "PAY_WITH_CARD" }, "lines": [ {{string.Join(',', lines)}} ], {{fields}}
        }
        """;

    private static string Line(decimal price, params string[] units) =>
        $$"""{ "name": "Kontrat Menü", "price": {{Json(price)}}, "unitSellingPrice": {{Json(price)}}, "items": [ {{string.Join(',', units)}} ] }""";

    private static string Unit(string? discount = null, string? second = null, bool cancelled = false) =>
        "{ " + string.Join(", ", new[] { "\"packageItemId\": \"1\"", $"\"isCancelled\": {(cancelled ? "true" : "false")}", discount, second }.Where(f => f is not null)) + " }";

    private static string Coupon(int amount) =>
        $$""" "coupon": { "couponId": "c-1", "description": "Kupon", "amount": { "seller": {{amount}}, "trendyol": null, "total": null }, "sellerCoverageRatio": 100 } """;

    private static string Promotion(int amount) =>
        $$""" "promotions": [ { "promotionId": 20005, "amount": { "seller": {{amount}}, "trendyol": null, "total": null }, "description": "Promosyon", "discountType": "INSTANT_DISCOUNT", "sellerCoverageRatio": 100 } ] """;

    private static string Json(decimal amount) => amount.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
