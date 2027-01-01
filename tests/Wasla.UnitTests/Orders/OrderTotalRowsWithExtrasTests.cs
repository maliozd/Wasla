using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Infrastructure.Printing;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Platform.Mock;
using Wasla.Integrations.Platform.TrendyolGo;
using Wasla.UnitTests.Platform;

namespace Wasla.UnitTests.Orders;

/// <summary>
/// The discount and VAT rows of an order with paid extras, from the platform's payload to the rows and the receipt. A
/// Yemeksepeti product price leaves the extras out, a Trendyol GO one has them in it. Every name and amount is invented.
/// </summary>
public sealed class OrderTotalRowsWithExtrasTests
{
    private const string NoExtras = "";

    /// <summary>40 on the product, 20 and 15 one level below a choice that is free: 75.</summary>
    private const string Extras = """
        { "name": "Ekstra sos", "price": "40", "quantity": 1, "type": "EXTRA", "children": [] },
        { "name": "Örnek seçim", "price": "0", "quantity": 1, "type": "PRODUCT", "children": [
            { "name": "Ekstra peynir", "price": "20", "quantity": 1, "type": "EXTRA", "children": [] },
            { "name": "Ekstra turşu", "price": "15", "quantity": 1, "type": "EXTRA", "children": [] } ] }
        """;

    /// <summary>One product of 300 and one of 100 without extras. The receipt carries what the screens show.</summary>
    [Theory]
    // Without extras, as before.
    [InlineData(NoExtras, "440", "40", null, "0", 400.0, null, 40.0, false)]
    [InlineData(NoExtras, "400", null, null, "0", 400.0, null, null, false)]
    // The VAT on top of the products and the extras.
    [InlineData(Extras, "522.5", "47.5", null, "0", 475.0, null, 47.5, false)]
    // No VAT stated, and prices that include it: nothing is left to explain.
    [InlineData(Extras, "475", null, null, "0", 475.0, null, null, false)]
    [InlineData(Extras, "475", "43.18", null, "0", 475.0, null, null, false)]
    // The discount with the VAT, and alone when the prices include it.
    [InlineData(Extras, "467.5", "42.5", "50", "0", 475.0, 50.0, 42.5, false)]
    [InlineData(Extras, "425", "38.64", "50", "0", 475.0, 50.0, null, false)]
    // A discount as large as the extras. The products alone would reach this total with the VAT row.
    [InlineData(Extras, "440", "40", "75", "0", 475.0, 75.0, 40.0, false)]
    // The delivery fee inside the total, and outside it.
    [InlineData(Extras, "537.5", "47.5", null, "15", 475.0, null, 47.5, false)]
    [InlineData(Extras, "522.5", "47.5", null, "15", 475.0, null, 47.5, true)]
    // Something else is part of the total: no row, and the products and extras are still what they are.
    [InlineData(Extras, "530", "47.5", null, "0", 475.0, null, null, false)]
    public void AYemeksepetiOrder_CountsItsExtrasBesideTheProducts(
        string toppings, string total, string? vat, string? discount, string fee, double linesTotal, double? discountRow, double? vatRow, bool feeOutside)
    {
        var order = Yemeksepeti(total, vat, discount, fee, Product(1, 300, toppings), Product(1, 100, NoExtras));

        AssertRows(order, (decimal)linesTotal, (decimal?)discountRow, (decimal?)vatRow, feeOutside);
        // The amount beside the product stays the platform's, with each extra's own price under it.
        Assert.Equal(300m, order.Items[0].TotalPrice);
        Assert.Equal(toppings.Length == 0 ? [] : [40m, 0m, 20m, 15m], order.Items[0].Options.Select(o => o.Price));
    }

