using System.Net;
using System.Text.Json;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Reports;

/// <summary>
/// The Api's order answers over HTTP (WAS-359): the dashboard summary, today, the order list and one order each carry
/// the restaurant's own number (WAS-358), and an order stored without one has null, never a replacement. The fields that
/// were there before keep their names and their order. The real queries run over the tenant's stored orders; only the
/// day's totals are replaced (<see cref="OrderReportApiFilterTests.RecordingReports"/>), which SQLite cannot sum.
/// </summary>
public sealed class ApiOrderNumberTests(ApiOrderNumberTests.SeededApi api) : IClassFixture<ApiOrderNumberTests.SeededApi>
{
    private static readonly string[] ListItemFields =
    [
        "id", "platform", "externalOrderId", "customerName", "totalAmount", "internalStatus", "platformStatus",
        "createdAtPlatform", "receivedAt", "orderedAt", "waslaOrderNumber"
    ];

    [Fact]
    public async Task DashboardSummary_CarriesTheOwnNumber()
    {
        var orders = await OrdersAsync("/api/dashboard/summary", "recentOrders");

        AssertNumbers(orders);
        Assert.Equal(
            [api.Numbered.ExternalOrderCode, api.Numberless.ExternalOrderCode],
            orders.Select(o => o.GetProperty("externalOrderCode").GetString()));
        Assert.All(orders, o => Assert.Equal(
            ["id", "platform", "externalOrderCode", "waslaOrderNumber", "internalStatus", "customerName", "totalAmount", "createdAtPlatform", "orderedAt"],
            Fields(o)));
    }

    [Theory]
    [InlineData("/api/dashboard/today", "recentOrders")]
    [InlineData("/api/orders", "items")]
    public async Task TodayAndTheOrderList_CarryTheOwnNumber(string path, string list)
    {
        var orders = await OrdersAsync(path, list);

        AssertNumbers(orders);
        Assert.All(orders, o => Assert.Equal(ListItemFields, Fields(o)));
    }

    [Fact]
    public async Task OneOrder_CarriesTheOwnNumber()
    {
        var numbered = await GetAsync($"/api/orders/{api.Numbered.Id}");
        var numberless = await GetAsync($"/api/orders/{api.Numberless.Id}");

        AssertNumbers([numbered, numberless]);
        Assert.All([numbered, numberless], o => Assert.Equal(
            [
                "id", "platform", "externalOrderId", "customerName", "totalAmount", "deliveryFee", "serviceFee", "paymentMethod",
                "paymentStatus", "internalStatus", "platformStatus", "createdAtPlatform", "receivedAt", "acceptedAt", "deliveredAt",
                "cancelledAt", "items", "orderedAt", "platformModifiedAt", "waslaOrderNumber", "mealCardBrand", "mealCardForm"
            ],
            Fields(o)));
    }

    /// <summary>A meal card at the door is a method of its own with its brand and form; any other order has neither (WAS-354).</summary>
    [Fact]
    public async Task OneOrder_NamesItsMealCard()
    {
        string?[] Payment(JsonElement order) => [.. new[] { "paymentMethod", "mealCardBrand", "mealCardForm" }.Select(name => order.GetProperty(name).GetString())];

        Assert.Equal(["MealCard", "Multinet", "Card"], Payment(await GetAsync($"/api/orders/{api.Numbered.Id}")));
        Assert.Equal([api.Numberless.PaymentMethod.ToString(), null, null], Payment(await GetAsync($"/api/orders/{api.Numberless.Id}")));
    }

    /// <summary>The numbered order, then the one without a number: newest first, as every list answers.</summary>
    private void AssertNumbers(IReadOnlyList<JsonElement> orders)
    {
        Assert.Equal([api.Numbered.Id, api.Numberless.Id], orders.Select(o => o.GetProperty("id").GetGuid()));
        Assert.Equal(47, orders[0].GetProperty("waslaOrderNumber").GetInt32());
        Assert.Equal(JsonValueKind.Null, orders[1].GetProperty("waslaOrderNumber").ValueKind);
    }

    private static IEnumerable<string> Fields(JsonElement order) => order.EnumerateObject().Select(p => p.Name);

    private async Task<IReadOnlyList<JsonElement>> OrdersAsync(string path, string list) =>
        (await GetAsync(path)).GetProperty(list).EnumerateArray().ToList();

    private async Task<JsonElement> GetAsync(string path)
    {
        using var response = await api.Hosts.Api.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: expected 200, got {(int)response.StatusCode} {body}");
        using var json = JsonDocument.Parse(body);
        return json.RootElement.Clone();
    }

    /// <summary>The Api with two stored orders, the newer one numbered.</summary>
    public sealed class SeededApi : IAsyncLifetime
    {
        public OrderReportApiFilterTests.ApiHosts Hosts { get; } = new();

        public Order Numbered { get; } = TenantSeed.Order(DateTime.UtcNow.AddMinutes(-5), OrderStatus.New, "TEST-NUMBERED");

        public Order Numberless { get; } = TenantSeed.Order(DateTime.UtcNow.AddMinutes(-10), OrderStatus.New, "TEST-NUMBERLESS");

        public async ValueTask InitializeAsync()
        {
            await Hosts.InitializeAsync();
            Numbered.WaslaOrderNumber = 47;
            Numbered.WaslaOrderNumberSequence = 0;
            Numbered.PaymentMethod = PaymentMethod.MealCard;
            Numbered.MealCardBrand = MealCardBrand.Multinet;
            Numbered.MealCardForm = MealCardForm.Card;
            Hosts.SeedOrders(Numbered, Numberless);
        }

        public ValueTask DisposeAsync() => Hosts.DisposeAsync();
    }
}
