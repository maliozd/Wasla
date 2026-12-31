using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The pre-order marker, the requested time, the door code, the discount and VAT rows and the items' wishes in a real headless browser
/// against <see cref="TenantVisualWebHost"/>: whole and readable at desktop and phone widths, in Arabic and in the night
/// theme, and absent for an order without them. Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrderDetailFieldsBrowserTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private static readonly Guid PreOrderId = Guid.Parse("86000000-0000-4000-8000-000000000001");
    private static readonly Guid PickupId = Guid.Parse("86000000-0000-4000-8000-000000000002");
    private static readonly Guid MixedId = Guid.Parse("86000000-0000-4000-8000-000000000003");
    private static readonly Guid PlainId = Guid.Parse("86000000-0000-4000-8000-000000000004");
    private const string AnyField = "[data-preorder-badge], [data-order-preorder], [data-order-requested], [data-order-door-code], [data-order-vat], [data-order-discount], [data-order-unavailable], [data-customer-door-code]";
    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: Seed);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("board", "tr-TR", 1440, "light")]
    [InlineData("board", "ar-SA", 1100, "dark")]
    [InlineData("board", "ru-RU", 390, "light")]
    [InlineData("list", "tr-TR", 1440, "dark")]
    [InlineData("list", "ar-SA", 1200, "light")]
    [InlineData("list", "ru-RU", 390, "light")]
    [InlineData("focus", "tr-TR", 1440, "light")]
    [InlineData("focus", "ar-SA", 390, "dark")]
    public async Task TheLiveScreen_MarksPreOrders_WithTheirWholeTime(string view, string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, theme, ct, view);
        await LoadAsync(browser, "/orders/live-display", $"!!document.querySelector('#ordersLiveScreenHost [data-order-id=\"{PreOrderId}\"] [data-preorder-badge]')", ct);

        await AssertBadgesAsync(browser, "#ordersLiveScreenHost", $"{view} {culture} {width}", ct);
        var plain = await browser.EvaluateAsync<int>($"document.querySelector('#ordersLiveScreenHost [data-order-id=\"{PlainId}\"]').querySelectorAll('{AnyField}').length", ct);
        Assert.Equal(0, plain);
        if (view == "list")
        {
            var door = await browser.EvaluateAsync<string>($"document.querySelector('#ordersLiveScreenHost [data-order-id=\"{MixedId}\"] [data-customer-door-code] bdi').textContent", ct);
            Assert.Equal("Örnek / 12", door);
        }
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("ar-SA", 390, "dark")]
    [InlineData("ru-RU", 390, "light")]
    public async Task TheOrdersList_MarksPreOrders_WithTheirWholeTime(string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, theme, ct);
        await LoadAsync(browser, TenantVisualWebHost.RecentOrdersPath, "!!document.querySelector('.wasla-orders-table [data-preorder-badge]')", ct);

        await AssertBadgesAsync(browser, ".wasla-orders-table", $"orders {culture} {width}", ct);
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("tr-TR", 390, "dark")]
    [InlineData("ar-SA", 390, "light")]
    [InlineData("ru-RU", 1100, "dark")]
    public async Task TheDetailsPage_ShowsTheFields_AndNoneForAnOrderWithoutThem(string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, theme, ct);
        const string ready = "!!document.querySelector('.wasla-od-total__grand')";

        await LoadAsync(browser, $"/orders/details/{PreOrderId}", ready, ct);
        var preOrder = await FieldsAsync(browser, ".wasla-od", ct);
        Assert.True(preOrder.GetProperty("preOrder").GetBoolean());
        Assert.Equal("Delivery", preOrder.GetProperty("requested").GetString());
        Assert.Equal("1907#", preOrder.GetProperty("door").GetString());
        Assert.True(preOrder.GetProperty("vatAboveTotal").GetBoolean());
        Assert.Equal(JsonValueKind.Null, preOrder.GetProperty("discount").ValueKind);
        // Both items share the wish: one line under the list, not one per item.
        Assert.Equal(["CallCustomerAndReplace"], Strings(preOrder, "wishes"));
        Assert.Equal(0, preOrder.GetProperty("inItems").GetInt32());

        await LoadAsync(browser, $"/orders/details/{MixedId}", ready, ct);
        var mixed = await FieldsAsync(browser, ".wasla-od", ct);
        Assert.Equal("CourierPickup", mixed.GetProperty("requested").GetString());
        Assert.False(mixed.GetProperty("preOrder").GetBoolean());
        AssertDiscount(mixed, $"details {culture} {width}");
        Assert.Equal(["Remove", "CancelOrder"], Strings(mixed, "wishes"));
        Assert.Equal(2, mixed.GetProperty("inItems").GetInt32());

        // A pre-ordered pickup says its time once, in the pre-order's row.
        await LoadAsync(browser, $"/orders/details/{PickupId}", ready, ct);
        var pickup = await FieldsAsync(browser, ".wasla-od", ct);
        Assert.Equal(JsonValueKind.Null, pickup.GetProperty("requested").ValueKind);
        Assert.True(pickup.GetProperty("preOrder").GetBoolean());
        Assert.True(await browser.EvaluateAsync<bool>("""
            (() => {
              const times = [...document.querySelectorAll('.wasla-od [data-pickup-time]')].filter(e => e.getClientRects().length);
              return times.length === 1 && !!times[0].closest('[data-order-preorder]') && /\d/.test(times[0].textContent)
                && document.documentElement.scrollWidth <= document.documentElement.clientWidth;
            })()
            """, ct));

        await LoadAsync(browser, $"/orders/details/{PlainId}", ready, ct);
        Assert.Equal(0, await browser.EvaluateAsync<int>($"document.querySelectorAll('{AnyField}').length", ct));
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("ar-SA", 390, "dark")]
    public async Task TheLiveScreenDetail_ShowsTheFields(string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, theme, ct);
        await LoadAsync(browser, "/orders/live-display", $"!!document.querySelector('[data-order-detail=\"{MixedId}\"]')", ct);
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('[data-order-detail=\"{MixedId}\"]').click(); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('.modal.show .wasla-od-total [data-order-vat]')", Wait, ct), _host.ServerErrors);

        var fields = await FieldsAsync(browser, ".modal.show [data-od-sheet]", ct);
        Assert.Equal("CourierPickup", fields.GetProperty("requested").GetString());
        Assert.Equal("Örnek / 12", fields.GetProperty("door").GetString());
        Assert.True(fields.GetProperty("vatAboveTotal").GetBoolean());
        AssertDiscount(fields, $"live detail {culture} {width}");
        Assert.Equal(["Remove", "CancelOrder"], Strings(fields, "wishes"));
        // The item's own note stays above the wish.
        Assert.True(await browser.EvaluateAsync<bool>("""
            (() => {
              const item = document.querySelector('.modal.show .wasla-od-item .wasla-item-note').closest('.wasla-od-item');
              return item.querySelector('[data-order-unavailable]').getBoundingClientRect().top >= item.querySelector('.wasla-item-note').getBoundingClientRect().bottom - 1;
            })()
            """, ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The Focus view has a panel of its own; on a phone its totals take two lines.</summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("ar-SA", 390, "dark")]
    [InlineData("ru-RU", 390, "light")]
    public async Task TheFocusPanel_ShowsTheDiscountBeforeTheVat(string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, theme, ct, "focus");
        await LoadAsync(browser, "/orders/live-display", $"!!document.querySelector('[data-focus-select][data-order-id=\"{MixedId}\"]')", ct);
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('[data-focus-select][data-order-id=\"{MixedId}\"]').click(); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('#ordersLiveFocusDetail [data-order-id=\"{MixedId}\"] [data-order-vat]')", Wait, ct), _host.ServerErrors);

        var fields = await FieldsAsync(browser, "#ordersLiveFocusDetail", ct);

        Assert.True(fields.GetProperty("vatAboveTotal").GetBoolean());
        AssertDiscount(fields, $"focus {culture} {width}");
        var sideways = await browser.EvaluateAsync<int>("document.documentElement.scrollWidth - document.documentElement.clientWidth", ct);
        Assert.True(sideways <= 0, $"focus {culture} {width}: the page scrolls sideways.");
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// The live update writes only the total into the open Focus panel; the discount must come with it, because the
    /// changed total reads the whole panel again.
    /// </summary>
    [Fact]
    public async Task TheOpenFocusPanel_KeepsTheDiscountInStepWithTheTotal()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, "light", ct, "focus");
        await LoadAsync(browser, "/orders/live-display", $"!!document.querySelector('[data-focus-select][data-order-id=\"{MixedId}\"]')", ct);
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('[data-focus-select][data-order-id=\"{MixedId}\"]').click(); return true; }})()", ct);
        await AssertTotalsAsync("-\u20BA30,00 | \u20BA187,00");

        await ChangeAsync(50m, 167m);
        await AssertTotalsAsync("-\u20BA50,00 | \u20BA167,00");

        await ChangeAsync(null, 217m);
        await AssertTotalsAsync("- | \u20BA217,00");
        Assert.Null(_host.ServerErrors);

        async Task ChangeAsync(decimal? discount, decimal total)
        {
            await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct))
                await db.Orders.Where(o => o.Id == MixedId)
                    .ExecuteUpdateAsync(s => s.SetProperty(o => o.DiscountAmount, discount).SetProperty(o => o.TotalAmount, total).SetProperty(o => o.UpdatedAt, DateTime.UtcNow), ct);
            await browser.EvaluateAsync<bool>("WaslaOrders.liveStore.requestRefresh().then(() => true)", ct);
        }

        async Task AssertTotalsAsync(string expected)
        {
            var shown = $"(() => {{ const p = document.querySelector('#ordersLiveFocusDetail .wasla-live-detail[data-order-id=\"{MixedId}\"]'); if (!p) return null; const d = p.querySelector('[data-order-discount] dd'); return (d ? d.textContent.trim() : '-') + ' | ' + p.querySelector('.wasla-live-detail__grand dd').textContent.trim(); }})()";
            Assert.True(await browser.WaitForAsync($"{shown} === '{expected}'", Wait, ct),
                $"Expected {expected}, the panel shows {await browser.EvaluateAsync<string?>(shown, ct)}. {_host.ServerErrors}");
        }
    }

    /// <summary>The marker with a date stands whole beside the logo and "Gel Al", on a phone on a second line.</summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("ar-SA", 390, "dark")]
    [InlineData("ru-RU", 390, "light")]
    public async Task TheLiveScreenDetail_MarksAPreOrder_WithItsWholeTime(string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, theme, ct);
        await LoadAsync(browser, "/orders/live-display", $"!!document.querySelector('[data-order-detail=\"{PickupId}\"]')", ct);
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('[data-order-detail=\"{PickupId}\"]').click(); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('.modal.show [data-order-preorder]')", Wait, ct), _host.ServerErrors);

        // The row above the items: the word and the whole time, inside the dialog, and the time only once.
        Assert.True(await browser.EvaluateAsync<bool>("""
            (() => {
              const sheet = document.querySelector('.modal.show [data-od-sheet]'), row = sheet.querySelector('[data-order-preorder]');
              const area = sheet.getBoundingClientRect(), times = [...sheet.querySelectorAll('[data-pickup-time], [data-order-requested]')].filter(e => e.getClientRects().length);
              const parts = [row.querySelector('.wasla-od-info__label'), row.querySelector('.wasla-order-requested__time')].map(e => e.getBoundingClientRect());
              return times.length === 1 && row.contains(times[0]) && parts.every(p => p.width > 0 && p.left >= area.left && p.right <= area.right)
                && document.documentElement.scrollWidth <= document.documentElement.clientWidth;
            })()
            """, ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// Every shown marker: its words and time are whole and inside their card, readable (12 px, contrast 4.5 against what is
    /// behind them: a Focus line shows them as plain words, without a ground of their own), and the page
    /// does not scroll sideways. The order for another day shows its date.
    /// </summary>
    private static async Task AssertBadgesAsync(HeadlessChromium browser, string root, string context, CancellationToken ct, int expected = 2)
    {
        var measured = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const { parse, ratio, behind } = (() => { {{TenantDarkModeBrowserTests.Library}} return { parse, ratio, behind }; })();
              const shown = [...document.querySelectorAll('{{root}} [data-preorder-badge]')].filter(e => e.getClientRects().length);
              return {
                sideways: document.documentElement.scrollWidth - document.documentElement.clientWidth,
                badges: shown.map(badge => {
                  const rect = badge.getBoundingClientRect();
                  const inside = [...badge.querySelectorAll('.wasla-preorder-badge__text, [data-preorder-time]')].every(part => {
                    const r = part.getBoundingClientRect();
                    return r.width > 0 && r.left >= rect.left - 1 && r.right <= rect.right + 1;
                  });
                  let clipped = false;
                  for (let parent = badge.parentElement; parent && parent !== document.body; parent = parent.parentElement) {
                    if (getComputedStyle(parent).overflowX === 'visible') continue;
                    const box = parent.getBoundingClientRect();
                    if (rect.left < box.left - 1 || rect.right > box.right + 1) clipped = true;
                  }
                  const style = getComputedStyle(badge);
                  return { text: badge.textContent, inside, clipped, size: parseFloat(style.fontSize), contrast: ratio(parse(style.color), behind(badge)) };
                })
              };
            })()
            """, ct);
        Assert.True(measured.GetProperty("sideways").GetDouble() <= 0, $"{context}: the page scrolls sideways.");
        var badges = measured.GetProperty("badges").EnumerateArray().ToList();
        Assert.Equal(expected, badges.Count);
        foreach (var badge in badges)
        {
            Assert.True(badge.GetProperty("inside").GetBoolean(), $"{context}: a part leaves the marker: {badge}");
            Assert.False(badge.GetProperty("clipped").GetBoolean(), $"{context}: the marker is cut: {badge}");
            Assert.True(badge.GetProperty("size").GetDouble() >= 12, $"{context}: under 12 px: {badge}");
            Assert.True(badge.GetProperty("contrast").GetDouble() >= 4.5, $"{context}: hard to read: {badge}");
        }
    }

    private static async Task<JsonElement> FieldsAsync(HeadlessChromium browser, string root, CancellationToken ct) => await browser.EvaluateAsync<JsonElement>($$"""
        (() => {
          const root = document.querySelector('{{root}}');
          const shown = selector => [...root.querySelectorAll(selector)].filter(e => e.getClientRects().length);
          const requested = shown('[data-order-requested]')[0];
          const door = root.querySelector('[data-order-door-code] bdi');
          const vat = shown('[data-order-vat]');
          const total = shown('.wasla-od-total__grand, .wasla-live-detail__grand')[0];
          const discount = shown('[data-order-discount]');
          const wishes = shown('[data-order-unavailable]');
          return {
            preOrder: shown('[data-order-preorder]').length === 1,
            requested: requested ? requested.getAttribute('data-order-requested') : null,
            door: door ? door.textContent : null,
            vatAboveTotal: vat.length === 1 && !!(vat[0].compareDocumentPosition(total) & Node.DOCUMENT_POSITION_FOLLOWING),
            discount: discount.length === 1 && vat.length === 1 ? {
              text: discount[0].querySelector('dd').textContent.trim(),
              label: discount[0].querySelector('dt').textContent.trim(),
              beforeVat: !!(discount[0].compareDocumentPosition(vat[0]) & Node.DOCUMENT_POSITION_FOLLOWING),
              fits: discount[0].scrollWidth <= discount[0].clientWidth
            } : null,
            wishes: wishes.map(e => e.getAttribute('data-order-unavailable')),
            inItems: wishes.filter(e => e.closest('li')).length
          };
        })()
        """, ct);

    /// <summary>One row before the VAT, with its amount as a minus, in the language's own digits and signs.</summary>
    private static void AssertDiscount(JsonElement fields, string context)
    {
        var discount = fields.GetProperty("discount");
        Assert.True(discount.ValueKind == JsonValueKind.Object, $"{context}: not one discount row and one VAT row.");
        Assert.Matches(@"^\D*[-\u2212]\D*(30|\u0663\u0660)[.,\u066B](00|\u0660\u0660)\D*$", discount.GetProperty("text").GetString()!);
        Assert.NotEmpty(discount.GetProperty("label").GetString()!);
        Assert.True(discount.GetProperty("beforeVat").GetBoolean(), $"{context}: the discount is not before the VAT.");
        Assert.True(discount.GetProperty("fits").GetBoolean(), $"{context}: the discount row is cut.");
    }

    private static string[] Strings(JsonElement fields, string name) => fields.GetProperty(name).EnumerateArray().Select(e => e.GetString()!).ToArray();

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, string theme, CancellationToken ct, string view = "board")
    {
        var browser = await _host.BrowserAsync(culture, width, width < 992 ? 844 : 900, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the order field checks.");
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
        await Task.Delay(300, ct);
    }

    /// <summary>
    /// Four invented orders: a pre-order for today, an accepted pickup pre-order for another day, a normal courier order
    /// and one without any of the fields.
    /// </summary>
    private static void Seed(TenantDbContext db, DateTime now)
    {
        db.PrintJobs.RemoveRange(db.PrintJobs.ToList());
        db.Orders.RemoveRange(db.Orders.ToList());
        db.SaveChanges();

        var preOrder = Make(PreOrderId, now.AddSeconds(-30), OrderFulfillmentMode.RestaurantCourier, 220m, 20m);
        preOrder.IsPreOrder = true;
        preOrder.ExpectedDeliveryAt = now.AddMinutes(1);
        preOrder.CustomerDoorCode = "1907#";
        foreach (var item in preOrder.Items)
            item.UnavailabilityHandling = OrderItemUnavailabilityHandling.CallCustomerAndReplace;

        var pickup = Make(PickupId, now.AddSeconds(-20), OrderFulfillmentMode.CustomerPickup, 220m, 20m);
        pickup.IsPreOrder = true;
        pickup.PickupAt = now.AddDays(2);
        pickup.InternalStatus = OrderStatus.Preparing;
        pickup.AcceptedAt = now;

        // 200 for the lines, 30 off and 17 VAT.
        var mixed = Make(MixedId, now.AddSeconds(-10), OrderFulfillmentMode.PlatformCourier, 187m, 17m);
        mixed.DiscountAmount = 30m;
        mixed.ExpectedDeliveryAt = now.AddMinutes(40);
        mixed.CourierPickupAt = now.AddMinutes(20);
        mixed.CustomerDoorCode = "Örnek / 12";
        mixed.Items[0].Notes = "Acısız olsun";
        mixed.Items[0].UnavailabilityHandling = OrderItemUnavailabilityHandling.Remove;
        mixed.Items[1].UnavailabilityHandling = OrderItemUnavailabilityHandling.CancelOrder;

        // The lines include the VAT here and have the discount taken off: no row for either.
        var plain = Make(PlainId, now, OrderFulfillmentMode.RestaurantCourier, 200m, 18m);
        plain.DiscountAmount = 25m;
        db.Orders.AddRange(preOrder, pickup, mixed, plain);
    }

    private static Order Make(Guid id, DateTime at, OrderFulfillmentMode mode, decimal total, decimal vat)
    {
        var order = LiveScreenBoardSeed.Order(id, FoodPlatform.Yemeksepeti, "a1b2-2652-" + id.ToString("N")[^4..], OrderStatus.New, at, null, total,
            Line("Örnek Dürüm", 1, 150m), Line("Ayran", 2, 50m));
        order.FulfillmentMode = mode;
        order.VatAmount = vat;
        return order;
    }

    private static OrderItem Line(string name, int quantity, decimal total)
    {
        var item = LiveScreenBoardSeed.Item(name, quantity);
        item.TotalPrice = total;
        item.UnitPrice = total / quantity;
        return item;
    }
}
