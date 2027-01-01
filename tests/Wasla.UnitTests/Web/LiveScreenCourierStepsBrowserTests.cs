using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-319: the steps after Ready on the Live Screen, in a real headless browser against <see cref="TenantVisualWebHost"/>
/// with the mock platforms and fictional orders: "Yola çıktı" for the restaurant's own courier, "Teslim edildi" for that
/// courier and for a Yemeksepeti delivery. The Board shows an order on the way as one line, so its step is in the detail
/// window that line opens; List and Focus show it themselves. Both are black in light mode and orange in dark mode, like
/// "Hazır" (owner, 2026-12-26). With <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the screens are saved as PNG. Same
/// browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class LiveScreenCourierStepsBrowserTests : IAsyncLifetime
{
    private const string HandToCourier = "hand-to-courier";
    private const string DeliveredOnPlatform = "mark-delivered:delivery";
    private const string DeliveredInWasla = "mark-delivered:delivery-in-wasla";
    private const string PickedUp = "mark-delivered";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private static readonly Guid Preparing = Id(248);
    private static readonly Guid YemeksepetiReady = Id(247);
    private static readonly Guid TrendyolReady = Id(246);
    private static readonly Guid RiderReady = Id(245);
    private static readonly Guid PickupReady = Id(244);
    private static readonly Guid YemeksepetiOnTheWay = Id(243);
    private static readonly Guid TrendyolOnTheWay = Id(242);
    private static readonly Guid RiderOnTheWay = Id(241);
    private static readonly Guid TrendyolCourierOnTheWay = Id(240);

    private static readonly (Guid Id, string[] Steps)[] Ready =
    [
        (YemeksepetiReady, [HandToCourier]), (TrendyolReady, [HandToCourier]), (RiderReady, []), (PickupReady, [PickedUp])
    ];

    private static readonly (Guid Id, string[] Steps)[] OnTheWay =
    [
        (YemeksepetiOnTheWay, [DeliveredInWasla]), (TrendyolOnTheWay, [DeliveredOnPlatform]), (RiderOnTheWay, [DeliveredInWasla]), (TrendyolCourierOnTheWay, [])
    ];

    private TenantVisualWebHost _host = null!;

    private static Guid Id(int number) => Guid.Parse($"83190000-0000-4000-8000-{number:D12}");

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: Seed);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    /// <summary>Which order offers which step in every view, and how the buttons look.</summary>
    [Theory]
    [InlineData("board", "tr-TR", 1440, 900, "light")]
    [InlineData("board", "tr-TR", 1440, 900, "dark")]
    [InlineData("board", "ru-RU", 1440, 900, "light")]
    [InlineData("board", "ar-SA", 1440, 900, "light")]
    [InlineData("board", "tr-TR", 390, 844, "light")]
    [InlineData("board", "ru-RU", 360, 780, "dark")]
    [InlineData("list", "tr-TR", 1440, 900, "light")]
    [InlineData("list", "tr-TR", 1440, 900, "dark")]
    [InlineData("list", "ru-RU", 1024, 768, "light")]
    [InlineData("list", "ar-SA", 390, 844, "light")]
    [InlineData("list", "tr-TR", 390, 844, "dark")]
    [InlineData("focus", "tr-TR", 1440, 900, "light")]
    [InlineData("focus", "tr-TR", 1440, 900, "dark")]
    [InlineData("focus", "en-US", 1024, 768, "light")]
    [InlineData("focus", "ar-SA", 1440, 900, "light")]
    [InlineData("focus", "tr-TR", 390, 844, "light")]
    [InlineData("focus", "ru-RU", 360, 780, "dark")]
    public async Task OnlyTheOrdersTheRestaurantReports_OfferAStep(string view, string culture, int width, int height, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        var name = $"{view}-{culture[..2]}-{width}-{theme}";
        await using var browser = await BrowserAsync(culture, width, height, theme, view, ct);
        await OpenAsync(browser, ct);
        await ScreenshotAsync(browser, name, ct);
        var wrong = new List<string>();

        if (view == "focus")
        {
            foreach (var (id, steps) in Ready.Concat(OnTheWay))
            {
                await SelectAsync(browser, id, ct);
                if (id == YemeksepetiReady || id == YemeksepetiOnTheWay || id == TrendyolCourierOnTheWay)
                    await ScreenshotAsync(browser, $"{name}-{NumberOf(id)}", ct);
                await CheckAsync(wrong, browser, "#ordersLiveFocusDetail", id, steps, theme, ct);
                await CheckStepNotesAsync(wrong, browser, id, culture, ct);
                await BackToTheListAsync(browser, ct);
            }
        }
        else
        {
            if (width < 768)
            {
                await ScrollToAsync(browser, YemeksepetiReady, ct);
                await ScreenshotAsync(browser, $"{name}-hazir", ct);
            }

            foreach (var (id, steps) in Ready)
                await CheckAsync(wrong, browser, "#ordersLiveScreenHost", id, steps, theme, ct);
            // The Board's On the way box has one line per order, which opens the order: the step is in its window.
            foreach (var (id, steps) in OnTheWay)
                await CheckAsync(wrong, browser, "#ordersLiveScreenHost", id, view == "board" ? [] : steps, theme, ct);
            if (view == "list")
            {
                await ScrollToAsync(browser, YemeksepetiOnTheWay, ct);
                await ScreenshotAsync(browser, $"{name}-yolda", ct);
            }

            foreach (var (id, steps) in new[] { Ready[0], OnTheWay[0], OnTheWay[1], OnTheWay[3] })
            {
                if (view != "board")
                    break;
                await OpenWindowAsync(browser, id, ct);
                await ScreenshotAsync(browser, $"pencere-{culture[..2]}-{width}-{theme}-{NumberOf(id)}", ct);
                await CheckAsync(wrong, browser, "#ordersLiveDetailModal.show", id, steps, theme, ct);
                await CloseWindowAsync(browser, ct);
            }
        }

        var sideways = await browser.EvaluateAsync<double>("document.documentElement.scrollWidth - window.innerWidth", ct);
        if (sideways > 0)
            wrong.Add($"The page scrolls {sideways} px sideways.");
        Assert.True(wrong.Count == 0, name + Environment.NewLine + string.Join(Environment.NewLine, wrong));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// A whole order without leaving the Live Screen: "Yola çıktı" asks and moves the order on, "Teslim edildi" ends it.
    /// Each step is one request, and the second question says whether the platform is told.
    /// </summary>
    [Theory]
    [InlineData("board", 1440, 900, true)]
    [InlineData("board", 390, 844, false)]
    [InlineData("list", 1440, 900, false)]
    [InlineData("list", 390, 844, true)]
    [InlineData("focus", 1440, 900, true)]
    [InlineData("focus", 390, 844, false)]
    public async Task AnOwnCourierOrder_GoesFromReadyToDelivered(string view, int width, int height, bool yemeksepeti)
    {
        var ct = TestContext.Current.CancellationToken;
        var orderId = yemeksepeti ? YemeksepetiReady : TrendyolReady;
        await using var browser = await BrowserAsync("tr-TR", width, height, "light", view, ct);
        await OpenAsync(browser, ct);

        var container = view == "focus" ? "#ordersLiveFocusDetail" : "#ordersLiveScreenHost";
        if (view == "focus")
            await SelectAsync(browser, orderId, ct);
        await PressAsync(browser, container, HandToCourier, orderId, ct);
        var leaving = await DialogAsync(browser, ct);
        Assert.Equal("Kurye siparişle yola çıktı mı?", leaving.GetProperty("title").GetString());
        Assert.Contains("platforma yola çıktığı bildirilir", leaving.GetProperty("text").GetString());
        Assert.Equal("Yola çıktı", leaving.GetProperty("confirm").GetString());
        await ScreenshotAsync(browser, $"soru-yola-cikti-{view}-{width}", ct);
        Assert.Equal(OrderStatus.ReadyForPickup, (await ReadAsync(orderId, ct)).InternalStatus);
        await AcceptAsync(browser, ct);
        await WaitStatusAsync(orderId, OrderStatus.OnTheWay, ct);

        // The Board's line of an order on the way opens the window that holds the step.
        if (view == "board")
        {
            Assert.True(await browser.WaitForAsync($"!!document.querySelector('#ordersLiveScreenHost .wasla-live-summary-row[data-order-id=\"{orderId}\"][data-order-status=\"OnTheWay\"]')", Wait, ct),
                "The order did not move to On the way.");
            await OpenWindowAsync(browser, orderId, ct);
            container = "#ordersLiveDetailModal.show";
        }
        else if (view == "focus" && !await browser.WaitForAsync($"!!document.querySelector('{container} [data-order-action=\"mark-delivered\"][data-order-id=\"{orderId}\"]')", TimeSpan.FromSeconds(5), ct))
        {
            await SelectAsync(browser, orderId, ct);
        }

        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{container} [data-order-action=\"mark-delivered\"][data-order-id=\"{orderId}\"]')", Wait, ct),
            "The order did not offer Delivered after the courier left.");
        await ScreenshotAsync(browser, $"yolda-{view}-{width}", ct);
        await PressAsync(browser, container, "mark-delivered", orderId, ct);
        var delivering = await DialogAsync(browser, ct);
        Assert.Equal("Sipariş müşteriye teslim edildi mi?", delivering.GetProperty("title").GetString());
        Assert.Contains(
            yemeksepeti ? "yalnızca Wasla'da tamamlanır. Platforma bir şey gönderilmez" : "platforma teslim edildiği bildirilir",
            delivering.GetProperty("text").GetString());
        await ScreenshotAsync(browser, $"soru-teslim-edildi-{view}-{width}", ct);
        await AcceptAsync(browser, ct);
        await WaitStatusAsync(orderId, OrderStatus.Delivered, ct);
        Assert.True(await browser.WaitForAsync($"!document.querySelector('[data-order-action][data-order-id=\"{orderId}\"]')", Wait, ct), "The delivered order still offers a step.");

        Assert.Equal([$"/orders/{orderId}/hand-to-courier", $"/orders/{orderId}/mark-delivered"], await browser.EvaluateAsync<string[]>("window.__posts", ct));
        Assert.NotNull((await ReadAsync(orderId, ct)).DeliveredAt);
        Assert.Null(_host.ServerErrors);
    }

    private static int NumberOf(Guid id) => int.Parse(id.ToString()[^12..], System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The steps an order offers inside a container, and whether each button is whole, in place and in its colour.</summary>
    private static async Task CheckAsync(List<string> wrong, HeadlessChromium browser, string container, Guid id, string[] expected, string theme, CancellationToken ct)
    {
        var found = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const probe = document.createElement('span'); probe.style.backgroundColor = 'var(--wasla-action)'; document.body.appendChild(probe);
              const night = getComputedStyle(probe).backgroundColor; probe.remove();
              // A card's button is as tall as "Hazır" on the card of the preparing order; the window and Focus have 40 px or more.
              // A List line's button fills its own line but for the line's border: a phone's lines on the way are lower.
              const ready = document.querySelector('{{container}}#ordersLiveScreenHost [data-order-action="mark-ready"]');
              const least = ready ? ready.getBoundingClientRect().height : 40;
              // Cancelling an accepted order (WAS-302) stands under the products and is no step.
              return [...document.querySelectorAll('{{container}} [data-order-action]:not([data-order-action="cancel"])[data-order-id="{{id}}"]')].filter(b => b.getClientRects().length).map(b => {
                const s = getComputedStyle(b), r = b.getBoundingClientRect(), box = b.closest('.wasla-live-screen-card, .wasla-live-line, .wasla-focus-order, .modal-content').getBoundingClientRect();
                const outlined = !!b.closest('.wasla-live-line');
                return {
                  step: b.getAttribute('data-order-action') + (b.hasAttribute('data-order-variant') ? ':' + b.getAttribute('data-order-variant') : ''),
                  // The List's steps are outlined, so that New stays the one painted block (owner, 2026-12-31).
                  outlined, label: b.textContent.trim(), fill: s.backgroundColor, line: s.borderTopColor, ink: s.color, night, height: r.height, least: outlined ? Math.max(43, box.height - 1) : least,
                  cut: b.scrollWidth - b.clientWidth > 1 || b.scrollHeight - b.clientHeight > 1,
                  inside: r.left >= box.left - 0.5 && r.right <= box.right + 0.5
                };
              });
            })()
            """, ct);
        var steps = found.EnumerateArray().Select(b => b.GetProperty("step").GetString()).ToArray();
        if (!steps.SequenceEqual(expected))
            wrong.Add($"{NumberOf(id)} in {container} offers [{string.Join(", ", steps)}], not [{string.Join(", ", expected)}].");
        foreach (var button in found.EnumerateArray())
        {
            var outlined = button.GetProperty("outlined").GetBoolean();
            var fill = outlined ? "rgba(0, 0, 0, 0)" : theme == "light" ? "rgb(42, 42, 40)" : button.GetProperty("night").GetString();
            if (button.GetProperty("fill").GetString() != fill || !outlined && (button.GetProperty("line").GetString() != fill || button.GetProperty("ink").GetString() != "rgb(255, 255, 255)")
                || button.GetProperty("cut").GetBoolean() || !button.GetProperty("inside").GetBoolean() || button.GetProperty("height").GetDouble() < button.GetProperty("least").GetDouble() - 0.5)
                wrong.Add($"{NumberOf(id)} in {container}: {button}, expected {(outlined ? "an outline" : $"white on {fill}")}, whole, inside and at least as tall.");
        }
    }

    /// <summary>The Focus steps name the restaurant where it has the button, and the platform only where that reports the step.</summary>
    private static async Task CheckStepNotesAsync(List<string> wrong, HeadlessChromium browser, Guid id, string culture, CancellationToken ct)
    {
        if (culture != "tr-TR")
            return;
        var notes = await browser.EvaluateAsync<string[]>("""
            [...document.querySelectorAll('#ordersLiveFocusDetail [data-focus-step]')].slice(-2)
              .map(s => s.getAttribute('data-focus-step') + ': ' + (s.querySelector('.wasla-focus-step__note')?.textContent.trim() ?? ''))
            """, ct);
        string[]? expected =
            id == YemeksepetiReady || id == TrendyolReady ? ["Ready: Şu an", "HandedToCourier: Siz işaretlersiniz"]
            : id == RiderReady ? ["Ready: Şu an", "HandedToCourier: Platform bildirir"]
            : id == YemeksepetiOnTheWay || id == TrendyolOnTheWay ? ["HandedToCourier: Şu an", "Delivered: Siz işaretlersiniz"]
            : id == RiderOnTheWay ? ["HandedToCourier: Platform bildirdi", "Delivered: Siz işaretlersiniz"]
            : id == TrendyolCourierOnTheWay ? ["HandedToCourier: Platform bildirdi", "Delivered: Platform bildirir"]
            : null;
        if (expected is not null && !notes.SequenceEqual(expected))
            wrong.Add($"The steps of {NumberOf(id)} say [{string.Join(" | ", notes)}], not [{string.Join(" | ", expected)}].");
    }

    private const string Recorder = """
        window.__posts = [];
        const realFetch = window.fetch.bind(window);
        window.fetch = (url, options) => {
          const text = String((url && url.url) || url);
          if (options && options.method === 'POST' && !text.includes('/hubs/')) window.__posts.push(new URL(text, location.href).pathname);
          return realFetch(url, options);
        };
        """;

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, int height, string theme, string view, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync(culture, width, height, mobile: width < 768, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the Live Screen courier step checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, ct);
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>(
                $"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); localStorage.setItem('Wasla.liveScreen.viewMode', '{view}'); return true; }})()", ct);
            await started.AddScriptBeforePageScriptsAsync(Recorder, ct);
        });
    }

    private async Task OpenAsync(HeadlessChromium browser, CancellationToken ct)
    {
        var page = new Uri(_host.BaseAddress, "/orders/live-display");
        try { await browser.NavigateAsync(page, ct); }
        catch (TimeoutException) { await browser.NavigateAsync(page, ct); }
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('#ordersLiveScreenHost [data-order-id=\"{YemeksepetiReady}\"]') && !!document.querySelector('#ordersLiveScreenHost [data-order-id=\"{YemeksepetiOnTheWay}\"]')", Wait, ct),
            (_host.ServerErrors ?? "") + " The Live Screen did not show the seeded orders.");
        await browser.EvaluateAsync<bool>("document.fonts.ready.then(() => Promise.all([...document.images].map(i => i.complete || i.loading === 'lazy' ? null : new Promise(d => { i.onload = i.onerror = d; })))).then(() => true)", ct);
        await Task.Delay(300, ct);
    }

    private static async Task ScrollToAsync(HeadlessChromium browser, Guid id, CancellationToken ct)
    {
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('#ordersLiveScreenHost [data-order-id=\"{id}\"]').scrollIntoView({{ block: 'center', behavior: 'instant' }}); return true; }})()", ct);
        await Task.Delay(150, ct);
    }

    private static async Task SelectAsync(HeadlessChromium browser, Guid id, CancellationToken ct)
    {
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('[data-focus-select][data-order-id=\"{id}\"]').click(); document.activeElement?.blur(); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('#ordersLiveFocusDetail .wasla-focus-order[data-order-id=\"{id}\"]')", Wait, ct), $"The order {NumberOf(id)} did not open.");
        await Task.Delay(250, ct);
    }

    /// <summary>On a phone the opened order covers the list; on wider screens both are shown and nothing is done.</summary>
    private static async Task BackToTheListAsync(HeadlessChromium browser, CancellationToken ct)
    {
        await browser.EvaluateAsync<bool>("(() => { const b = document.querySelector('[data-focus-back]'); if (b && b.getClientRects().length) b.click(); return true; })()", ct);
        await Task.Delay(100, ct);
    }

    private static async Task OpenWindowAsync(HeadlessChromium browser, Guid id, CancellationToken ct)
    {
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('#ordersLiveScreenHost [data-order-detail=\"{id}\"]').click(); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('#ordersLiveDetailModal.show [data-order-details-actions]') && document.querySelector('#ordersLiveDetailModal').innerHTML.includes('{id}')", Wait, ct),
            $"The window of {NumberOf(id)} did not open.");
        await Task.Delay(500, ct);
    }

    private static async Task CloseWindowAsync(HeadlessChromium browser, CancellationToken ct)
    {
        await browser.EvaluateAsync<bool>("(() => { bootstrap.Modal.getInstance(document.getElementById('ordersLiveDetailModal')).hide(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync("getComputedStyle(document.getElementById('ordersLiveDetailModal')).display === 'none' && !document.querySelector('.modal-backdrop')", Wait, ct), "The window did not close.");
    }

    /// <summary>Presses the button as soon as it is there: an open panel is read again when its order changes, and is empty for a moment.</summary>
    private static async Task PressAsync(HeadlessChromium browser, string container, string action, Guid id, CancellationToken ct) =>
        Assert.True(await browser.WaitForAsync($$"""
            (() => { const b = document.querySelector('{{container}} [data-order-action="{{action}}"][data-order-id="{{id}}"]'); if (!b) return false; b.scrollIntoView({ block: 'center' }); b.click(); return true; })()
            """, Wait, ct), $"No {action} for {NumberOf(id)} in {container}.");

    private static async Task<JsonElement> DialogAsync(HeadlessChromium browser, CancellationToken ct)
    {
        Assert.True(await browser.WaitForAsync(
            "!!document.querySelector('#waslaConfirmDialog.show') && document.activeElement === document.querySelector('[data-wasla-confirm-accept]')", Wait, ct),
            "The confirmation dialog did not open.");
        await Task.Delay(350, ct);
        return await browser.EvaluateAsync<JsonElement>("""
            (() => ({
              title: document.querySelector('[data-wasla-confirm-title]').textContent,
              text: document.querySelector('#waslaConfirmDialog').textContent,
              confirm: document.querySelector('[data-wasla-confirm-accept]').textContent.trim()
            }))()
            """, ct);
    }

    /// <summary>Presses the confirm button until the dialog takes it (it ignores activation for a moment after opening).</summary>
    private static async Task AcceptAsync(HeadlessChromium browser, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var taken = await browser.EvaluateAsync<bool>("""
                (() => {
                  const a = document.querySelector('[data-wasla-confirm-accept]');
                  if (!document.querySelector('#waslaConfirmDialog.show') || a.hidden || a.disabled) return true;
                  a.click();
                  return !document.querySelector('#waslaConfirmDialog.show') || a.disabled;
                })()
                """, ct);
            if (taken) break;
            await Task.Delay(50, ct);
        }

        Assert.True(await browser.WaitForAsync("!document.querySelector('#waslaConfirmDialog.show')", Wait, ct), "The dialog did not close.");
    }

    private async Task WaitStatusAsync(Guid orderId, OrderStatus expected, CancellationToken ct)
    {
        var status = OrderStatus.New;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            status = (await ReadAsync(orderId, ct)).InternalStatus;
            if (status == expected)
                return;
            await Task.Delay(100, ct);
        }

        Assert.Fail($"The order is {status}, not {expected}. {_host.ServerErrors}");
    }

    private async Task<Order> ReadAsync(Guid orderId, CancellationToken ct)
    {
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        return await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, ct);
    }

    /// <summary>Saves the viewport as a PNG when WASLA_TEST_SCREENSHOTS names a folder; otherwise does nothing.</summary>
    private static async Task ScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS") is not { Length: > 0 } folder)
            return;
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"canli-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }

    private static void Seed(TenantDbContext db, DateTime now)
    {
        db.PrintJobs.RemoveRange(db.PrintJobs);
        db.Orders.RemoveRange(db.Orders);
        db.SaveChanges();
        db.Orders.AddRange(
            Order(Id(249), FoodPlatform.Yemeksepeti, "a319-2652-n249", OrderStatus.New, OrderFulfillmentMode.RestaurantCourier, now.AddMinutes(-2), 389m, ("Lahmacun", 3, 360m), ("Şalgam", 1, 29m)),
            Order(Preparing, FoodPlatform.TrendyolYemek, "11900003248", OrderStatus.Preparing, OrderFulfillmentMode.RestaurantCourier, now.AddMinutes(-9), 316m, ("Tavuk Dürüm", 2, 272m), ("Ayran", 1, 44m)),
            Order(YemeksepetiReady, FoodPlatform.Yemeksepeti, "a319-2652-n247", OrderStatus.ReadyForPickup, OrderFulfillmentMode.RestaurantCourier, now.AddMinutes(-16), 390m, ("Adana Kebap", 1, 280m), ("Künefe", 1, 110m)),
            Order(TrendyolReady, FoodPlatform.TrendyolYemek, "11900003246", OrderStatus.ReadyForPickup, OrderFulfillmentMode.RestaurantCourier, now.AddMinutes(-18), 240m, ("Lahmacun", 2, 240m)),
            Order(RiderReady, FoodPlatform.Yemeksepeti, "a319-2652-n245", OrderStatus.ReadyForPickup, OrderFulfillmentMode.PlatformCourier, now.AddMinutes(-21), 190m, ("Tavuk Dürüm", 1, 190m)),
            Order(PickupReady, FoodPlatform.TrendyolYemek, "11900003244", OrderStatus.ReadyForPickup, OrderFulfillmentMode.CustomerPickup, now.AddMinutes(-24), 214m, ("Tavuk Dürüm", 1, 170m), ("Ayran", 1, 44m)),
            Order(YemeksepetiOnTheWay, FoodPlatform.Yemeksepeti, "a319-2652-n243", OrderStatus.OnTheWay, OrderFulfillmentMode.RestaurantCourier, now.AddMinutes(-31), 290m, ("Mercimek Çorbası", 2, 290m)),
            Order(TrendyolOnTheWay, FoodPlatform.TrendyolYemek, "11900003242", OrderStatus.OnTheWay, OrderFulfillmentMode.RestaurantCourier, now.AddMinutes(-34), 430m, ("Tavuk Kanat", 1, 430m)),
            Order(RiderOnTheWay, FoodPlatform.Yemeksepeti, "a319-2652-n241", OrderStatus.OnTheWay, OrderFulfillmentMode.PlatformCourier, now.AddMinutes(-37), 130m, ("Çoban Salata", 1, 130m)),
            Order(TrendyolCourierOnTheWay, FoodPlatform.TrendyolYemek, "11900003240", OrderStatus.OnTheWay, OrderFulfillmentMode.PlatformCourier, now.AddMinutes(-40), 240m, ("Lahmacun", 2, 240m)));
    }

    private static Order Order(Guid id, FoodPlatform platform, string code, OrderStatus status, OrderFulfillmentMode mode, DateTime placedAt, decimal total, params (string Name, int Quantity, decimal Total)[] items)
    {
        var number = NumberOf(id);
        var order = LiveScreenFocusSeed.Order(id, number, platform, code, $"{number}", status, placedAt, total, items.Select(i => LiveScreenFocusSeed.Item(i.Name, i.Quantity, i.Total)).ToArray());
        order.FulfillmentMode = mode;
        order.CustomerName = "Kurgu Müşteri";
        order.CustomerPhone = "0850 000 00 00";
        order.ChangeVersion = 1;
        return order;
    }
}
