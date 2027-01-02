using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>The customer's pages under a restaurant's address (WAS-416, WAS-418, WAS-419), without signing in, through the real pipeline.</summary>
public sealed class StorefrontWebTests : IAsyncLifetime
{
    private TenantSessionWebHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _host = await TenantSessionWebHost.StartAsync(configuration: OwnChannelTestKit.Released);
        await OwnChannelTestKit.OpenAsync(_host, _host.AlphaId);
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task ACustomer_SeesTheMenu_SendsAnOrder_AndFollowsIt()
    {
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);

        var page = await client.GetAsync("/order");
        var html = WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("no-store", page.Headers.CacheControl!.ToString());
        Assert.Contains("Karışık Pizza", html);
        Assert.Contains(OwnChannelTestKit.NoticeUrl, html);
        Assert.Contains("value=\"Kurgu Mahallesi\"", html);
        Assert.DoesNotContain("OwnChannel.Store.", html);

        var response = await SubmitAsync(client, Order());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var statusUrl = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("statusUrl").GetString()!;
        Assert.StartsWith("/order/status#", statusUrl);
        var key = statusUrl.Split('#')[1];

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/order/status")).StatusCode);
        var waiting = await StatusAsync(client, key);
        Assert.Contains("data-state=\"New\" data-ended=\"false\"", waiting);
        Assert.Contains("Waiting for the restaurant's answer.", waiting);
        await ChangeOrderAsync(OrderStatus.ReadyForPickup);
        var ready = await StatusAsync(client, key);
        Assert.Contains("ready to pick up", ready);
        Assert.DoesNotContain("Deneme Müşteri", ready);
        Assert.DoesNotContain("5320000001", ready);
        await ChangeOrderAsync(OrderStatus.Cancelled);
        Assert.Contains("data-state=\"Cancelled\" data-ended=\"true\"", await StatusAsync(client, key));

