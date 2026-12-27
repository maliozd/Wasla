using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Platform.TrendyolGo;
using Wasla.UnitTests.Diagnostics;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// How the real Trendyol GO client reads <c>payment</c> (WAS-354): every on-delivery type that Get Order Packages lists
/// (developers.tgoapps.com, read again on 2026-12-27), the online ones, and values it does not list. Synthetic packages of
/// the documented shape; no real meal card order has been seen.
/// </summary>
public sealed class TrendyolGoPaymentMappingTests
{
    private readonly CollectingLogger<TrendyolGoFoodPlatformClient> _log = new();

    [Theory]
    [InlineData("CARD", ProviderPaymentMethod.CreditCard, null, null)]
    [InlineData("CASH", ProviderPaymentMethod.Cash, null, null)]
    [InlineData("SODEXO_CARD", ProviderPaymentMethod.MealCard, ProviderMealCardBrand.Pluxee, ProviderMealCardForm.Card)]
    [InlineData("SODEXO_CODE", ProviderPaymentMethod.MealCard, ProviderMealCardBrand.Pluxee, ProviderMealCardForm.Code)]
    [InlineData("MULTINET_CARD", ProviderPaymentMethod.MealCard, ProviderMealCardBrand.Multinet, ProviderMealCardForm.Card)]
    [InlineData("MULTINET_CODE", ProviderPaymentMethod.MealCard, ProviderMealCardBrand.Multinet, ProviderMealCardForm.Code)]
    [InlineData("EDENRED_CARD", ProviderPaymentMethod.MealCard, ProviderMealCardBrand.Edenred, ProviderMealCardForm.Card)]
    [InlineData("EDENRED_CODE", ProviderPaymentMethod.MealCard, ProviderMealCardBrand.Edenred, ProviderMealCardForm.Code)]
    [InlineData("SETCARD_CARD", ProviderPaymentMethod.MealCard, ProviderMealCardBrand.Setcard, ProviderMealCardForm.Card)]
    [InlineData("SETCARD_CODE", ProviderPaymentMethod.MealCard, ProviderMealCardBrand.Setcard, ProviderMealCardForm.Code)]
    [InlineData("METROPOL_CARD", ProviderPaymentMethod.MealCard, ProviderMealCardBrand.MetropolCard, ProviderMealCardForm.Card)]
    [InlineData("METROPOL_CODE", ProviderPaymentMethod.MealCard, ProviderMealCardBrand.MetropolCard, ProviderMealCardForm.Code)]
    [InlineData("TOKENFLEX_MOBILE", ProviderPaymentMethod.MealCard, ProviderMealCardBrand.Tokenflex, ProviderMealCardForm.Mobile)]
    [InlineData("TOKENFLEX_CODE", ProviderPaymentMethod.MealCard, ProviderMealCardBrand.Tokenflex, ProviderMealCardForm.Code)]
    [InlineData("PAYEKART_CARD", ProviderPaymentMethod.MealCard, ProviderMealCardBrand.Paye, ProviderMealCardForm.Card)]
    [InlineData("PAYEKART_CODE", ProviderPaymentMethod.MealCard, ProviderMealCardBrand.Paye, ProviderMealCardForm.Code)]
    [InlineData("IWALLET_CODE", ProviderPaymentMethod.MealCard, ProviderMealCardBrand.IWallet, ProviderMealCardForm.Code)]
    public async Task EveryDocumentedOnDeliveryType_KeepsItsCard_AndIsNotPaidYet(
        string type, ProviderPaymentMethod method, ProviderMealCardBrand? brand, ProviderMealCardForm? form)
    {
        var order = Assert.Single(await FetchAsync(OnDelivery($"\"{type}\"")));

        Assert.Equal((method, ProviderPaymentStatus.Pending), (order.PaymentMethod, order.PaymentStatus));
        Assert.Equal(brand is null ? null : new ProviderMealCard(brand.Value, form), order.MealCard);
        Assert.Empty(Warnings());
    }

    [Theory]
    [InlineData("""{ "paymentType": "PAY_WITH_CARD", "mealCard": null, "onDelivery": null }""", null)]
    // The webhook page shows a card payment with a filled mealCard object: the payment type decides.
    [InlineData("""{ "paymentType": "PAY_WITH_CARD", "mealCard": { "cardSourceType": "MULTINET" }, "onDelivery": { "paymentType": "CASH" } }""", null)]
    [InlineData("""{ "paymentType": "PAY_WITH_MEAL_CARD", "mealCard": { "cardSourceType": "PLUXEE" } }""", ProviderMealCardBrand.Pluxee)]
    [InlineData("""{ "paymentType": "PAY_WITH_MEAL_CARD", "mealCard": { "cardSourceType": "SODEXO" } }""", ProviderMealCardBrand.Pluxee)]
    [InlineData("""{ "paymentType": "PAY_WITH_MEAL_CARD", "mealCard": { "cardSourceType": " multinet " } }""", ProviderMealCardBrand.Multinet)]
    [InlineData("""{ "paymentType": "PAY_WITH_MEAL_CARD", "mealCard": { "cardSourceType": "EDENRED" } }""", ProviderMealCardBrand.Edenred)]
    [InlineData("""{ "paymentType": "PAY_WITH_MEAL_CARD", "mealCard": null }""", null)]
    public async Task AnOnlinePayment_StaysPaid_AndNamesAKnownCardOnly(string payment, ProviderMealCardBrand? brand)
    {
        var order = Assert.Single(await FetchAsync(payment));

        Assert.Equal((ProviderPaymentMethod.OnlinePayment, ProviderPaymentStatus.Paid), (order.PaymentMethod, order.PaymentStatus));
        Assert.Equal(brand is null ? null : new ProviderMealCard(brand.Value), order.MealCard);
        Assert.Empty(Warnings());
    }