    /// <summary>
    /// Two of one product with an extra. Whether the extra counts once or twice is not known, so the total decides, and
    /// when it cannot, nothing is claimed: no row and no subtotal.
    /// </summary>
    [Theory]
    // Once: 2 × 100 + 30, twice: 2 × 100 + 60.
    [InlineData(100, 30, "253", "23", null, 230.0, null, 23.0)]
    [InlineData(100, 30, "286", "26", null, 260.0, null, 26.0)]
    [InlineData(100, 30, "230", null, null, 230.0, null, null)]
    [InlineData(100, 30, "260", null, null, 260.0, null, null)]
    [InlineData(100, 30, "231", "21", "20", 230.0, 20.0, 21.0)]
    [InlineData(100, 30, "264", "24", "20", 260.0, 20.0, 24.0)]
    // Both counts reach the total. The one that needs the stated amounts is right: 200 + 20, not 220 as it is.
    [InlineData(90, 20, "220", "20", null, 200.0, null, 20.0)]
    // 260 - 30 + 23, not 230 + 23 with a discount that is nowhere.
    [InlineData(100, 30, "253", "23", "30", 260.0, 30.0, 23.0)]
    // Both reach it and neither has a place for the discount.
    [InlineData(90, 20, "220", "20", "5", null, null, null)]
    // Neither reaches it.
    [InlineData(100, 30, "300", "26", null, null, null, null)]
    // A free choice counts the same either way.
    [InlineData(100, 0, "220", "20", null, 200.0, null, 20.0)]
    public void AnExtraOnTwoOfAProduct_IsCountedAsTheTotalSays(
        int unitPrice, int extra, string total, string? vat, string? discount, double? linesTotal, double? discountRow, double? vatRow)
    {
        var order = Yemeksepeti(total, vat, discount, "0",
            Product(2, unitPrice, $$"""{ "name": "Ekstra peynir", "price": "{{extra}}", "quantity": 1, "type": "EXTRA", "children": [] }"""));

        AssertRows(order, (decimal?)linesTotal, (decimal?)discountRow, (decimal?)vatRow, feeOutside: false);
    }

    /// <summary>
    /// What each line adds to the total: two of 100 with an extra of 30 and one of 50 with an extra of 20. The extras count as
    /// the total says, and where it says nothing, for each product. What one of two costs leaves an extra that counts once.
    /// </summary>
    [Theory]
    [InlineData("330", null, null, 260, 130)]
    [InlineData("363", "33", null, 260, 130)]
    [InlineData("300", null, null, 230, 100)]
    [InlineData("330", "30", null, 230, 100)]
    [InlineData("343", "33", "20", 260, 130)]
    [InlineData("999", "33", null, 260, 130)]
    public void ALine_CostsWhatItAddsToTheTotal(string total, string? vat, string? discount, int line, int unit)
    {
        var order = Yemeksepeti(total, vat, discount, "0",
            Product(2, 100, """{ "name": "Ekstra peynir", "price": "30", "quantity": 1, "type": "EXTRA", "children": [] }"""),
            Product(1, 50, """{ "name": "Ekstra sos", "price": "20", "quantity": 1, "type": "EXTRA", "children": [] }"""),
            Product(3, 0, NoExtras));

        Assert.Equal([new OrderLineAmount(line, unit), new OrderLineAmount(70m, 70m), new OrderLineAmount(0m, 0m)], OrderTotalRows.LineAmounts(order));
        // The receipt prints the same amounts.
        Assert.Equal([line, 70m, 0m], ReceiptLines(order));
    }

    /// <summary>
    /// Without a paid extra beside its lines an order's receipt is what it was before WAS-408, to the letter: a line has the
    /// stored amounts as they are stored. So has every Trendyol GO line, whatever its extras cost.
    /// </summary>
    [Theory]
    [InlineData(FoodPlatform.Yemeksepeti, "0.00", "1040.00")]
    [InlineData(FoodPlatform.Yemeksepeti, "0.00", "990.00")]
    [InlineData(FoodPlatform.TrendyolYemek, "25.00", "1040.00")]
    [InlineData(FoodPlatform.TrendyolYemek, "25.00", "1065.00")]
    public void WithoutAPaidExtraBesideTheLine_TheReceiptDoesNotChange(FoodPlatform platform, string extra, string total)
    {
        decimal Stored(string amount) => decimal.Parse(amount, CultureInfo.InvariantCulture);
        var order = new Order
        {
            Platform = platform, ExternalOrderId = "o-1", ExternalOrderCode = "o-1", ReceivedAt = new DateTime(2027, 1, 1, 9, 0, 0, DateTimeKind.Utc), TotalAmount = Stored(total),
            Items =
            [
                new OrderItem { ProductName = "Örnek Menü", Quantity = 2, UnitPrice = Stored("370.00"), TotalPrice = Stored("740.00"), Options = [new OrderItemOption { Name = "Örnek seçim", Price = Stored(extra) }] },
                // Three for 300 that are not three times one amount.
                new OrderItem { ProductName = "Ayran", Quantity = 3, UnitPrice = Stored("99.99"), TotalPrice = Stored("300.00") }
            ]
        };

        var receipt = ReceiptPayloadBuilder.Build(order, null);

        Assert.Contains("\"quantity\":2,\"unitPrice\":370.00,\"lineTotal\":740.00,", receipt, StringComparison.Ordinal);
        Assert.Contains("\"quantity\":3,\"unitPrice\":99.99,\"lineTotal\":300.00}", receipt, StringComparison.Ordinal);
    }