        // The reason the restaurant chose, in the words meant for the customer.
        await using (var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct))
            await db.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.CancellationOrigin, OrderCancellationOrigin.OperatorRejected).SetProperty(o => o.CancellationReasonPlatform, FoodPlatform.OwnChannel).SetProperty(o => o.CancellationReasonCode, 2), Ct);
        Assert.Contains("A product in your order is not available right now.", await StatusAsync(client, key));

        // Nobody answered in time (WAS-417).
        await using (var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct))
            await db.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.CancellationOrigin, OrderCancellationOrigin.NotAnswered).SetProperty(o => o.CancellationReasonPlatform, (FoodPlatform?)null).SetProperty(o => o.CancellationReasonCode, (int?)null), Ct);
        Assert.Contains("The restaurant did not answer your order in time.", await StatusAsync(client, key));
    }

    /// <summary>The page's own words for the choices, and a number in the browser's JSON, arrive as they were meant.</summary>
    [Fact]
    public async Task ADelivery_FromThePage_IsStoredWithItsAddress()
    {
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);

        Assert.Equal(HttpStatusCode.OK, (await SubmitAsync(client, Order(mode: "delivery", total: 385.00m))).StatusCode);

        await using var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct);
        var order = await db.Orders.AsNoTracking().SingleAsync(Ct);
        Assert.Equal((OrderFulfillmentMode.RestaurantCourier, PaymentMethod.CreditCard, 385m, "Deneme Sokak 5, Kurgu Mahallesi"),
            (order.FulfillmentMode, order.PaymentMethod, order.TotalAmount, order.CustomerAddress));
    }

    /// <summary>WAS-410: only the ticked brands are on the page, and what the customer chose and typed there arrives.</summary>
    [Fact]
    public async Task TheMealCard_AndTheCash_FromThePage()
    {
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        Assert.DoesNotContain("value=\"mealcard\"", await (await client.GetAsync("/order")).Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        await using (var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct))
            await db.OwnChannelSettings.ExecuteUpdateAsync(s => s.SetProperty(o => o.MealCards, "4,2"), Ct);

        var page = await (await client.GetAsync("/order")).Content.ReadAsStringAsync(Ct);
        Assert.Contains("value=\"mealcard\"", page, StringComparison.Ordinal);
        Assert.Equal(["Multinet", "Setcard"], Regex.Matches(page, "name=\"MealCard\" value=\"(\\w+)\"").Select(m => m.Groups[1].Value));

        var unknown = await RefusalAsync(await SubmitAsync(client, Paid("mealcard", brand: "Pluxee")));
        Assert.Equal("Choose your meal card.", unknown.GetProperty("fields").GetProperty("MealCard").GetString());
        var card = await PlacedKeyAsync(client, Paid("mealcard", brand: "Setcard"));
        Assert.Contains("Setcard · You pay when you receive your order.", await StatusAsync(client, card), StringComparison.Ordinal);

        foreach (var typed in new[] { "359", "1.250", "beş yüz" })
        {
            var refused = await RefusalAsync(await SubmitAsync(client, Paid("cash", cash: typed)));
            Assert.Contains("not less than the order total", refused.GetProperty("fields").GetProperty("CashGiven").GetString(), StringComparison.Ordinal);
        }

        var cash = await StatusAsync(client, await PlacedKeyAsync(client, Paid("cash", cash: " 400,50 ")));
        Assert.Matches("You pay with</dt><dd>₺400.50</dd>.*Your change</dt><dd>₺40.50</dd>", cash.ReplaceLineEndings(" "));
        // A cancelled order is paid by nobody.
        await ChangeOrderAsync(OrderStatus.Cancelled);
        Assert.DoesNotContain("Your change", await StatusAsync(client, card), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARefusedOrder_SaysWhy_AndStoresNothing()
    {
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);

        var changed = await RefusalAsync(await SubmitAsync(client, Order(total: 1m)));
        Assert.Equal("MenuChanged", changed.GetProperty("code").GetString());
        var invalid = await RefusalAsync(await SubmitAsync(client, Order(mode: "drone", name: "")));
        Assert.Equal(["CustomerName", "Mode"], invalid.GetProperty("fields").EnumerateObject().Select(f => f.Name).Order());
        Assert.All(invalid.GetProperty("fields").EnumerateObject(), f => Assert.DoesNotContain("OwnChannel", f.Value.GetString()));
        // A line that is not one refuses the order; it is not placed without it.
        Assert.Equal("MenuChanged", (await RefusalAsync(await SubmitAsync(client, Order(lines: [new { productId = OwnChannelTestKit.Ayran, quantity = 9 }, null])))).GetProperty("code").GetString());

        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(HttpMethod.Post, "/order/submit", JsonContent.Create(Order()))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SubmitAsync(client, "not an order")).StatusCode);

        await using var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct);
        Assert.False(await db.Orders.AnyAsync(Ct));
    }

    [Fact]
    public async Task AStatusKey_OpensNothing_AtAnotherRestaurant_OrWhenItIsWrong()
    {
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        using var other = _host.Client(TenantSessionWebHost.BetaHost);
        var key = (await (await SubmitAsync(client, Order())).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("statusKey").GetString()!;

        Assert.Equal(HttpStatusCode.NotFound, (await ReadStatusAsync(other, key)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ReadStatusAsync(client, new string('0', key.Length))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/order/status/data")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/order/status/data?key=" + key)).StatusCode);
    }

    [Fact]
    public async Task AClosedPage_ShowsNoMenu_AndTakesNoOrder()
    {
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        var token = await TokenAsync(client);
        await OwnChannelTestKit.SetRightAsync(_host, _host.AlphaId, false);

        var page = await client.GetAsync("/order");
        Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
        var html = WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync(Ct));
        Assert.Contains("not taking orders", html);
        Assert.DoesNotContain("Karışık Pizza", html);
        Assert.Equal("Closed", (await RefusalAsync(await SubmitAsync(client, Order(), token))).GetProperty("code").GetString());

        // A restaurant that never had the channel looks the same.
        using var other = _host.Client(TenantSessionWebHost.BetaHost);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync("/order")).StatusCode);
    }

    [Fact]
    public async Task TheLogo_IsPublic_OnlyWithTheChannel()
    {
        _host.Tenants.Seed(_host.AlphaId, db => db.RestaurantLogos.Add(new() { Id = OwnChannelSettings.SingletonId, Content = [1, 2, 3], ContentType = "image/png", Version = "v1" }));
        _host.Tenants.Seed(_host.BetaId, db => db.RestaurantLogos.Add(new() { Id = OwnChannelSettings.SingletonId, Content = [1, 2, 3], ContentType = "image/png", Version = "v1" }));
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        using var other = _host.Client(TenantSessionWebHost.BetaHost);

        Assert.Contains("/order/logo?v=v1", await (await client.GetAsync("/order")).Content.ReadAsStringAsync(Ct));
        var logo = await client.GetAsync("/order/logo?v=v1");
        Assert.Equal((HttpStatusCode.OK, "image/png"), (logo.StatusCode, logo.Content.Headers.ContentType!.MediaType));
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync("/order/logo?v=v1")).StatusCode);
        // No page points at a logo that is not served.
        Assert.Contains("/order/logo?v=v1", await (await client.GetAsync("/order/status")).Content.ReadAsStringAsync(Ct));
        foreach (var page in new[] { "/order", "/order/status" })
            Assert.DoesNotContain("/order/logo", await (await other.GetAsync(page)).Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/restaurant-logo?v=v1")).StatusCode);
    }

    [Theory]
    [InlineData("en-US", "ltr", "Sold out")]
    [InlineData("ar-SA", "rtl", "نفد")]
    [InlineData("ru-RU", "ltr", "Закончилось")]
    public async Task ThePage_IsShownInTheChosenLanguage(string culture, string direction, string soldOut)
    {
        await using (var scope = _host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ICatalogService>().SetSoldOutAsync(_host.AlphaId, OwnChannelTestKit.Ayran, true, Ct);
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        Assert.Equal("/order", (await client.GetAsync($"/culture/set?culture={culture}&returnUrl=/order")).Headers.Location!.OriginalString);

        var html = WebUtility.HtmlDecode(await (await client.GetAsync("/order")).Content.ReadAsStringAsync(Ct));

        Assert.Contains($"<html lang=\"{culture}\" dir=\"{direction}\">", html);
        Assert.Contains(soldOut, html);
        Assert.DoesNotContain("Siparişi gönder", html);
        // Latin digits and separators in every language.
        Assert.DoesNotMatch("[\u0660-\u066C]", html);
    }

    /// <summary>The same hours every day, so the day of the run does not matter.</summary>
    [Theory]
    [InlineData("11:00-02:00", "Bugün 11:00 – 02:00")]
    [InlineData("00:00-00:00", "Bugün 24 saat açık")]
    [InlineData(null, "Bugün kapalı")]
    public async Task TodaysHours_StandUnderTheName(string? hours, string shown)
    {
        await using (var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct))
        {
            (await db.OwnChannelSettings.SingleAsync(Ct)).OpeningHours = hours is null ? "" : string.Join(';', Enumerable.Range(0, 7).Select(d => $"{d}={hours}"));
            await db.SaveChangesAsync(Ct);
        }
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        await client.GetAsync("/culture/set?culture=tr-TR&returnUrl=/order");

        Assert.Contains($">{shown}</p>", WebUtility.HtmlDecode(await (await client.GetAsync("/order")).Content.ReadAsStringAsync(Ct)));
        Assert.DoesNotContain("Bugün", WebUtility.HtmlDecode(await (await client.GetAsync("/order/status")).Content.ReadAsStringAsync(Ct)));
    }

    /// <summary>A flood from one network is stopped; the other restaurant's page is not touched by it.</summary>
    [Fact]
    public async Task TooManyOrdersFromOneNetwork_AreStoppedBeforeTheOrder()
    {
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        var token = await TokenAsync(client);
        var answers = new List<HttpStatusCode>();
        for (var i = 0; i < 15; i++)
            answers.Add((await SubmitAsync(client, Order(total: 1m), token)).StatusCode);

        Assert.Equal(10, answers.Count(a => a == HttpStatusCode.Conflict));
        Assert.Equal(5, answers.Count(a => a == HttpStatusCode.TooManyRequests));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/order")).StatusCode);
    }

    /// <summary>A restaurant without a platform gets its orders from its own page, so no screen may say that none can arrive.</summary>
    [Fact]
    public async Task TheRestaurantsOwnPage_IsEnoughForTheScreens_WithoutAPlatform()
    {
        _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        using var panel = _host.Client(TenantSessionWebHost.AlphaHost);
        await panel.LoginAsync("owner@alpha.test");

        Assert.Equal("Live", await SyncStateAsync());
        foreach (var path in new[] { "/orders", "/dashboard" })
            Assert.DoesNotContain("data-no-platform", await (await panel.GetAsync(path)).Content.ReadAsStringAsync(Ct));

        await using (var scope = _host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IOwnChannelPublishingService>().StopAsync(_host.AlphaId, Ct);

        Assert.Equal("NotConnected", await SyncStateAsync());
        foreach (var path in new[] { "/orders", "/dashboard" })
            Assert.Contains("data-no-platform", await (await panel.GetAsync(path)).Content.ReadAsStringAsync(Ct));

        async Task<string?> SyncStateAsync() =>
            (await (await panel.GetAsync("/orders/live-data")).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("sync").GetProperty("state").GetString();
    }

    internal static object Order(string mode = "pickup", decimal total = 360m, string name = "Deneme Müşteri", object?[]? lines = null) => new
    {
        key = Guid.NewGuid().ToString("N"),
        mode,
        payment = mode == "delivery" ? "card" : "cash",
        customerName = name,
        customerPhone = "532 000 00 01",
        area = OwnChannelTestKit.Area,
        address = "Deneme Sokak 5",
        directions = "",
        note = "",
        total,
        lines = lines ??
        [
            new { productId = OwnChannelTestKit.Pizza, quantity = 1, optionIds = new[] { OwnChannelTestKit.Large, OwnChannelTestKit.Cheese }, note = "" },
            new { productId = OwnChannelTestKit.Ayran, quantity = 2, optionIds = Array.Empty<Guid>(), note = "" }
        ]
    };

    /// <param name="at">The page's path: below <c>/order</c> on the panel's address, empty on a short address of its own.</param>
    internal static async Task<string> TokenAsync(TenantSessionClient client, string at = "/order") =>
        Regex.Match(await (await client.GetAsync(at.Length == 0 ? "/" : at)).Content.ReadAsStringAsync(Ct), "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;

    internal static async Task<HttpResponseMessage> SubmitAsync(TenantSessionClient client, object order, string? token = null, string at = "/order") =>
        await client.SendAsync(HttpMethod.Post, at + "/submit", JsonContent.Create(order), [new("RequestVerificationToken", token ?? await TokenAsync(client, at))]);

    private static async Task<JsonElement> RefusalAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var refusal = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.DoesNotContain("OwnChannel.", refusal.GetProperty("message").GetString());
        return refusal;
    }

    internal static Task<HttpResponseMessage> ReadStatusAsync(TenantSessionClient client, string key, string at = "/order") =>
        client.SendAsync(HttpMethod.Get, at + "/status/data", null, [new("X-Order-Key", key)]);

    private static async Task<string> StatusAsync(TenantSessionClient client, string key)
    {
        var response = await ReadStatusAsync(client, key);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
        Assert.DoesNotContain("OwnChannel.", html);
        return html;
    }

    private async Task ChangeOrderAsync(OrderStatus status)
    {
        await using var db = await _host.Tenants.CreateAsync(_host.AlphaId, Ct);
        await db.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.InternalStatus, status), Ct);
    }

    /// <summary>The order with another way to pay, or with what the page asks besides.</summary>
    private static JsonObject Paid(string payment, string brand = "", string cash = "")
    {
        var order = JsonSerializer.SerializeToNode(Order())!.AsObject();
        (order["payment"], order["brand"], order["cashGiven"]) = (payment, brand, cash);
        return order;
    }

    private static async Task<string> PlacedKeyAsync(TenantSessionClient client, object order)
    {
        var response = await SubmitAsync(client, order);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("statusKey").GetString()!;
    }
}
