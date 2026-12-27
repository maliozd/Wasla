using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.CustomerData;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-369 through the populated tenant application (<see cref="TenantVisualWebHost"/>, fictional SQLite data): an order
/// whose customer data the real removal took away says so in one short text where the customer stood, on every page that
/// shows a customer, and is found by its number but no longer by its customer. An order that still has its customer reads as
/// before.
/// </summary>
public sealed class OrderCustomerDataRemovedWebTests
{
    [Theory]
    [InlineData("tr-TR", "Müşteri bilgisi 30 gün sonra silindi.")]
    [InlineData("en-US", "Customer details were deleted after 30 days.")]
    [InlineData("ar-SA", "حُذفت بيانات العميل بعد 30 يومًا.")]
    [InlineData("ru-RU", "Данные клиента удалены через 30 дней.")]
    public async Task EveryPage_SaysThatTheCustomerWasRemoved(string culture, string text)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: CustomerDataRemovedSeed.Orders);
        using var client = await ClientAsync(host, culture, ct);

        foreach (var path in new[] { "/orders/details/{0}", "/orders/{0}/detail-panel", "/orders/{0}/detail-panel?view=window" })
        {
            var removed = await PageAsync(client, string.Format(path, CustomerDataRemovedSeed.Removed), ct);
            Assert.Contains($"data-order-customer-removed>{text}</span>", removed, StringComparison.Ordinal);
            Assert.DoesNotContain("data-order-address", removed, StringComparison.Ordinal);
            Assert.DoesNotContain("wasla-od-customer__name", removed, StringComparison.Ordinal);
            Assert.Contains("Örnek Dürüm", removed, StringComparison.Ordinal);
            CustomerDataRemovedSeed.AssertNoCustomer(removed);

            var kept = await PageAsync(client, string.Format(path, CustomerDataRemovedSeed.Kept), ct);
            Assert.DoesNotContain("data-order-customer-removed", kept, StringComparison.Ordinal);
            Assert.Contains(CustomerDataRemovedSeed.CustomerName, kept, StringComparison.Ordinal);
            Assert.Contains("data-order-address", kept, StringComparison.Ordinal);
        }

        var dashboard = await PageAsync(client, "/dashboard", ct);
        Assert.Contains($"data-customer-removed>{text}</span>", dashboard, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(dashboard, "data-customer-removed"));
        Assert.Null(host.ServerErrors);
    }

    [Theory]
    [InlineData(CustomerDataRemovedSeed.CustomerName, false)]
    [InlineData(CustomerDataRemovedSeed.CustomerPhone, false)]
    [InlineData(CustomerDataRemovedSeed.RemovedCode, true)]
    public async Task TheSearch_FindsARemovedOrder_ByItsNumberOnly(string search, bool findsRemoved)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: CustomerDataRemovedSeed.Orders);
        using var client = await ClientAsync(host, "tr-TR", ct);

        var html = await PageAsync(client, $"/orders?startDate=2020-01-01&search={Uri.EscapeDataString(search)}", ct);

        Assert.Equal(findsRemoved, html.Contains(CustomerDataRemovedSeed.Removed.ToString(), StringComparison.Ordinal));
        Assert.Equal(!findsRemoved, html.Contains(CustomerDataRemovedSeed.Kept.ToString(), StringComparison.Ordinal));
        Assert.Null(host.ServerErrors);
    }

    private static async Task<HttpClient> ClientAsync(TenantVisualWebHost host, string culture, CancellationToken ct)
    {
        var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true }) { BaseAddress = host.BaseAddress };
        (await client.GetAsync(TenantVisualWebHost.SignInPath, ct)).EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Add("Cookie", $"{CookieRequestCultureProvider.DefaultCookieName}={Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)))}");
        return client;
    }

    private static async Task<string> PageAsync(HttpClient client, string path, CancellationToken ct) =>
        WebUtility.HtmlDecode(await client.GetStringAsync(path, ct));
}

/// <summary>Two invented orders of one invented customer: one ended 31 days ago and was cleaned, one ended 3 days ago.</summary>
internal static class CustomerDataRemovedSeed
{
    public const string CustomerName = "Elif Örnek";
    public const string CustomerPhone = "05550001122";
    public const string RemovedCode = "a1b2-2652-0369";
    public static readonly Guid Removed = Guid.Parse("36900000-0000-4000-8000-000000000001");
    public static readonly Guid Kept = Guid.Parse("36900000-0000-4000-8000-000000000002");

    public static void Orders(TenantDbContext db, DateTime now)
    {
        db.PrintJobs.RemoveRange(db.PrintJobs.ToList());
        db.Orders.RemoveRange(db.Orders.ToList());
        db.Orders.AddRange(Ended(Removed, RemovedCode, now.AddDays(-31)), Ended(Kept, "a1b2-2652-0370", now.AddDays(-3)));
        db.SaveChanges();

        var result = OrderCustomerDataRemover.RemoveDueAsync(db, now, () => true, TimeSpan.Zero, NullLogger.Instance, CancellationToken.None).GetAwaiter().GetResult();
        Assert.Equal((1, 0), (result.Orders, result.Failed));
        db.ChangeTracker.Clear();
    }

    public static void AssertNoCustomer(string html)
    {
        foreach (var value in new[] { CustomerName, CustomerPhone, "Örnek Sokak", "Zili çalmayın", "Acısız olsun", "1907#" })
            Assert.DoesNotContain(value, html, StringComparison.Ordinal);
    }

    private static Order Ended(Guid id, string code, DateTime endedAt)
    {
        var item = LiveScreenBoardSeed.Item("Örnek Dürüm", 1);
        item.UnitPrice = item.TotalPrice = 150m;
        item.Notes = "Acısız olsun";
        var order = LiveScreenBoardSeed.Order(id, FoodPlatform.Yemeksepeti, code, OrderStatus.Delivered, endedAt.AddMinutes(-40), "Zili çalmayın", 150m, item);
        order.CustomerName = CustomerName;
        order.CustomerPhone = CustomerPhone;
        order.CustomerAddress = "Örnek Sokak No:1, Moda, Kadıköy";
        order.CustomerDoorCode = "1907#";
        order.FulfillmentMode = OrderFulfillmentMode.RestaurantCourier;
        order.AcceptedAt = endedAt.AddMinutes(-38);
        order.DeliveredAt = endedAt;
        order.UpdatedAt = endedAt;
        return order;
    }
}