    /// <summary>
    /// The order that showed it (invented products, WAS-408): two paid extras on the first menu. Its line is 450, so the lines
    /// come to the subtotal and the total, on the receipt too, and each extra still has its own price beside its name.
    /// </summary>
    [Fact]
    public void OnTheReceipt_TheLinesComeToTheTotal()
    {
        var order = Yemeksepeti("920", "83.64", null, "0",
            Product(1, 370, """
                { "name": "Ekstra sos", "price": "40", "quantity": 1, "type": "EXTRA", "children": [] },
                { "name": "Ekstra peynir", "price": "40", "quantity": 1, "type": "EXTRA", "children": [] }
                """),
            Product(1, 470, NoExtras));

        AssertRows(order, 920m, null, null, feeOutside: false);
        Assert.Equal([450m, 470m], ReceiptLines(order));
        using var receipt = JsonDocument.Parse(ReceiptPayloadBuilder.Build(order, null));
        Assert.Equal([40m, 40m], receipt.RootElement.GetProperty("items")[0].GetProperty("options").EnumerateArray().Select(o => o.GetProperty("price").GetDecimal()));
    }

    /// <summary>
    /// Two products of 275 that have the extra of 25 and the choice of 10 in their price. The extras are never added again,
    /// also where that would reach the total: 550 + 25 + 10 - 15 is 570.
    /// </summary>
    [Theory]
    [InlineData(550, 0, null)]
    [InlineData(500, 50, 50.0)]
    [InlineData(570, 15, null)]
    [InlineData(585, 0, null)]
    public async Task ATrendyolGoLine_AlreadyHasItsExtras(int total, int discount, double? discountRow)
    {
        var package = $$"""
            {
              "id": "pkg-1", "orderNumber": "9876543210", "deliveryType": "STORE", "packageStatus": "Created", "totalPrice": {{total}},
              "payment": { "paymentType": "PAY_WITH_CARD" }, "coupon": { "totalSellerAmount": {{discount}} },
              "lines": [ {
                "name": "Örnek Burger", "price": 240, "unitSellingPrice": 275, "items": [ { "packageItemId": "1" }, { "packageItemId": "2" } ],
                "extraIngredients": [ { "id": 1, "name": "Ekstra peynir", "price": 25 } ],
                "modifierProducts": [ { "name": "Örnek seçim", "price": 0, "modifierProducts": [ { "name": "Ekstra sos", "price": 10 } ] } ]
              } ]
            }
            """;
        var order = Stored(Assert.Single(await TrendyolGoClientFetch.PackagesAsync(NullLogger<TrendyolGoFoodPlatformClient>.Instance, package)), FoodPlatform.TrendyolYemek);

        Assert.Equal([25m, 10m], Assert.Single(order.Items).Options.Select(o => o.Price));
        AssertRows(order, 550m, (decimal?)discountRow, null, feeOutside: false);
        Assert.Equal([new OrderLineAmount(550m, 275m)], OrderTotalRows.LineAmounts(order));
        Assert.Equal([550m], ReceiptLines(order));
    }

    /// <summary>The mock clients put the extras in the line on both platforms: their receipts keep the subtotal they had.</summary>
    [Theory]
    [InlineData(ProviderPlatform.Yemeksepeti, FoodPlatform.Yemeksepeti)]
    [InlineData(ProviderPlatform.TrendyolYemek, FoodPlatform.TrendyolYemek)]
    public void AMockOrder_KeepsTheSubtotalOfItsLines(ProviderPlatform provider, FoodPlatform platform)
    {
        var connection = new PlatformConnection { Platform = platform, StoreId = "mock-store" };

        var orders = MockOrders.CreateOrders(provider, connection.AsProviderContext(), 120, new Random(7));

        Assert.Contains(orders, o => o.Items.Any(i => i.Quantity > 1 && i.Options.Any(option => option.Price > 0m)));
        Assert.All(orders, o => AssertRows(Stored(o, platform), o.Subtotal, null, null, feeOutside: false));
    }

