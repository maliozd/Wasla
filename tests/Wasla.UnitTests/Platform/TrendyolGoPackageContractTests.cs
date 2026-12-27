using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Infrastructure.Platform.Mapping;
using Wasla.Integrations.Platform.TrendyolGo;
using Wasla.UnitTests.Diagnostics;
using Wasla.Integrations.Platform;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The real Trendyol GO client against one packages page shaped like the official "Sipariş Paketlerini Çekme" Model 1
/// response (developers.tgoapps.com, checked 2026-10-16): the same field names and nesting, including fields Wasla does
/// not read (<c>userInformation</c>), empty discounts and no delivery fee, a 5-character
/// <c>orderCode</c> and a masked <c>apartmentNumber</c> from the Uber Eats transition). Every value is synthetic. This
/// proves the request Wasla sends and how it maps that shape, not the real provider's behaviour.
/// <para>
/// <c>lines[].items[].lineItemId</c> is a JSON number in the official model (<c>packageItemId</c> is a string). A page
/// whose packages carry line items failed to deserialize while the DTO declared it as a string (WAS-126); empty pages
/// never exercised it. One value here is above <see cref="int.MaxValue"/>, as real ids are.
/// </para>
/// </summary>
public sealed class TrendyolGoPackageContractTests
{
    private const string Supplier = "900001";
    private const string Store = "900002";
    private const string AgentName = "WaslaTest";
    private const string ApiKey = "fake-contract-api-key";
    private const string ApiSecret = "fake-contract-api-secret";
    private const string ExecutorEmail = "executor-contract@example.invalid";
    private const string PackageId = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";

    private static readonly DateTime WindowEnd = new(2026, 10, 16, 9, 0, 0, DateTimeKind.Utc);

    private static readonly string Page = $$"""
        {
          "page": 0, "size": 50, "totalPages": 1, "totalCount": 1,
          "content": [
            {
              "id": "{{PackageId}}",
              "supplierId": {{Supplier}},
              "storeId": {{Store}},
              "orderCode": "4D5AC",
              "storePickupSelected": false,
              "deliveryType": "STORE",
              "packageCreationDate": 1792141200000,
              "packageModificationDate": 1792141260000,
              "preparationTime": 0,
              "orderId": "1009876543210",
              "orderNumber": "9876543210",
              "totalPrice": 320,
              "callCenterPhone": "0212 000 00 00",
              "customer": { "id": 1, "firstName": "Deneme", "lastName": "Musteri", "email": "contract@example.invalid" },
              "payment": { "paymentType": "PAY_WITH_ON_DELIVERY", "mealCard": null, "onDelivery": { "paymentType": "CASH" } },
              "address": {
                "firstName": "Deneme", "lastName": "Musteri", "company": "",
                "address1": "Kontrat Sokak 1, 9 kat 2 daire", "address2": "",
                "city": "İstanbul", "cityCode": 34, "cityId": 34, "district": "Kadıköy", "districtId": 1,
                "neighborhoodId": 1, "neighborhood": "Moda",
                "apartmentNumber": "TGO Yemek", "floor": "TGO Yemek", "doorNumber": "TGO Yemek",
                "addressDescription": "", "postalCode": "34710", "countryCode": "TR",
                "latitude": "40.98", "longitude": "29.03", "phone": "5000000000", "countryPhoneCode": "+90",
                "pinCode": "19876543210"
              },
              "packageStatus": "Created",
              "lines": [
                {
                  "price": 150, "unitSellingPrice": 150,
                  "items": [
                    { "packageItemId": "1", "lineItemId": 123456789, "isCancelled": false, "coupon": null, "promotions": [] },
                    { "packageItemId": "2", "lineItemId": 123456790, "isCancelled": true, "coupon": null, "promotions": [] },
                    { "packageItemId": "3", "lineItemId": 9000000000013, "isCancelled": false, "coupon": null, "promotions": [] }
                  ],
                  "productId": 1001, "name": "Kontrat Menü", "description": "Synthetic menu", "isClaimRateExceeded": false,
                  "modifierProducts": [
                    {
                      "name": "Burger", "price": 0, "productId": 2001, "modifierGroupId": 3001,
                      "modifierProducts": [
                        { "name": "Acılı", "price": 0, "productId": 2002, "modifierGroupId": 3002,
                          "modifierProducts": [], "extraIngredients": [], "removedIngredients": [], "isClaimRateExceeded": false }
                      ],
                      "extraIngredients": [ { "id": 4001, "name": "Cheddar", "price": 10 } ],
                      "removedIngredients": [ { "id": 4002, "name": "Soğan" } ],
                      "isClaimRateExceeded": false
                    },
                    { "name": "Kola", "price": 0, "productId": 2003, "modifierGroupId": 3003,
                      "modifierProducts": [], "extraIngredients": [], "removedIngredients": [], "isClaimRateExceeded": false }
                  ],
                  "extraIngredients": [], "removedIngredients": []
                },
                {
                  "price": 20, "unitSellingPrice": 20,
                  "items": [ { "packageItemId": "4", "lineItemId": 9000000000014, "isCancelled": false, "coupon": null, "promotions": [] } ],
                  "productId": 1002, "name": "Ayran", "description": "", "isClaimRateExceeded": false,
                  "modifierProducts": [], "extraIngredients": [], "removedIngredients": []
                }
              ],
              "customerNote": "Zile basmayın",
              "lastModifiedDate": 1792141260000,
              "isCourierNearby": false,
              "cancelInfo": null,
              "eta": "15 - 36 dk",
              "testPackage": true,
              "pickupEtaState": "",
              "estimatedPickupTimeMin": 0,
              "estimatedPickupTimeMax": 0,
              "coupon": null,
              "promotions": [],
              "userInformation": { "appName": "UberEats" },
              "totalDeliveryPrice": null
            }
          ]
        }
        """;

    private readonly CollectingLogger<TrendyolGoFoodPlatformClient> _clientLog = new();
    private readonly List<HttpRequestMessage> _requests = [];