    /// <summary>
    /// The import goes on, the method (or the brand) is unknown, and the log has the value alone: no order, customer or
    /// amount, and never more of it than a type can be long.
    /// </summary>
    [Theory]
    [InlineData("""{ "paymentType": "PAY_WITH_ON_DELIVERY", "onDelivery": { "paymentType": "NEWCARD_CARD" } }""", ProviderPaymentMethod.Unknown, ProviderPaymentStatus.Pending, "NEWCARD_CARD")]
    [InlineData("""{ "paymentType": "PAY_WITH_ON_DELIVERY", "onDelivery": { "paymentType": 7 } }""", ProviderPaymentMethod.Unknown, ProviderPaymentStatus.Pending, "7")]
    [InlineData("""{ "paymentType": "PAY_WITH_MEAL_CARD", "mealCard": { "cardSourceType": "NEWCARD" } }""", ProviderPaymentMethod.OnlinePayment, ProviderPaymentStatus.Paid, "NEWCARD")]
    [InlineData("""{ "paymentType": "PAY_WITH_POINTS" }""", ProviderPaymentMethod.Unknown, ProviderPaymentStatus.Unknown, "PAY_WITH_POINTS")]
    [InlineData("""{ "paymentType": "PAY_WITH_ON_DELIVERY", "onDelivery": { "paymentType": "XXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXX" } }""", ProviderPaymentMethod.Unknown, ProviderPaymentStatus.Pending, "XXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXX")]
    public async Task AnUnlistedValue_NeverFailsTheImport_AndIsLoggedAlone(string payment, ProviderPaymentMethod method, ProviderPaymentStatus status, string logged)
    {
        var order = Assert.Single(await FetchAsync(payment));

        Assert.Equal((method, status), (order.PaymentMethod, order.PaymentStatus));
        Assert.Null(order.MealCard);
        var warning = Assert.Single(Warnings());
        Assert.EndsWith($"Value={logged}", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("pkg-1", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("Deneme", warning, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{ }")]
    [InlineData("""{ "paymentType": "" }""")]
    public async Task AMissingPayment_IsUnknown_AndLogsNothing(string payment)
    {
        var order = Assert.Single(await FetchAsync(payment));

        Assert.Equal((ProviderPaymentMethod.Unknown, ProviderPaymentStatus.Unknown), (order.PaymentMethod, order.PaymentStatus));
        Assert.Empty(Warnings());
    }

    private static string OnDelivery(string type) =>
        $$"""{ "paymentType": "PAY_WITH_ON_DELIVERY", "mealCard": null, "onDelivery": { "paymentType": {{type}} } }""";

    private IEnumerable<string> Warnings() => _log.Entries.Where(e => e.Level >= LogLevel.Warning).Select(e => e.Message);

    private Task<IReadOnlyCollection<ExternalOrderDto>> FetchAsync(string payment) => TrendyolGoClientFetch.PackagesAsync(
        _log,
        $$"""
        {
          "id": "pkg-1", "orderNumber": "9876543210", "deliveryType": "STORE", "packageStatus": "Created", "totalPrice": 100,
          "customer": { "firstName": "Deneme", "lastName": "Musteri" }, "payment": {{payment}},
          "lines": [ { "name": "Kontrat Menü", "unitSellingPrice": 100, "items": [ { "packageItemId": "1", "lineItemId": 1, "isCancelled": false } ] } ]
        }
        """);
}

/// <summary>The real Trendyol GO client against one packages page with the given packages; nothing leaves the process.</summary>
internal static class TrendyolGoClientFetch
{
    private static readonly DateTime WindowEnd = new(2026, 10, 16, 9, 0, 0, DateTimeKind.Utc);

    public static async Task<IReadOnlyCollection<ExternalOrderDto>> PackagesAsync(ILogger<TrendyolGoFoodPlatformClient> log, params string[] packages)
    {
        var page = $$"""{ "page": 0, "size": 50, "totalPages": 1, "totalCount": {{packages.Length}}, "content": [ {{string.Join(',', packages)}} ] }""";
        using (JsonDocument.Parse(page)) { }

        var handler = new DelegateHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page, Encoding.UTF8, "application/json") });
        var options = new TrendyolGoOptions { AgentName = "WaslaTest", BaseUrl = "https://stageapi.tgoapis.com" };
        var client = new TrendyolGoFoodPlatformClient(
            new HttpClient(handler) { BaseAddress = new Uri(options.BaseUrl) },
            Options.Create(options), new TrendyolGoDeploymentApiRouter(), log, new LimiterClock().Limiter(), TimeProvider.System);
        var connection = new PlatformConnection
        {
            Platform = FoodPlatform.TrendyolYemek, SupplierId = "900001", StoreId = "900002", ExecutorEmail = "executor@example.invalid",
            EncryptedApiKey = "fake-key", EncryptedApiSecret = "fake-secret"
        };

        return await client.FetchOrdersAsync(
            connection.AsProviderContext(), new OrderFetchWindow(WindowEnd.AddHours(-1), WindowEnd), TestContext.Current.CancellationToken);
    }
}