    private static void AssertRows(Order order, decimal? linesTotal, decimal? discountRow, decimal? vatRow, bool feeOutside)
    {
        var expected = new OrderTotalRows(discountRow, vatRow) { DeliveryFeeOutsideTotal = feeOutside };
        Assert.Equal(expected, OrderTotalRows.For(order, out var total));
        Assert.Equal(linesTotal, total);
        // What is shown adds up to the total.
        if (discountRow is not null || vatRow is not null)
            Assert.Equal(order.TotalAmount, total + (feeOutside ? 0m : order.DeliveryFee) + order.ServiceFee - (discountRow ?? 0m) + (vatRow ?? 0m));

        using var receipt = JsonDocument.Parse(ReceiptPayloadBuilder.Build(order, "Örnek Restoran", new ReceiptTemplateSettings()));
        decimal? Sent(string name) => receipt.RootElement.TryGetProperty(name, out var amount) ? amount.GetDecimal() : null;
        Assert.Equal((linesTotal, discountRow, vatRow, order.TotalAmount), (Sent("subtotal"), Sent("discountAmount"), Sent("vatAmount"), Sent("totalAmount")!.Value));
        var lines = ReceiptLines(order);
        Assert.Equal(OrderTotalRows.LineAmounts(order).Select(a => a.Line), lines);
        // The subtotal is what the lines above it come to: no extra is missing and none counts twice.
        if (linesTotal is not null)
            Assert.Equal(linesTotal, lines.Sum());
    }

    private static List<decimal> ReceiptLines(Order order)
    {
        using var receipt = JsonDocument.Parse(ReceiptPayloadBuilder.Build(order, null));
        return receipt.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("lineTotal").GetDecimal()).ToList();
    }

    private static Order Yemeksepeti(string total, string? vat, string? discount, string fee, params string[] products)
    {
        var body = $$"""
            {
              "token": "tok-1", "code": "ys-code-1", "createdAt": "2026-12-31T09:00:00Z", "expeditionType": "delivery",
              "payment": { "status": "paid", "type": "online" },
              "price": { "grandTotal": "{{total}}", "vatTotal": "{{vat}}", "deliveryFees": [ { "name": "delivery", "value": {{fee}} } ] },
              "discounts": [ {{(discount is null ? "" : $$"""{ "name": "Kampanya", "amount": "{{discount}}" }""")}} ],
              "products": [ {{string.Join(',', products)}} ]
            }
            """;
        var order = YemeksepetiDispatchMapper.TryMap("wasla-test", body, out var problem);
        Assert.Null(problem);
        return Stored(order!, FoodPlatform.Yemeksepeti);
    }

    private static string Product(int quantity, int unitPrice, string toppings) => string.Create(CultureInfo.InvariantCulture, $$"""
        { "id": "p1", "name": "Örnek Ürün", "quantity": "{{quantity}}", "unitPrice": "{{unitPrice}}", "paidPrice": "{{quantity * unitPrice}}", "selectedToppings": [ {{toppings}} ] }
        """);

    private static Order Stored(ExternalOrderDto order, FoodPlatform platform) => new()
    {
        Platform = platform,
        ExternalOrderId = order.ExternalOrderId,
        ExternalOrderCode = order.ExternalOrderCode,
        ReceivedAt = new DateTime(2026, 12, 31, 9, 0, 0, DateTimeKind.Utc),
        TotalAmount = order.Total,
        DeliveryFee = order.DeliveryFee,
        ServiceFee = order.ServiceFee,
        VatAmount = order.VatAmount,
        DiscountAmount = order.DiscountAmount,
        Items = [.. order.Items.Select(i => new OrderItem
        {
            ProductName = i.ProductName,
            Quantity = i.Quantity,
            UnitPrice = i.UnitPrice,
            TotalPrice = i.TotalPrice,
            Options = [.. i.Options.Select(o => new OrderItemOption { Name = o.Name, Price = o.Price })]
        })]
    };
}