    [Fact]
    public async Task Fetch_SendsTheDocumentedRequest()
    {
        await FetchAsync();

        var request = Assert.Single(_requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("stageapi.tgoapis.com", request.RequestUri!.Host);
        Assert.Equal($"/integrator/order/meal/suppliers/{Supplier}/packages", request.RequestUri.AbsolutePath);
        var query = request.RequestUri.Query;
        Assert.Contains($"storeId={Store}", query, StringComparison.Ordinal);
        Assert.Contains("size=50", query, StringComparison.Ordinal);
        Assert.Contains("page=0", query, StringComparison.Ordinal);
        Assert.Contains($"packageModificationEndDate={new DateTimeOffset(WindowEnd).ToUnixTimeMilliseconds()}", query, StringComparison.Ordinal);

        Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
        Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:{ApiSecret}")), request.Headers.Authorization?.Parameter);
        Assert.Equal(AgentName, Assert.Single(request.Headers.GetValues("x-agentname")));
        Assert.Equal(ExecutorEmail, Assert.Single(request.Headers.GetValues("x-executor-user")));
        Assert.Equal($"{Supplier} - {AgentName}", string.Join(' ', request.Headers.GetValues("User-Agent")));
    }

    [Fact]
    public async Task Fetch_PackageWithNumericLineItemIds_Deserializes()
    {
        var orders = await FetchAsync();

        var order = Assert.Single(orders);
        Assert.Equal(PackageId, order.ExternalOrderId);
        Assert.Equal([2, 1], order.Items.Select(i => i.Quantity));
    }

    [Fact]
    public async Task Fetch_MapsTheDocumentedPackageShape()
    {
        var order = Assert.Single(await FetchAsync());

        Assert.Equal(ProviderPlatform.TrendyolYemek, order.Platform);
        Assert.Equal(PackageId, order.ExternalOrderId);
        Assert.Equal("9876543210", order.ExternalOrderCode);
        Assert.Equal("Created", order.ExternalStatus);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1792141200000).UtcDateTime, order.OrderedAtUtc);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1792141260000).UtcDateTime, order.ModifiedAtUtc);
        Assert.Equal("Deneme Musteri", order.CustomerName);
        Assert.Equal("5000000000", order.CustomerPhone);
        Assert.Equal("Kontrat Sokak 1, 9 kat 2 daire, Moda, İstanbul", order.CustomerAddress);
        Assert.Equal("Zile basmayın", order.CustomerNote);
        // An empty addressDescription is no directions; the pin code is the TGO order number's 11 digits (WAS-330).
        Assert.Null(order.CustomerAddressDirections);
        Assert.Equal("19876543210", order.CustomerCallCode);
        Assert.Equal(ProviderPaymentMethod.Cash, order.PaymentMethod);
        Assert.Equal(ProviderPaymentStatus.Pending, order.PaymentStatus);
        Assert.Equal(320m, order.Total);
        Assert.Equal(320m, order.Subtotal);
        Assert.Equal(0m, order.DeliveryFee);
        Assert.Null(order.DiscountAmount);

        Assert.Collection(
            order.Items,
            menu =>
            {
                Assert.Equal("Kontrat Menü", menu.ProductName);
                Assert.Equal(2, menu.Quantity); // the cancelled item is not counted
                Assert.Equal(150m, menu.UnitPrice);
                Assert.Equal(300m, menu.TotalPrice);
                Assert.Equal(
                    [
                        new ExternalOrderItemOptionDto("Burger > Acılı", 0m),
                        new ExternalOrderItemOptionDto("Burger > Cheddar", 10m),
                        new ExternalOrderItemOptionDto("Burger > Soğan (çıkarıldı)", 0m),
                        new ExternalOrderItemOptionDto("Kola", 0m)
                    ],
                    menu.Options);
            },
            ayran =>
            {
                Assert.Equal("Ayran", ayran.ProductName);
                Assert.Equal(1, ayran.Quantity);
                Assert.Equal(20m, ayran.TotalPrice);
                Assert.Empty(ayran.Options);
            });
    }

    // WAS-352. The packages documentation shows the ingredient lists only empty, on the line and on its modifier choices.
    // Stage packages showed the line-level entries on 2026-12-26 (StageLine below); the modifier level's shape is still an
    // assumption, taken from ingredientOptions of the Stage test-order request.
    private const string ModifierLineLists = "\"extraIngredients\": [], \"removedIngredients\": []\n        },\n        {";
    private const string PlainLineLists = "\"modifierProducts\": [], \"extraIngredients\": [], \"removedIngredients\": []\n        }\n      ],";

    [Fact]
    public async Task Fetch_LineWithItsOwnIngredientsAndNoModifiers_MapsThemToOptions()
    {
        var order = Assert.Single(await FetchAsync(PageWithLineIngredients(
            PlainLineLists,
            """[ { "id": 5001, "name": "Nane", "price": 7.5 }, { "id": 5002, "name": "Limon", "price": 0 } ]""",
            """[ { "id": 5003, "name": "Tuz" } ]""")));

        var ayran = order.Items.Last();
        Assert.Equal(
            [
                new ExternalOrderItemOptionDto("Nane", 7.5m),
                new ExternalOrderItemOptionDto("Limon", 0m),
                new ExternalOrderItemOptionDto("Tuz (çıkarıldı)", 0m)
            ],
            ayran.Options);

        // The extras change no amount: whether unitSellingPrice already includes them is not documented.
        Assert.Equal(20m, ayran.UnitPrice);
        Assert.Equal(20m, ayran.TotalPrice);
        Assert.Equal(320m, order.Subtotal);
        Assert.Equal(320m, order.Total);

        // The stored payload keeps both lists as they came.
        using var payload = JsonDocument.Parse(order.RawPayloadJson);
        var line = payload.RootElement.GetProperty("lines")[1];
        Assert.Equal(5001, line.GetProperty("extraIngredients")[0].GetProperty("id").GetInt32());
        Assert.Equal("Tuz", line.GetProperty("removedIngredients")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task Fetch_LineWithBothLevels_ListsItsOwnIngredientsBeforeTheModifiers()
    {
        var order = Assert.Single(await FetchAsync(PageWithLineIngredients(
            ModifierLineLists,
            """[ { "id": 5001, "name": "Turşu", "price": 5 } ]""",
            """[ { "id": 5002, "name": "Domates" } ]""")));

        var menu = order.Items.First();
        Assert.Equal(
            [
                new ExternalOrderItemOptionDto("Turşu", 5m),
                new ExternalOrderItemOptionDto("Domates (çıkarıldı)", 0m),
                new ExternalOrderItemOptionDto("Burger > Acılı", 0m),
                new ExternalOrderItemOptionDto("Burger > Cheddar", 10m),
                new ExternalOrderItemOptionDto("Burger > Soğan (çıkarıldı)", 0m),
                new ExternalOrderItemOptionDto("Kola", 0m)
            ],
            menu.Options);
        Assert.Equal(300m, menu.TotalPrice);
        Assert.Empty(order.Items.Last().Options);
    }

    /// <summary>
    /// The line of a Stage test order as the packages call returned it on 2026-12-26: a removed ingredient has no price,
    /// and <c>unitSellingPrice</c> already includes the paid extra that <c>price</c> leaves out.
    /// </summary>
    private const string StageLine = """
        {
          "price": 250.0, "unitSellingPrice": 275.0,
          "items": [ { "packageItemId": "1000009035687", "lineItemId": 1000008481167, "isCancelled": false, "coupon": null, "promotions": [] } ],
          "productId": 19101, "name": "Wasla Test Tavuk Burger", "description": "", "isClaimRateExceeded": false,
          "modifierProducts": [],
          "extraIngredients": [ { "id": 3174, "name": "Cheddar", "price": 25.0 } ],
          "removedIngredients": [ { "id": 3175, "name": "Soğan" } ]
        }
        """;

    [Fact]
    public async Task Fetch_StageLineWithAPaidExtra_CountsTheExtraOnce()
    {
        var order = Assert.Single(await FetchAsync(
            "{ \"totalPages\": 1, \"content\": [ { \"id\": \"" + PackageId + "\", \"packageStatus\": \"Created\", \"totalPrice\": 275.0, \"lines\": [ " + StageLine + " ] } ] }"));

        var item = Assert.Single(order.Items);
        Assert.Equal((1, 275m, 275m), (item.Quantity, item.UnitPrice, item.TotalPrice));
        Assert.Equal([new ExternalOrderItemOptionDto("Cheddar", 25m), new ExternalOrderItemOptionDto("Soğan (çıkarıldı)", 0m)], item.Options);
        Assert.Equal(275m, order.Total);
    }

    /// <summary>The screens and the receipt know a removed ingredient by the mark the client writes, at both levels.</summary>
    [Fact]
    public async Task Fetch_RemovedIngredients_CarryTheMarkTheScreensLookFor()
    {
        var order = Assert.Single(await FetchAsync(PageWithLineIngredients(
            ModifierLineLists, """[ { "id": 5001, "name": "Turşu", "price": 5 } ]""", """[ { "id": 5002, "name": "Domates" } ]""")));

        Assert.Equal(
            ["Domates (çıkarıldı)", "Burger > Soğan (çıkarıldı)"],
            order.Items.First().Options.Where(o => OrderItemOptionText.IsRemoved(o.Name)).Select(o => o.Name));
    }

    /// <summary>
    /// A modifier choice or its ingredient without a usable price reads as 0, and a null entry is left out. Before, one
    /// such order failed the page, and every other order on it with it.
    /// </summary>
    [Theory]
    [InlineData("null")]
    [InlineData("\"10\"")]
    [InlineData("{ \"amount\": 10 }")]
    [InlineData("1e30")]
    public async Task Fetch_ModifierPriceOfAnotherShape_ReadsAsZero(string price)
    {
        var page = Page
            .Replace("\"name\": \"Cheddar\", \"price\": 10 }", $"\"name\": \"Cheddar\", \"price\": {price} }}, null", StringComparison.Ordinal)
            .Replace("\"name\": \"Kola\", \"price\": 0,", $"\"name\": \"Kola\", \"price\": {price},", StringComparison.Ordinal);
        Assert.Equal(3, page.Split($"\"price\": {price}").Length);

        var order = Assert.Single(await FetchAsync(page));

        Assert.Equal(
            [
                new ExternalOrderItemOptionDto("Burger > Acılı", 0m),
                new ExternalOrderItemOptionDto("Burger > Cheddar", 0m),
                new ExternalOrderItemOptionDto("Burger > Soğan (çıkarıldı)", 0m),
                new ExternalOrderItemOptionDto("Kola", 0m)
            ],
            order.Items.First().Options);
        Assert.Equal(300m, order.Items.First().TotalPrice);
    }

    /// <summary>
    /// A line whose lists are empty, null or absent maps as before and adds nothing to the stored payload
    /// (<see cref="Fetch_MapsTheDocumentedPackageShape"/> checks the empty lists' options).
    /// </summary>
    [Theory]
    [InlineData("\"extraIngredients\": [], \"removedIngredients\": []")]
    [InlineData("\"extraIngredients\": null, \"removedIngredients\": null")]
    [InlineData("\"unreadField\": 1")]
    public async Task Fetch_LineWithoutItsOwnIngredients_IsUnchanged(string lists)
    {
        var page = Page.ReplaceLineEndings("\n").Replace(
            PlainLineLists,
            PlainLineLists.Replace("\"extraIngredients\": [], \"removedIngredients\": []", lists, StringComparison.Ordinal),
            StringComparison.Ordinal);
        Assert.Contains($"\"modifierProducts\": [], {lists}\n", page, StringComparison.Ordinal);

        var order = Assert.Single(await FetchAsync(page));

        Assert.Empty(order.Items.Last().Options);
        using var payload = JsonDocument.Parse(order.RawPayloadJson);
        Assert.All(
            payload.RootElement.GetProperty("lines").EnumerateArray(),
            line => Assert.Equal(["name", "unitSellingPrice", "items", "modifierProducts"], line.EnumerateObject().Select(p => p.Name)));
        Assert.DoesNotContain(_clientLog.Entries, e => e.Message.Contains("ingredients", StringComparison.Ordinal));
    }

    /// <summary>An unexpected shape in the undocumented entries costs only that entry, with a warning, never the page.</summary>
    [Theory]
    [InlineData("""[ { "name": "Nane", "price": null }, { "name": "Limon", "price": "3" } ]""", new[] { "Nane", "Limon" }, 0)]
    [InlineData("""[ null, "Limon", { "id": 1 }, { "name": "  " }, { "name": 5 }, { "name": " Nane " } ]""", new[] { "Nane" }, 5)]
    [InlineData("""{ "name": "Nane" }""", new string[0], 1)]
    [InlineData("\"Nane\"", new string[0], 1)]
    public async Task Fetch_LineIngredientsOfAnotherShape_DoNotFailThePage(string extras, string[] expected, int leftOut)
    {
        var order = Assert.Single(await FetchAsync(PageWithLineIngredients(PlainLineLists, extras, "[]")));

        Assert.Equal(expected.Select(name => new ExternalOrderItemOptionDto(name, 0m)), order.Items.Last().Options);
        var warnings = _clientLog.Entries.Where(e => e.Message.Contains("ingredients", StringComparison.Ordinal)).ToList();
        if (leftOut == 0)
            Assert.Empty(warnings);
        else
            Assert.Contains($"Count={leftOut}", Assert.Single(warnings).Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// An option's name column holds 200 characters: a longer name is cut to it, the same way on every fetch, and a removed
    /// ingredient keeps its whole mark. A name that just fits is kept. A cut never leaves half of a surrogate pair.
    /// </summary>
    [Fact]
    public async Task Fetch_OverlongLineIngredientNames_AreCutToWhatAnOptionStores()
    {
        const string mark = " (çıkarıldı)";
        var fits = new string('a', 200);
        var emoji = new string('c', 199) + "\U0001F9C5";
        var removedFits = new string('d', 200 - mark.Length);
        var page = PageWithLineIngredients(
            PlainLineLists,
            $$"""[ { "name": "{{fits}}", "price": 1 }, { "name": "{{fits}}b", "price": 2 }, { "name": "{{emoji}}", "price": 3 } ]""",
            $$"""[ { "name": "{{removedFits}}" }, { "name": "{{removedFits}}e" } ]""");

        var options = Assert.Single(await FetchAsync(page)).Items.Last().Options;

        Assert.Equal(
            [
                new ExternalOrderItemOptionDto(fits, 1m),
                new ExternalOrderItemOptionDto(fits, 2m),
                new ExternalOrderItemOptionDto(new string('c', 199), 3m),
                new ExternalOrderItemOptionDto(removedFits + mark, 0m),
                new ExternalOrderItemOptionDto(removedFits + mark, 0m)
            ],
            options);
        Assert.All(options, o => Assert.True(o.Name.Length <= TrendyolGoFoodPlatformClient.MaxOptionNameLength));
        Assert.Equal(options, Assert.Single(await FetchAsync(page)).Items.Last().Options);
    }

    /// <summary>A price an option's decimal(18,2) column cannot hold reads as 0, like any other unreadable price.</summary>
    [Theory]
    [InlineData("9999999999999999.99", "9999999999999999.99")]
    [InlineData("9999999999999999.995", "0")]
    [InlineData("10000000000000000", "0")]
    [InlineData("-10000000000000000", "0")]
    [InlineData("1e40", "0")]
    public async Task Fetch_LineIngredientPriceAnOptionCannotStore_ReadsAsZero(string price, string expected)
    {
        var order = Assert.Single(await FetchAsync(PageWithLineIngredients(
            PlainLineLists, $$"""[ { "name": "Nane", "price": {{price}} } ]""", "[]")));

        Assert.Equal(
            new ExternalOrderItemOptionDto("Nane", decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture)),
            Assert.Single(order.Items.Last().Options));
    }

    private static string PageWithLineIngredients(string lineLists, string extras, string removed)
    {
        var page = Page.ReplaceLineEndings("\n");
        Assert.Equal(2, page.Split(lineLists).Length);
        return page.Replace(
            lineLists,
            lineLists.Replace(
                "\"extraIngredients\": [], \"removedIngredients\": []",
                $"\"extraIngredients\": {extras}, \"removedIngredients\": {removed}",
                StringComparison.Ordinal),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Trendyol GO puts placeholder texts in the address fields when there is no delivery address to show (WAS-313):
    /// a Model 2 package (deliveryType GO, the platform's courier) has "TGO Yemek" in them, an in-store pickup
    /// "Uber Eats Trendyol Go - Yemek". Neither may reach the order as the customer's address, the order detail or the
    /// receipt. A placeholder street leaves the address empty; any other placeholder part is left out and the real
    /// parts stay. Matching ignores case and surrounding spaces.
    /// </summary>
    [Theory]
    [InlineData("GO", false, "TGO Yemek", "TGO Yemek", "TGO Yemek", "")]
    [InlineData("GO", true, "Uber Eats Trendyol Go - Yemek", "Uber Eats Trendyol Go - Yemek", "Uber Eats Trendyol Go - Yemek", "")]
    [InlineData("GO", false, " tgo yemek ", "Moda", "İstanbul", "")]
    [InlineData("STORE", false, "Trendyol Yemek", "Moda", "İstanbul", "")]
    [InlineData("STORE", false, "Kontrat Sokak 1, 9 kat 2 daire", "TGO Yemek", "İstanbul", "Kontrat Sokak 1, 9 kat 2 daire, İstanbul")]
    [InlineData("STORE", false, "Kontrat Sokak 1, 9 kat 2 daire", "Moda", "Uber Eats Trendyol Go - Yemek", "Kontrat Sokak 1, 9 kat 2 daire, Moda")]
    public async Task Fetch_AddressPlaceholders_AreNotTheCustomersAddress(
        string deliveryType, bool storePickup, string address1, string neighborhood, string city, string expected)
    {
        var page = Page
            .Replace("\"deliveryType\": \"STORE\"", $"\"deliveryType\": \"{deliveryType}\"", StringComparison.Ordinal)
            .Replace("\"storePickupSelected\": false", $"\"storePickupSelected\": {(storePickup ? "true" : "false")}", StringComparison.Ordinal)
            .Replace("\"address1\": \"Kontrat Sokak 1, 9 kat 2 daire\"", $"\"address1\": \"{address1}\"", StringComparison.Ordinal)
            .Replace("\"neighborhood\": \"Moda\"", $"\"neighborhood\": \"{neighborhood}\"", StringComparison.Ordinal)
            .Replace("\"city\": \"İstanbul\"", $"\"city\": \"{city}\"", StringComparison.Ordinal);
        Assert.Contains($"\"address1\": \"{address1}\"", page, StringComparison.Ordinal);
        Assert.Contains($"\"deliveryType\": \"{deliveryType}\"", page, StringComparison.Ordinal);

        var order = Assert.Single(await FetchAsync(page));

        Assert.Equal(expected, order.CustomerAddress);
        Assert.Equal("Deneme Musteri", order.CustomerName);
        Assert.Equal(PackageId, order.ExternalOrderId);
    }

    /// <summary>
    /// The workplace the customer named (WAS-377) stands in the address after address1, unless it is a placeholder or the
    /// address already says the same: as a part, or as a piece of address1. It is in the address text and nowhere else.
    /// </summary>
    [Theory]
    [InlineData("\"Örnek Teknoloji\"", "Örnek Teknoloji")]
    [InlineData("\"  Örnek Teknoloji \"", "Örnek Teknoloji")]
    [InlineData("\"Kontrat\"", "Kontrat")]
    [InlineData("\"KONTRAT SOKAK 1\"", null)]
    [InlineData("\"moda\"", null)]
    [InlineData("\"KADIKÖY\"", null)]
    [InlineData("\"istanbul\"", null)]
    [InlineData("\"TGO Yemek\"", null)]
    [InlineData("\"2TGO Yemek\"", null)]
    [InlineData("\"Uber Eats Trendyol Go - Meal\"", null)]
    [InlineData("\"   \"", null)]
    [InlineData("null", null)]
    [InlineData("{ \"name\": \"Örnek\" }", null)]
    public async Task Fetch_TheWorkplace_StandsInTheAddress_AndNeverTwice(string company, string? shown)
    {
        var page = Page.Replace("\"company\": \"\"", $"\"company\": {company}", StringComparison.Ordinal);
        Assert.NotEqual(Page, page);

        var order = Assert.Single(await FetchAsync(page));

        Assert.Equal(shown is null ? "Kontrat Sokak 1, 9 kat 2 daire, Moda, İstanbul" : $"Kontrat Sokak 1, 9 kat 2 daire, {shown}, Moda, İstanbul", order.CustomerAddress);
        Assert.DoesNotContain("company", order.RawPayloadJson, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Assert.Single(await FetchAsync()).AddressParts, order.AddressParts);
    }

    /// <summary>Nothing is delivered to a workplace by the restaurant on these: the platform's courier, a pickup, a placeholder address.</summary>
    [Theory]
    [InlineData("GO", false, "Kontrat Sokak 1, 9 kat 2 daire", "")]
    [InlineData("STORE", true, "Kontrat Sokak 1, 9 kat 2 daire", "Kontrat Sokak 1, 9 kat 2 daire, Moda, İstanbul")]
    [InlineData("STORE", true, "Uber Eats Trendyol Go - Yemek", "")]
    [InlineData("STORE", false, "TGO Yemek", "")]
    public async Task Fetch_TheWorkplace_IsOnlyForAnAddressTheRestaurantDeliversTo(string deliveryType, bool storePickup, string address1, string expected)
    {
        var page = Page
            .Replace("\"company\": \"\"", "\"company\": \"Örnek Teknoloji\"", StringComparison.Ordinal)
            .Replace("\"deliveryType\": \"STORE\"", $"\"deliveryType\": \"{deliveryType}\"", StringComparison.Ordinal)
            .Replace("\"storePickupSelected\": false", $"\"storePickupSelected\": {(storePickup ? "true" : "false")}", StringComparison.Ordinal)
            .Replace("\"address1\": \"Kontrat Sokak 1, 9 kat 2 daire\"", $"\"address1\": \"{address1}\"", StringComparison.Ordinal);

        var order = Assert.Single(await FetchAsync(page));

        Assert.Equal(expected, order.CustomerAddress);
        Assert.DoesNotContain("rnek Teknoloji", JsonSerializer.Serialize(order), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fetch_AnOverlongWorkplace_IsCut()
    {
        var page = Page.Replace("\"company\": \"\"", $"\"company\": \"{new string('x', 5000)}\"", StringComparison.Ordinal);

        Assert.Equal($"Kontrat Sokak 1, 9 kat 2 daire, {new string('x', 200)}, Moda, İstanbul", Assert.Single(await FetchAsync(page)).CustomerAddress);
    }

    /// <summary>
    /// The documented Model 1 example (deliveryType STORE, the restaurant's courier; Get Order Packages, checked
    /// 2026-12-21): <c>addressDescription</c> holds the directions and <c>pinCode</c> the code to enter after dialling the
    /// call-centre number in <c>phone</c> (WAS-330).
    /// </summary>
    [Fact]
    public async Task Fetch_Model1_StoresTheDirectionsAndTheCallCode()
    {
        var page = Page
            .Replace("\"addressDescription\": \"\"", "\"addressDescription\": \"Kadıköy - ISA2\"", StringComparison.Ordinal)
            .Replace("\"pinCode\": \"19876543210\"", "\"pinCode\": \"900000557\"", StringComparison.Ordinal)
            .Replace("\"phone\": \"5000000000\"", "\"phone\": \"0212 000 00 00\"", StringComparison.Ordinal);
        Assert.Contains("Kadıköy - ISA2", page, StringComparison.Ordinal);

        var order = Assert.Single(await FetchAsync(page));

        Assert.Equal("Kontrat Sokak 1, 9 kat 2 daire, Moda, İstanbul", order.CustomerAddress);
        Assert.Equal("Kadıköy - ISA2", order.CustomerAddressDirections);
        Assert.Equal("900000557", order.CustomerCallCode);
        Assert.Equal("0212 000 00 00", order.CustomerPhone);
    }

    /// <summary>
    /// The documented Model 2 example (deliveryType GO, the platform's courier): every address field holds "TGO Yemek",
    /// the phone is the call centre and there is no pin code. No placeholder text reaches any field.
    /// </summary>
    [Fact]
    public async Task Fetch_Model2_StoresNoAddressNoDirectionsAndNoPlaceholder()
    {
        var page = Page
            .Replace("\"deliveryType\": \"STORE\"", "\"deliveryType\": \"GO\"", StringComparison.Ordinal)
            .Replace("\"address1\": \"Kontrat Sokak 1, 9 kat 2 daire\"", "\"address1\": \"TGO Yemek\"", StringComparison.Ordinal)
            .Replace("\"neighborhood\": \"Moda\"", "\"neighborhood\": \"TGO Yemek\"", StringComparison.Ordinal)
            .Replace("\"city\": \"İstanbul\"", "\"city\": \"TGO Yemek\"", StringComparison.Ordinal)
            .Replace("\"addressDescription\": \"\"", "\"addressDescription\": \"TGO Yemek\"", StringComparison.Ordinal)
            .Replace("\"phone\": \"5000000000\"", "\"phone\": \"0212 000 00 00\"", StringComparison.Ordinal)
            .Replace("\"pinCode\": \"19876543210\"", "\"pinCodeAbsent\": null", StringComparison.Ordinal);
        Assert.DoesNotContain("\"pinCode\"", page, StringComparison.Ordinal);

        var order = Assert.Single(await FetchAsync(page));

        Assert.Equal(string.Empty, order.CustomerAddress);
        Assert.Null(order.CustomerAddressDirections);
        Assert.Null(order.CustomerCallCode);
        Assert.Equal("0212 000 00 00", order.CustomerPhone);
        Assert.DoesNotContain("TGO Yemek", order.CustomerName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// deliveryType GO decides by itself: even real-looking address text is not stored for a platform-courier package,
    /// and its directions go with it. A placeholder directions text on a Model 1 package is no directions; the Model 2
    /// text the documentation names "Uber Eats Trendyol Go - Meal" is a placeholder too.
    /// </summary>
    [Theory]
    [InlineData("GO", "Kontrat Sokak 1, 9 kat 2 daire", "Arka kapı, 3. kat", "", null)]
    [InlineData("go", "Kontrat Sokak 1, 9 kat 2 daire", "Arka kapı, 3. kat", "", null)]
    [InlineData("STORE", "Kontrat Sokak 1, 9 kat 2 daire", "TGO Yemek", "Kontrat Sokak 1, 9 kat 2 daire, Moda, İstanbul", null)]
    [InlineData("STORE", "Kontrat Sokak 1, 9 kat 2 daire", " Uber Eats Trendyol Go - Meal ", "Kontrat Sokak 1, 9 kat 2 daire, Moda, İstanbul", null)]
    [InlineData("STORE", "Uber Eats Trendyol Go - Meal", "Arka kapı, 3. kat", "", null)]
    [InlineData("STORE", "Kontrat Sokak 1, 9 kat 2 daire", "  Arka kapı, 3. kat  ", "Kontrat Sokak 1, 9 kat 2 daire, Moda, İstanbul", "Arka kapı, 3. kat")]
    public async Task Fetch_DirectionsFollowTheAddress(
        string deliveryType, string address1, string addressDescription, string expectedAddress, string? expectedDirections)
    {
        var page = Page
            .Replace("\"deliveryType\": \"STORE\"", $"\"deliveryType\": \"{deliveryType}\"", StringComparison.Ordinal)
            .Replace("\"address1\": \"Kontrat Sokak 1, 9 kat 2 daire\"", $"\"address1\": \"{address1}\"", StringComparison.Ordinal)
            .Replace("\"addressDescription\": \"\"", $"\"addressDescription\": \"{addressDescription}\"", StringComparison.Ordinal);

        var order = Assert.Single(await FetchAsync(page));

        Assert.Equal(expectedAddress, order.CustomerAddress);
        Assert.Equal(expectedDirections, order.CustomerAddressDirections);
    }

    private const string UnitFields = "\"apartmentNumber\": \"TGO Yemek\", \"floor\": \"TGO Yemek\", \"doorNumber\": \"TGO Yemek\"";
    private const string LocationFields = "\"latitude\": \"40.98\", \"longitude\": \"29.03\"";
    private const string AreaFields = "\"neighborhoodId\": 1, \"neighborhood\": \"Moda\"";

    /// <summary>
    /// WAS-365, the documented Model 1 shape: the building, floor and flat are announced as "TGO Yemek" and address1 is one
    /// text that must not be split, so the order has its area, district, city, postcode and location, and no street. None
    /// of the newly read fields reaches the stored raw payload.
    /// </summary>
    [Fact]
    public async Task Fetch_Model1_StoresTheAreasAndTheLocation_AndNoPlaceholderPart()
    {
        var order = Assert.Single(await FetchAsync());

        Assert.Equal(
            ExternalAddressParts.From(area: "Moda", mainArea: "Kadıköy", city: "İstanbul", postcode: "34710", latitude: "40.98", longitude: "29.03"),
            order.AddressParts);
        Assert.Equal((40.98m, 29.03m), (order.AddressParts!.Latitude, order.AddressParts.Longitude));
        Assert.Equal("Kontrat Sokak 1, 9 kat 2 daire, Moda, İstanbul", order.CustomerAddress);
        foreach (var name in new[] { "latitude", "longitude", "apartmentNumber", "floor", "doorNumber", "district", "postalCode" })
            Assert.DoesNotContain($"\"{name}\"", order.RawPayloadJson, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Should the parts ever hold real values, as text or as numbers, they are stored; one that only contains a
    /// placeholder ("2TGO Yemek" is the documented example floor) is not.
    /// </summary>
    [Fact]
    public async Task Fetch_RealAddressParts_AreStored()
    {
        var all = Page
            .Replace(UnitFields, "\"apartmentNumber\": \"12A\", \"floor\": 3, \"doorNumber\": \" 8 \"", StringComparison.Ordinal)
            .Replace(LocationFields, "\"latitude\": 40.98, \"longitude\": 29.03", StringComparison.Ordinal);
        var parts = Assert.Single(await FetchAsync(all)).AddressParts!;
        Assert.Equal(("12A", "3", "8", 40.98m), (parts.Building, parts.Floor, parts.Flat, parts.Latitude));

        var some = Page
            .Replace(UnitFields, "\"apartmentNumber\": null, \"floor\": \"2TGO Yemek\", \"doorNumber\": \"8\"", StringComparison.Ordinal)
            .Replace("\"district\": \"Kadıköy\"", "\"district\": \"tgo yemek\"", StringComparison.Ordinal)
            .Replace(AreaFields, "\"neighborhood\": \"Uber Eats Trendyol Go - Meal\"", StringComparison.Ordinal);
        Assert.Equal(
            ExternalAddressParts.From(flat: "8", city: "İstanbul", postcode: "34710", latitude: "40.98", longitude: "29.03"),
            Assert.Single(await FetchAsync(some)).AddressParts);
    }

    /// <summary>A location that cannot be used, or a value of another shape, is dropped and never costs the page.</summary>
    [Theory]
    [InlineData("\"latitude\": \"TGO Yemek\", \"longitude\": \"TGO Yemek\"")]
    [InlineData("\"latitude\": \"0\", \"longitude\": \"0\"")]
    [InlineData("\"latitude\": 400, \"longitude\": 29.03")]
    [InlineData("\"latitude\": { \"value\": 1 }, \"longitude\": [29.03]")]
    [InlineData("\"latitude\": \"\\ud800\", \"longitude\": \"29.03\"")]
    [InlineData("\"longitude\": \"29.03\"")]
    public async Task Fetch_AnUnusableLocation_IsDropped(string location)
    {
        var order = Assert.Single(await FetchAsync(Page.Replace(LocationFields, location, StringComparison.Ordinal)));

        Assert.Equal(ExternalAddressParts.From(area: "Moda", mainArea: "Kadıköy", city: "İstanbul", postcode: "34710"), order.AddressParts);
        Assert.Equal(PackageId, order.ExternalOrderId);
    }

    /// <summary>
    /// A placeholder address, a package of the platform's courier and a pickup have no parts, even beside a location and
    /// parts that look real; neither has a package without an address.
    /// </summary>
    [Theory]
    [InlineData("STORE", false, "TGO Yemek")]
    [InlineData("GO", false, "Kontrat Sokak 1")]
    [InlineData(" go ", false, "Kontrat Sokak 1")]
    [InlineData("STORE", true, "Uber Eats Trendyol Go - Yemek")]
    [InlineData("STORE", true, "Kontrat Sokak 1")]
    public async Task Fetch_WithoutADeliveryAddress_HasNoAddressParts(string deliveryType, bool storePickup, string address1)
    {
        var page = Page
            .Replace("\"deliveryType\": \"STORE\"", $"\"deliveryType\": \"{deliveryType}\"", StringComparison.Ordinal)
            .Replace("\"storePickupSelected\": false", $"\"storePickupSelected\": {(storePickup ? "true" : "false")}", StringComparison.Ordinal)
            .Replace("\"address1\": \"Kontrat Sokak 1, 9 kat 2 daire\"", $"\"address1\": \"{address1}\"", StringComparison.Ordinal)
            .Replace(UnitFields, "\"apartmentNumber\": \"12\", \"floor\": \"3\", \"doorNumber\": \"8\"", StringComparison.Ordinal);
        Assert.Contains($"\"address1\": \"{address1}\"", page, StringComparison.Ordinal);

        var order = Assert.Single(await FetchAsync(page));

        Assert.Null(order.AddressParts);
        Assert.DoesNotContain("40.98", order.RawPayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fetch_WithoutAnAddressObject_HasNoAddressParts()
    {
        var order = Assert.Single(await FetchAsync(Page.Replace("\"address\": {", "\"address\": null, \"addressAbsent\": {", StringComparison.Ordinal)));

        Assert.Equal(string.Empty, order.CustomerAddress);
        Assert.Null(order.AddressParts);
    }

    /// <summary>
    /// The pin code is a string in the documented examples. A number is read as its digits; a code with a leading zero
    /// keeps it, in the order and in the stored raw payload; a placeholder or blank value is no code.
    /// </summary>
    [Theory]
    [InlineData("\"01234567\"", "01234567")]
    [InlineData("12345678", "12345678")]
    [InlineData("\" 12345678 \"", "12345678")]
    [InlineData("\"\"", null)]
    [InlineData("null", null)]
    [InlineData("\"TGO Yemek\"", null)]
    [InlineData("{ \"value\": 1 }", null)]
    public async Task Fetch_PinCode_IsReadAsText(string json, string? expected)
    {
        var page = Page.Replace("\"pinCode\": \"19876543210\"", $"\"pinCode\": {json}", StringComparison.Ordinal);

        var order = Assert.Single(await FetchAsync(page));

        Assert.Equal(expected, order.CustomerCallCode);
        if (expected == "01234567")
            Assert.Contains("\"pinCode\":\"01234567\"", order.RawPayloadJson, StringComparison.Ordinal);
    }

    /// <summary>
    /// WAS-353: the short <c>orderCode</c> is kept as text beside the order number, leading zeros included. A blank code
    /// is none, and one too long to be a short code is left out and logged by its length, never cut.
    /// </summary>
    [Theory]
    [InlineData("\"1E1\"", "1E1")]
    [InlineData("\"047\"", "047")]
    [InlineData("\"4D5AC\"", "4D5AC")]
    [InlineData("\"00a1b\"", "00a1b")]
    [InlineData("\" 1E1 \"", "1E1")]
    [InlineData("\"  \"", null)]
    [InlineData("null", null)]
    [InlineData("\"123456789012345678901234567890123\"", null)]
    public async Task Fetch_ShortOrderCode_IsKeptAsTextBesideTheNumber(string json, string? expected)
    {
        var page = Page.Replace("\"orderCode\": \"4D5AC\"", $"\"orderCode\": {json}", StringComparison.Ordinal);

        var order = Assert.Single(await FetchAsync(page));

        Assert.Equal(expected, order.ShortOrderCode);
        Assert.Equal("9876543210", order.ExternalOrderCode);
        Assert.Equal(json.Length > 32, _clientLog.Entries.Any(e => e.Message.Contains("order code ignored", StringComparison.Ordinal)));
    }

    /// <summary>
    /// WAS-318: who takes the package to the customer. An in-store pickup is the customer's whatever <c>deliveryType</c>
    /// says (stage check, 2026-12-19: a pickup shows <c>STORE</c>); otherwise <c>GO</c> is the platform's courier and
    /// <c>STORE</c> the restaurant's. Anything else is unknown. The stored raw payload keeps both fields.
    /// </summary>
    [Theory]
    [InlineData("\"GO\"", "false", ProviderFulfillmentMode.PlatformCourier)]
    [InlineData("\"STORE\"", "false", ProviderFulfillmentMode.RestaurantCourier)]
    [InlineData("\"STORE\"", "true", ProviderFulfillmentMode.CustomerPickup)]
    [InlineData("\"GO\"", "true", ProviderFulfillmentMode.CustomerPickup)]
    [InlineData("\" go \"", "null", ProviderFulfillmentMode.PlatformCourier)]
    [InlineData("\"DRONE\"", "false", null)]
    [InlineData("null", "null", null)]
    public async Task Fetch_ReadsWhoDeliversThePackage(string deliveryTypeJson, string storePickupJson, ProviderFulfillmentMode? expected)
    {
        var page = Page
            .Replace("\"deliveryType\": \"STORE\"", $"\"deliveryType\": {deliveryTypeJson}", StringComparison.Ordinal)
            .Replace("\"storePickupSelected\": false", $"\"storePickupSelected\": {storePickupJson}", StringComparison.Ordinal);

        var order = Assert.Single(await FetchAsync(page));

        Assert.Equal(expected, order.FulfillmentMode);
        Assert.Equal(storePickupJson == "true", order.RawPayloadJson.Contains("\"storePickupSelected\":true", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Fetch_PackageWithoutDeliveryFields_LeavesTheModeUnknown()
    {
        var page = Page
            .Replace("\"deliveryType\": \"STORE\",", string.Empty, StringComparison.Ordinal)
            .Replace("\"storePickupSelected\": false,", string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("deliveryType", page, StringComparison.Ordinal);

        var order = Assert.Single(await FetchAsync(page));

        Assert.Null(order.FulfillmentMode);
        Assert.DoesNotContain("deliveryType", order.RawPayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain("storePickupSelected", order.RawPayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fetch_ReadsTheReportedSupplierAndStoreAsText()
    {
        var order = Assert.Single(await FetchAsync());

        // Numbers in the documented model; ingestion compares them with the connection (WAS-18).
        Assert.Equal(Supplier, order.ProviderSupplierId);
        Assert.Equal(Store, order.ProviderStoreId);
    }

    [Theory]
    [InlineData("\"900001\"", "\" 900002 \"", Supplier, Store)]
    [InlineData("null", "{ \"id\": 900002 }", null, null)]
    [InlineData("[900001]", "\"\"", null, null)]
    // Digits with a leading zero are a valid JSON string but not a valid JSON number: the stored raw payload must not
    // write them back as one.
    [InlineData("\"00123\"", "\"0900002\"", "00123", "0900002")]
    [InlineData("\"0\"", "\"-12\"", "0", "-12")]
    public async Task Fetch_IdentifiersOfAnotherJsonShape_DoNotFailThePage(string supplierJson, string storeJson, string? supplier, string? store)
    {
        var page = Page
            .Replace($"\"supplierId\": {Supplier},", $"\"supplierId\": {supplierJson},", StringComparison.Ordinal)
            .Replace($"\"storeId\": {Store},", $"\"storeId\": {storeJson},", StringComparison.Ordinal);
        Assert.NotEqual(Page, page);

        var order = Assert.Single(await FetchAsync(page));

        Assert.Equal(PackageId, order.ExternalOrderId);
        Assert.Equal(supplier, order.ProviderSupplierId);
        Assert.Equal(store, order.ProviderStoreId);
    }

    [Fact]
    public async Task Fetch_PackageWithoutSupplierOrStore_LeavesThemUnknown()
    {
        var page = Page
            .Replace($"\"supplierId\": {Supplier},", "", StringComparison.Ordinal)
            .Replace($"\"storeId\": {Store},", "", StringComparison.Ordinal);

        var order = Assert.Single(await FetchAsync(page));

        Assert.Null(order.ProviderSupplierId);
        Assert.Null(order.ProviderStoreId);
    }

    [Fact]
    public async Task Fetch_LogsNoCredentialsOrCustomerData()
    {
        await FetchAsync();

        string[] forbidden = [ApiKey, ApiSecret, ExecutorEmail, "Deneme", "Musteri", "5000000000", "Kontrat Sokak", "Zile basmayın"];
        foreach (var entry in _clientLog.Entries)
        {
            var text = entry.Message + "\n" + entry.Exception;
            foreach (var value in forbidden)
                Assert.DoesNotContain(value, text, StringComparison.Ordinal);
        }
    }

    // WAS-200. The Meal packages documentation shows cancelInfo only as null; the populated object below has the shape of
    // the Meal webhook payloads. Documented shape only: no real cancelled package has been inspected.
    [Theory]
    [InlineData("""{ "reasonCode": 604, "reason": "Sentetik serbest metin" }""", 604)]
    [InlineData("""{ "reason": "Sentetik serbest metin" }""", null)]
    [InlineData("""{ "reasonCode": null, "reason": "Sentetik serbest metin" }""", null)]
    [InlineData("""{ "reasonCode": "604" }""", null)]
    [InlineData("""{ "reasonCode": 604.5 }""", null)]
    [InlineData("""{ "reasonCode": 99999999999 }""", null)]
    [InlineData("""{ "reasonCode": { "value": 604 } }""", null)]
    [InlineData("""{ "reasonCode": [604] }""", null)]
    [InlineData("null", null)]
    [InlineData("604", null)]
    [InlineData("\"Sentetik serbest metin\"", null)]
    [InlineData("[]", null)]
    [InlineData("true", null)]
    public async Task CancelInfo_YieldsOnlyAWellFormedCode_AndNeverFailsThePage(string cancelInfo, int? expected)
    {
        var page = Page.Replace("\"cancelInfo\": null", $"\"cancelInfo\": {cancelInfo}", StringComparison.Ordinal);
        Assert.Contains($"\"cancelInfo\": {cancelInfo}", page, StringComparison.Ordinal);

        var order = Assert.Single(await FetchAsync(page));

        Assert.Equal(expected, order.ProviderCancellationReasonCode);
        Assert.DoesNotContain("Sentetik", order.RawPayloadJson, StringComparison.Ordinal);
        if (expected is { } code)
            Assert.Contains($"\"cancelInfo\":{{\"reasonCode\":{code}}}", order.RawPayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancelInfo_Absent_ReadsAsNoCode()
    {
        var page = Page.Replace("\"cancelInfo\": null,", string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("cancelInfo", page, StringComparison.Ordinal);

        var order = Assert.Single(await FetchAsync(page));

        Assert.Null(order.ProviderCancellationReasonCode);
        Assert.DoesNotContain("cancelInfo", order.RawPayloadJson, StringComparison.Ordinal);
    }

    // WAS-357. The documentation shows the courier fields only empty; the filled values below follow its description. When
    // Trendyol GO fills them has not been seen.
    private const long CourierFrom = 1792142640000;
    private const long CourierTo = 1792142940000;

    private static string PageWithCourier(string deliveryType, string state, string from, string to, bool pickup = false)
    {
        var page = Page
            .Replace("\"deliveryType\": \"STORE\"", $"\"deliveryType\": \"{deliveryType}\"", StringComparison.Ordinal)
            .Replace("\"storePickupSelected\": false", $"\"storePickupSelected\": {(pickup ? "true" : "false")}", StringComparison.Ordinal)
            .Replace("\"pickupEtaState\": \"\"", $"\"pickupEtaState\": {state}", StringComparison.Ordinal)
            .Replace("\"estimatedPickupTimeMin\": 0", $"\"estimatedPickupTimeMin\": {from}", StringComparison.Ordinal)
            .Replace("\"estimatedPickupTimeMax\": 0", $"\"estimatedPickupTimeMax\": {to}", StringComparison.Ordinal);
        Assert.Contains($"\"pickupEtaState\": {state}", page, StringComparison.Ordinal);
        Assert.Contains($"\"estimatedPickupTimeMax\": {to}", page, StringComparison.Ordinal);
        return page;
    }

    [Theory]
    [InlineData("\"SUCCESS\"")]
    [InlineData("\" success \"")]
    public async Task CourierArrival_IsTheEstimateOfThePlatformsCourier(string state)
    {
        var order = Assert.Single(await FetchAsync(PageWithCourier("GO", state, $"{CourierFrom}", $"{CourierTo}")));

        Assert.Equal(
            new ProviderCourierArrival(
                ProviderCourierArrivalState.Estimated,
                DateTimeOffset.FromUnixTimeMilliseconds(CourierFrom).UtcDateTime,
                DateTimeOffset.FromUnixTimeMilliseconds(CourierTo).UtcDateTime),
            order.CourierArrival);
        Assert.Contains($"\"estimatedPickupTimeMin\":{CourierFrom}", order.RawPayloadJson, StringComparison.Ordinal);
        Assert.Empty(CourierWarnings());
    }

    /// <summary>FAILED has no times, whatever the package still holds in them.</summary>
    [Theory]
    [InlineData("0", "0")]
    [InlineData("1792142640000", "1792142940000")]
    public async Task CourierArrival_SaysThatNoCourierIsAssigned(string from, string to)
    {
        var order = Assert.Single(await FetchAsync(PageWithCourier("GO", "\"FAILED\"", from, to)));

        Assert.Equal(new ProviderCourierArrival(ProviderCourierArrivalState.NotAssigned), order.CourierArrival);
    }

    /// <summary>The documented empty values, and shapes nobody documented, are no estimate and never fail the page.</summary>
    [Theory]
    [InlineData("\"\"", "0", "0")]
    [InlineData("null", "null", "null")]
    [InlineData("\"\"", "1792142640000", "1792142940000")]
    [InlineData("\"SUCCESS\"", "0", "0")]
    [InlineData("\"SUCCESS\"", "0", "1792142940000")]
    [InlineData("\"SUCCESS\"", "1792142640000", "0")]
    [InlineData("\"SUCCESS\"", "1792142940000", "1792142640000")]
    [InlineData("\"SUCCESS\"", "\"1792142640000\"", "1792142940000")]
    [InlineData("\"SUCCESS\"", "1792142640000.5", "1e30")]
    [InlineData("\"SUCCESS\"", "{ \"at\": 1 }", "[]")]
    [InlineData("{ \"value\": \"SUCCESS\" }", "1792142640000", "1792142940000")]
    public async Task CourierArrival_WithoutAUsableEstimate_IsNone(string state, string from, string to)
    {
        var order = Assert.Single(await FetchAsync(PageWithCourier("GO", state, from, to)));

        Assert.Null(order.CourierArrival);
        Assert.Equal(320m, order.Total);
        Assert.Empty(CourierWarnings());
    }

    [Fact]
    public async Task CourierArrival_WithAnUnknownState_IsNone_AndLogsTheStateAlone()
    {
        var order = Assert.Single(await FetchAsync(PageWithCourier("GO", "\"SEARCHING\"", $"{CourierFrom}", $"{CourierTo}")));

        Assert.Null(order.CourierArrival);
        Assert.EndsWith("State=SEARCHING", Assert.Single(CourierWarnings()), StringComparison.Ordinal);
    }

    /// <summary>The restaurant's own courier, a pickup (also of a GO seller) and an unknown mode have no platform courier.</summary>
    [Theory]
    [InlineData("STORE", false)]
    [InlineData("GO", true)]
    [InlineData("OTHER", false)]
    public async Task CourierArrival_IsOnlyForThePlatformsCourier(string deliveryType, bool pickup)
    {
        foreach (var state in new[] { "\"SUCCESS\"", "\"FAILED\"" })
        {
            var order = Assert.Single(await FetchAsync(PageWithCourier(deliveryType, state, $"{CourierFrom}", $"{CourierTo}", pickup)));
            Assert.Null(order.CourierArrival);
        }
    }

    /// <summary>WAS-376: only a JSON true says that the courier is near; it then replaces the estimate and a missing courier.</summary>
    [Theory]
    [InlineData("true", "SUCCESS", "GO", ProviderCourierArrivalState.Nearby)]
    [InlineData("true", "FAILED", "GO", ProviderCourierArrivalState.Nearby)]
    [InlineData("true", "", "GO", ProviderCourierArrivalState.Nearby)]
    [InlineData("true", "SUCCESS", "STORE", null)]
    [InlineData("false", "SUCCESS", "GO", ProviderCourierArrivalState.Estimated)]
    [InlineData("null", "", "GO", null)]
    [InlineData("\"true\"", "", "GO", null)]
    [InlineData("1", "", "GO", null)]
    [InlineData("{ \"near\": true }", "", "GO", null)]
    public async Task CourierNearby_OnlyAClearTrueCounts(string nearby, string state, string deliveryType, ProviderCourierArrivalState? expected)
    {
        var page = PageWithCourier(deliveryType, $"\"{state}\"", $"{CourierFrom}", $"{CourierTo}")
            .Replace("\"isCourierNearby\": false", $"\"isCourierNearby\": {nearby}", StringComparison.Ordinal);
        Assert.Contains($"\"isCourierNearby\": {nearby}", page, StringComparison.Ordinal);

        var order = Assert.Single(await FetchAsync(page));

        Assert.Equal(expected, order.CourierArrival?.State);
        if (expected == ProviderCourierArrivalState.Nearby)
            Assert.Equal(new ProviderCourierArrival(ProviderCourierArrivalState.Nearby), order.CourierArrival);
        Assert.Equal(nearby == "true", order.RawPayloadJson.Contains("isCourierNearby", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CourierArrival_Empty_LeavesTheStoredPayloadAsBefore()
    {
        var order = Assert.Single(await FetchAsync());

        Assert.Null(order.CourierArrival);
        foreach (var name in new[] { "pickupEtaState", "estimatedPickupTimeMin", "estimatedPickupTimeMax" })
            Assert.DoesNotContain(name, order.RawPayloadJson, StringComparison.Ordinal);
    }

    private IEnumerable<string> CourierWarnings() =>
        _clientLog.Entries.Select(e => e.Message).Where(m => m.Contains("courier assignment", StringComparison.Ordinal));

    private async Task<IReadOnlyCollection<ExternalOrderDto>> FetchAsync(string? page = null)
    {
        var handler = new DelegateHandler(request =>
        {
            _requests.Add(request);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page ?? Page, Encoding.UTF8, "application/json") };
        });
        var options = new TrendyolGoOptions { AgentName = AgentName, BaseUrl = "https://stageapi.tgoapis.com" };
        var client = new TrendyolGoFoodPlatformClient(
            new HttpClient(handler) { BaseAddress = new Uri(options.BaseUrl) },
            Options.Create(options),
                        new TrendyolGoDeploymentApiRouter(),
            _clientLog,
            new LimiterClock().Limiter(),
            TimeProvider.System);

        var connection = new PlatformConnection
        {
            Platform = FoodPlatform.TrendyolYemek,
            SupplierId = Supplier,
            StoreId = Store,
            ExecutorEmail = ExecutorEmail,
            EncryptedApiKey = ApiKey,
            EncryptedApiSecret = ApiSecret
        };

        return await client.FetchOrdersAsync(
            connection.AsProviderContext(),
            new OrderFetchWindow(WindowEnd.AddHours(-1), WindowEnd),
            TestContext.Current.CancellationToken);
    }
}
