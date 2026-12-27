using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Web;

/// <summary>
/// How an order is paid, in a real headless browser against <see cref="TenantVisualWebHost"/> (WAS-354): a meal card at the
/// door with its brand and form, an online payment with its card, and cash as before; on the details page, in the Live
/// Screen's dialog and in its Focus panel. Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrderPaymentBrowserTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly Guid CardId = Guid.Parse("87000000-0000-4000-8000-000000000001");
    private static readonly Guid CodeId = Guid.Parse("87000000-0000-4000-8000-000000000002");
    private static readonly Guid OnlineId = Guid.Parse("87000000-0000-4000-8000-000000000003");
    private static readonly Guid CashId = Guid.Parse("87000000-0000-4000-8000-000000000004");
    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: Seed);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("en-US", 1100, "dark")]
    [InlineData("ar-SA", 390, "light")]
    [InlineData("ru-RU", 390, "dark")]
    public async Task TheDetailsPage_SaysHowEveryOrderIsPaid(string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, theme, "board", ct);

        foreach (var (id, expected) in Expected(culture))
        {
            await LoadAsync(browser, $"/orders/details/{id}", $"{Shown(".wasla-od")}.length === 1", ct);
            await AssertPaymentAsync(browser, ".wasla-od", expected, $"details {culture} {width} {theme}", ct);
        }

        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("tr-TR", 1440, "dark")]
    [InlineData("ar-SA", 390, "light")]
    [InlineData("ru-RU", 1100, "light")]
    public async Task TheLiveScreensDialog_SaysHowTheOrderIsPaid(string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, theme, "board", ct);
        await LoadAsync(browser, "/orders/live-display", $"!!document.querySelector('[data-order-detail=\"{CardId}\"]')", ct);

        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('[data-order-detail=\"{CardId}\"]').click(); return true; }})()", ct);

        const string dialog = ".modal.show [data-od-sheet]";
        Assert.True(await browser.WaitForAsync($"{Shown(dialog)}.length === 1", Wait, ct), _host.ServerErrors);
        await AssertPaymentAsync(browser, dialog, Expected(culture)[CardId], $"dialog {culture} {width} {theme}", ct);
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("en-US", 1100, "dark")]
    [InlineData("ar-SA", 390, "dark")]
    [InlineData("ru-RU", 390, "light")]
    public async Task TheFocusPanel_SaysHowTheOrderIsPaid(string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, theme, "focus", ct);
        await LoadAsync(browser, "/orders/live-display", $"!!document.querySelector('[data-focus-select][data-order-id=\"{CodeId}\"]')", ct);

        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('[data-focus-select][data-order-id=\"{CodeId}\"]').click(); return true; }})()", ct);

        var panel = $"#ordersLiveFocusDetail [data-order-id=\\\"{CodeId}\\\"]";
        Assert.True(await browser.WaitForAsync($"{Shown(panel)}.length === 1", Wait, ct), _host.ServerErrors);
        await AssertPaymentAsync(browser, panel, Expected(culture)[CodeId], $"focus {culture} {width} {theme}", ct);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The language's own words around the brand; cash reads as it always did.</summary>
    private static Dictionary<Guid, string> Expected(string culture)
    {
        string Text(string key, string brand) =>
            string.Format(CultureInfo.InvariantCulture, ReceiptPayloadCustomerTextTests.Resource(culture, key)!, brand);

        return new Dictionary<Guid, string>
        {
            [CardId] = Text("PaymentMethod.MealCard.Card", "MetropolCard"),
            [CodeId] = Text("PaymentMethod.MealCard.Code", "Multinet"),
            [OnlineId] = Text("PaymentMethod.OnlinePayment.Brand", "Pluxee"),
            [CashId] = Text("PaymentMethod.Cash", string.Empty)
        };
    }

    /// <summary>The visible payment texts under a root; the details page also holds a hidden phone copy.</summary>
    private static string Shown(string root) =>
        $"[...document.querySelectorAll(\"{root} [data-order-payment]\")].filter(e => e.getClientRects().length)";

    /// <summary>The whole text, inside the window and not cut, readable on its ground, without scrolling the page sideways.</summary>
    private static async Task AssertPaymentAsync(HeadlessChromium browser, string root, string expected, string context, CancellationToken ct)
    {
        var shown = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const { parse, ratio, behind } = (() => { {{TenantDarkModeBrowserTests.Library}} return { parse, ratio, behind }; })();
              const e = {{Shown(root)}}[0], r = e.getBoundingClientRect(), style = getComputedStyle(e);
              return {
                text: e.textContent.trim(),
                whole: e.scrollWidth <= e.clientWidth + 1 && r.left >= 0 && r.right <= document.documentElement.clientWidth,
                size: parseFloat(style.fontSize),
                contrast: ratio(parse(style.color), behind(e)),
                sideways: document.documentElement.scrollWidth - document.documentElement.clientWidth
              };
            })()
            """, ct);

        Assert.Equal(expected, shown.GetProperty("text").GetString());
        Assert.True(shown.GetProperty("whole").GetBoolean(), $"{context}: the payment is cut: {shown}");
        Assert.True(shown.GetProperty("size").GetDouble() >= 12, $"{context}: under 12 px: {shown}");
        Assert.True(shown.GetProperty("contrast").GetDouble() >= 4.5, $"{context}: hard to read: {shown}");
        Assert.True(shown.GetProperty("sideways").GetDouble() <= 0, $"{context}: the page scrolls sideways.");
    }

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, string theme, string view, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync(culture, width, width < 992 ? 844 : 900, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the payment checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>(
                $"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); localStorage.setItem('Wasla.liveScreen.viewMode', '{view}'); return true; }})()", ct);
        });
    }

    private async Task LoadAsync(HeadlessChromium browser, string path, string ready, CancellationToken ct)
    {
        try { await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct); }
        catch (TimeoutException) { await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct); }
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be measured.");
        Assert.True(await browser.WaitForAsync(ready, Wait, ct), $"{path} did not show the seeded orders. {_host.ServerErrors}");
    }

    /// <summary>Four invented Trendyol Go orders, each paid in another way.</summary>
    private static void Seed(TenantDbContext db, DateTime now)
    {
        db.PrintJobs.RemoveRange(db.PrintJobs.ToList());
        db.Orders.RemoveRange(db.Orders.ToList());
        db.SaveChanges();

        var card = Make(CardId, now.AddSeconds(-30), PaymentMethod.MealCard, MealCardBrand.MetropolCard, MealCardForm.Card);
        var code = Make(CodeId, now.AddSeconds(-20), PaymentMethod.MealCard, MealCardBrand.Multinet, MealCardForm.Code);
        var online = Make(OnlineId, now.AddSeconds(-10), PaymentMethod.OnlinePayment, MealCardBrand.Pluxee, null);
        var cash = Make(CashId, now, PaymentMethod.Cash, null, null);
        db.Orders.AddRange(card, code, online, cash);
    }

    private static Order Make(Guid id, DateTime at, PaymentMethod method, MealCardBrand? brand, MealCardForm? form)
    {
        var item = LiveScreenBoardSeed.Item("Örnek Dürüm", 1);
        item.UnitPrice = item.TotalPrice = 200m;
        var order = LiveScreenBoardSeed.Order(id, FoodPlatform.TrendyolYemek, "98765" + id.ToString("N")[^6..], OrderStatus.New, at, null, 200m, item);
        order.FulfillmentMode = OrderFulfillmentMode.RestaurantCourier;
        order.PaymentMethod = method;
        order.PaymentStatus = method == PaymentMethod.OnlinePayment ? PaymentStatus.Paid : PaymentStatus.Pending;
        order.MealCardBrand = brand;
        order.MealCardForm = form;
        return order;
    }
}
