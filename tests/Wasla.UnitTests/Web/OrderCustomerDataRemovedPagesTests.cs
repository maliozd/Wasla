using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.CustomerData;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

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

/// <summary>
/// The same text in a real headless browser: whole, readable and inside its area at desktop and phone widths, in Arabic and
/// in the night theme. With <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the pages are saved as PNG. Same browser and CDN
/// prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrderCustomerDataRemovedBrowserTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: CustomerDataRemovedSeed.Orders);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("tr-TR", 390, "light")]
    [InlineData("ar-SA", 1440, "dark")]
    [InlineData("ru-RU", 390, "dark")]
    public async Task TheText_IsWholeAndReadable(string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, theme, ct);

        await LoadAsync(browser, $"/orders/details/{CustomerDataRemovedSeed.Removed}", "[data-order-customer-removed]", ct);
        await AssertReadableAsync(browser, "[data-order-customer-removed]", ct);
        await SaveAsync(browser, $"siparis-sayfasi-{culture}-{width}-{theme}", ct);

        // The side window of the Orders list.
        await LoadAsync(browser, "/orders?startDate=2020-01-01", $".wasla-orders-table a[href*='{CustomerDataRemovedSeed.Removed}']", ct);
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector(\".wasla-orders-table a[href*='{CustomerDataRemovedSeed.Removed}']\").click(); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync(Settled("[data-od-sheet] [data-order-customer-removed]"), Wait, ct), _host.ServerErrors);
        await AssertReadableAsync(browser, "[data-od-sheet] [data-order-customer-removed]", ct);
        await SaveAsync(browser, $"yan-pencere-{culture}-{width}-{theme}", ct);

        await LoadAsync(browser, "/dashboard", "[data-customer-removed]", ct);
        await browser.EvaluateAsync<bool>("(() => { document.querySelector('[data-customer-removed]').scrollIntoView({ block: 'center' }); return true; })()", ct);
        await AssertReadableAsync(browser, "[data-customer-removed]", ct);
        await SaveAsync(browser, $"panel-{culture}-{width}-{theme}", ct);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The element is shown and has stopped moving: the same place in two frames.</summary>
    private static string Settled(string selector) => $$"""
        (() => {
          const e = document.querySelector("{{selector}}");
          if (!e || !e.getClientRects().length) return false;
          const at = JSON.stringify(e.getBoundingClientRect()), same = window.__was369At === at;
          window.__was369At = at;
          return same;
        })()
        """;

    /// <summary>Shown inside the window, whole, and in a colour that stands out from its background.</summary>
    private static async Task AssertReadableAsync(HeadlessChromium browser, string selector, CancellationToken ct)
    {
        var state = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              // The order page holds its phone layout beside the desktop one; only one of them is shown.
              const shown = [...document.querySelectorAll("{{selector}}")].filter(x => x.getClientRects().length);
              if (shown.length !== 1) return { shown: shown.length, inside: false, whole: false, contrast: 0, page: true };
              const e = shown[0], box = e.getBoundingClientRect();
              const rgb = c => (c.match(/[\d.]+/g) || []).map(Number);
              const light = ([r, g, b]) => { const f = v => (v /= 255) <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; return 0.2126 * f(r) + 0.7152 * f(g) + 0.0722 * f(b); };
              let ground = e; while (ground && (rgb(getComputedStyle(ground).backgroundColor)[3] ?? 1) === 0) ground = ground.parentElement;
              const [a, b] = [light(rgb(getComputedStyle(e).color)), light(rgb(getComputedStyle(ground || document.body).backgroundColor))].sort((x, y) => y - x);
              return { inside: box.width > 0 && box.left >= 0 && box.right <= innerWidth + 0.5, whole: e.scrollWidth <= e.clientWidth || getComputedStyle(e).display === 'inline',
                contrast: (a + 0.05) / (b + 0.05), page: document.documentElement.scrollWidth <= document.documentElement.clientWidth };
            })()
            """, ct);
        Assert.True(state.GetProperty("page").GetBoolean(), $"The page scrolls sideways. {state}");
        Assert.True(state.GetProperty("contrast").GetDouble() >= 4.5, $"Low contrast. {state}");
        Assert.True(state.GetProperty("inside").GetBoolean(), $"The text is not inside the window. {state}");
        Assert.True(state.GetProperty("whole").GetBoolean(), $"The text is cut. {state}");
    }

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, string theme, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync(culture, width, width < 992 ? 844 : 900, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the removed customer checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); return true; }})()", ct);
        });
    }

    private async Task LoadAsync(HeadlessChromium browser, string path, string selector, CancellationToken ct)
    {
        await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct);
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be measured.");
        Assert.True(await browser.WaitForAsync($"!!document.querySelector(\"{selector}\")", Wait, ct), $"{path} did not show the order. {_host.ServerErrors}");
    }

    private static async Task SaveAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS") is not { Length: > 0 } folder)
            return;
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }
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
