using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Web;
using Seed = Wasla.UnitTests.Refunds.OrderRefundScreenSeed;

namespace Wasla.UnitTests.Refunds;

/// <summary>
/// Refund requests on the running screens (WAS-379), in a real headless browser against <see cref="TenantVisualWebHost"/> with
/// invented orders and a server clock the test moves. With <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the screens are saved
/// as PNG files. Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrderRefundBrowserTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private const string Toast = "#ordersLiveRefundToast";
    private const string Chip = "#ordersLiveRefundChip";

    private readonly MovedClock _clock = new();
    private TenantVisualWebHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _host = await TenantVisualWebHost.StartAsync(seed: Seed.Fill, configureServices: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock)));
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<CentralDbContext>().PrintBridgeDevices.ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, DateTime.UtcNow.AddHours(6)));
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    /// <summary>The notice, its request, the chip it becomes, the reminder in the last hour, and its end.</summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light", "board")]
    [InlineData("tr-TR", 390, "light", "board")]
    [InlineData("tr-TR", 1440, "dark", "list")]
    [InlineData("ar-SA", 1440, "light", "focus")]
    [InlineData("ru-RU", 390, "dark", "list")]
    public async Task OnTheLiveScreen_ANoticeLeadsToTheRequest_AndComesBackInTheLastHour(string culture, int width, string theme, string view)
    {
        var name = $"{culture}-{width}-{theme}";
        await using var browser = await BrowserAsync(culture, width, theme, view);
        await browser.AddScriptBeforePageScriptsAsync("window.__rings = 0; window.Audio = function () { return { addEventListener() { }, pause() { }, play() { window.__rings++; return Promise.resolve(); } }; };", Ct);
        await LoadAsync(browser, "/orders/live-display", Toast);

        Assert.True(await ShownAsync(browser, Toast) && !await ShownAsync(browser, Chip), _host.ServerErrors);
        await AssertReadableAsync(browser, Toast);
        var text = await TextAsync(browser, Toast);
        Assert.Contains("138", text, StringComparison.Ordinal);
        Assert.Contains("Trendyol Go", text, StringComparison.Ordinal);
        Assert.Contains(culture == "ar-SA" ? "١٥٥" : "155", text, StringComparison.Ordinal);
        await SaveAsync(browser, "canli-ekran-" + name);

        await ClickAsync(browser, Toast + " [data-refund-go]");
        Assert.True(await browser.WaitForAsync(Settled("#ordersLiveDetailModal.show .wasla-refund[data-refund-state='Waiting']"), Wait, Ct), _host.ServerErrors);
        await AssertBoxAsync(browser, "#ordersLiveDetailModal .wasla-refund");
        await SaveAsync(browser, "canli-ekran-talep-" + name);

        // Opened, so it is the chip now, also after a reload; it leads to the request again.
        await ClickAsync(browser, "#ordersLiveDetailModal [data-bs-dismiss='modal']");
        Assert.True(await browser.WaitForAsync("!document.querySelector('.modal.show, .modal-backdrop')", Wait, Ct));
        await LoadAsync(browser, "/orders/live-display", Chip);
        Assert.False(await ShownAsync(browser, Toast));
        await AssertReadableAsync(browser, Chip);
        await SaveAsync(browser, "canli-ekran-satir-" + name);
        await ClickAsync(browser, Chip);
        Assert.True(await browser.WaitForAsync(Settled("#ordersLiveDetailModal.show .wasla-refund"), Wait, Ct), _host.ServerErrors);
        await ClickAsync(browser, "#ordersLiveDetailModal [data-bs-dismiss='modal']");
        Assert.True(await browser.WaitForAsync("!document.querySelector('.modal.show, .modal-backdrop')", Wait, Ct));

        // 48 minutes left: once more, and closed again it stays closed.
        _clock.Advance(TimeSpan.FromMinutes(4 * 60 - 18 - 48));
        await RefreshAsync(browser);
        Assert.True(await browser.WaitForAsync($"!document.querySelector('{Toast}').hidden && document.querySelector('{Toast}').classList.contains('is-late')", Wait, Ct));
        await AssertReadableAsync(browser, Toast);
        await SaveAsync(browser, "canli-ekran-son-saat-" + name);
        await ClickAsync(browser, Toast + " [data-refund-close]");
        await RefreshAsync(browser);
        Assert.False(await ShownAsync(browser, Toast));
        Assert.True(await ShownAsync(browser, Chip));

        _clock.Advance(TimeSpan.FromMinutes(48));
        await RefreshAsync(browser);
        Assert.False(await ShownAsync(browser, Toast) || await ShownAsync(browser, Chip));
        Assert.Equal(0, await browser.EvaluateAsync<int>("window.__rings", Ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>An order about to be cancelled goes first: its toast has the place, and the refund request waits as the chip.</summary>
    [Fact]
    public async Task TheNoticeForAnOrderAboutToBeCancelled_GoesFirst()
    {
        await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct))
        {
            db.Orders.Add(LiveScreenFocusSeed.Order(Seed.Order(160), 160, FoodPlatform.Yemeksepeti, "a1b2-1", "417", OrderStatus.New, DateTime.UtcNow.AddMinutes(-7), 90m, LiveScreenFocusSeed.Item("Ayran", 1, 90m)));
            await db.SaveChangesAsync(Ct);
        }

        await using var browser = await BrowserAsync("tr-TR", 1440, "light", "board");
        await LoadAsync(browser, "/orders/live-display", "#ordersLiveAcceptToast");
        Assert.True(await browser.WaitForAsync(Shown(Chip), Wait, Ct));
        Assert.False(await ShownAsync(browser, Toast));

        await ClickAsync(browser, "#ordersLiveAcceptToast [data-accept-toast-close]");
        Assert.True(await browser.WaitForAsync(Shown(Toast), Wait, Ct));
        Assert.False(await ShownAsync(browser, Chip));
    }

    /// <summary>The app's own toasts stand under the notice, not over it.</summary>
    [Fact]
    public async Task AnotherToast_StandsUnderTheNotice()
    {
        await using var browser = await BrowserAsync("tr-TR", 1440, "light", "board");
        await LoadAsync(browser, "/orders/live-display", Toast);

        await browser.EvaluateAsync<bool>("(() => { WaslaToast.success('Deneme'); return true; })()", Ct);

        Assert.True(await browser.WaitForAsync($"document.querySelector('.wasla-toast') && document.querySelector('.wasla-toast').getBoundingClientRect().top >= document.querySelector('{Toast}').getBoundingClientRect().bottom", Wait, Ct));
    }

    /// <summary>The line above the list opens the same side window as the order's row, which carries a mark.</summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("tr-TR", 390, "light")]
    [InlineData("ar-SA", 1440, "light")]
    [InlineData("tr-TR", 1440, "dark")]
    [InlineData("ru-RU", 390, "light")]
    public async Task OnOrders_TheLineOpensTheRequest(string culture, int width, string theme)
    {
        var name = $"{culture}-{width}-{theme}";
        await using var browser = await BrowserAsync(culture, width, theme);
        await LoadAsync(browser, "/orders?startDate=2020-01-01", "[data-refund-strip]");
        await AssertReadableAsync(browser, "[data-refund-strip]");
        await AssertReadableAsync(browser, ".wasla-orders-table .wasla-refund-mark");
        Assert.Equal(9, await browser.EvaluateAsync<int>("document.querySelectorAll('.wasla-orders-table .wasla-refund-mark').length", Ct));
        await SaveAsync(browser, "siparisler-" + name);

        await ClickAsync(browser, "[data-refund-strip] [data-refund-open]");
        Assert.True(await browser.WaitForAsync(Settled("[data-order-window] .wasla-refund[data-refund-state='Waiting']"), Wait, Ct), _host.ServerErrors);
        Assert.EndsWith(Seed.Order(Seed.Waiting).ToString(), await browser.EvaluateAsync<string>("location.pathname", Ct), StringComparison.Ordinal);
        await AssertBoxAsync(browser, "[data-order-window] .wasla-refund");
        await SaveAsync(browser, "siparisler-pencere-" + name);
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("ar-SA", 390, "dark")]
    public async Task OnThePanel_TheLineAndTheMarksStand(string culture, int width, string theme)
    {
        await using var browser = await BrowserAsync(culture, width, theme);
        await LoadAsync(browser, "/dashboard", "[data-refund-strip]");
        await AssertReadableAsync(browser, "[data-refund-strip]");
        await SaveAsync(browser, $"panel-{culture}-{width}-{theme}");
        await ClickAsync(browser, "[data-refund-strip] [data-refund-open]");
        Assert.True(await browser.WaitForAsync($"location.pathname.endsWith('{Seed.Order(Seed.Waiting)}') && !!document.querySelector('.wasla-refund')", Wait, Ct), _host.ServerErrors);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>Every state on the order's page and in the Focus panel's width, in the four languages and both themes.</summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("en-US", 1024, "dark")]
    [InlineData("ar-SA", 390, "light")]
    [InlineData("ru-RU", 390, "dark")]
    public async Task EveryState_IsReadable_OnTheOrdersPage(string culture, int width, string theme)
    {
        await using var browser = await BrowserAsync(culture, width, theme);
        foreach (var (number, state) in new[]
                 {
                     (Seed.Waiting, "Waiting"), (Seed.TimeIsUp, "TimeIsUp"), (Seed.UnderReview, "UnderReview"), (Seed.Accepted, "Accepted"), (Seed.Rejected, "Rejected"),
                     (Seed.Partly, "PartlyAccepted"), (Seed.SentAgain, "UnderReview"), (Seed.NotDecided, "NotDecided"), (Seed.Unnamed, "Accepted")
                 })
        {
            await LoadAsync(browser, $"/orders/details/{Seed.Order(number)}", $".wasla-refund[data-refund-state='{state}']");
            await AssertBoxAsync(browser, ".wasla-refund");
            await browser.EvaluateAsync<bool>("(() => { [...document.querySelectorAll('.wasla-refund')].find(e => e.getClientRects().length).scrollIntoView({ block: 'center' }); return true; })()", Ct);
            await SaveAsync(browser, $"siparis-{number}-{state}-{culture}-{width}-{theme}");
        }

        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The Focus view shows an order that has just been delivered; its request stands above the products.</summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("ar-SA", 1440, "dark")]
    public async Task InFocus_TheRequestStandsInThePanel(string culture, int width, string theme)
    {
        await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct))
            await db.Orders.Where(o => o.Id == Seed.Order(Seed.Waiting)).ExecuteUpdateAsync(s => s.SetProperty(o => o.DeliveredAt, DateTime.UtcNow.AddMinutes(-1)), Ct);
        await using var browser = await BrowserAsync(culture, width, theme, "focus");
        await LoadAsync(browser, "/orders/live-display", Toast);
        await browser.EvaluateAsync<bool>($$"""
            (() => {
              WaslaOrders.liveStore.selectOrder ? WaslaOrders.liveStore.selectOrder('{{Seed.Order(Seed.Waiting)}}') : null;
              const row = document.querySelector("#ordersLiveScreenHost [data-order-id='{{Seed.Order(Seed.Waiting)}}']");
              if (row && !row.getClientRects().length) [...document.querySelectorAll("#ordersLiveScreenHost button[aria-expanded='false']")].forEach(b => b.click());
              const again = document.querySelector("#ordersLiveScreenHost [data-order-id='{{Seed.Order(Seed.Waiting)}}']");
              if (again) (again.querySelector('button') || again).click();
              return true;
            })()
            """, Ct);
        Assert.True(await browser.WaitForAsync(Settled(".wasla-focus-order .wasla-refund"), Wait, Ct), "The order did not open in Focus. " + _host.ServerErrors);
        await AssertBoxAsync(browser, ".wasla-focus-order .wasla-refund");
        await SaveAsync(browser, $"odak-{culture}-{width}-{theme}");
    }

    /// <summary>Kitchen and Viewer see the request like everyone else; nobody has a button in it, because Wasla cannot answer yet.</summary>
    [Theory]
    [InlineData("kitchen")]
    [InlineData("viewer")]
    [InlineData(null)]
    public async Task EveryRole_SeesTheRequest_AndNobodyHasAButton(string? role)
    {
        await using var browser = await BrowserAsync("tr-TR", 1440, "light", signInAs: role);
        await LoadAsync(browser, $"/orders/details/{Seed.Order(Seed.Waiting)}", ".wasla-refund");
        await AssertBoxAsync(browser, ".wasla-refund");
        await LoadAsync(browser, "/orders/live-display", Toast);
        Assert.True(await ShownAsync(browser, Toast));
    }

    /// <summary>Nothing to open in Wasla: the notices say where the request is and have no button that does nothing.</summary>
    [Fact]
    public async Task ARequestWithoutAnOrder_HasNoButton()
    {
        await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct))
            await Seed.AddWithoutOrderAsync(db, DateTime.UtcNow.AddHours(-2), Ct);
        await using var browser = await BrowserAsync("tr-TR", 1440, "light");

        await LoadAsync(browser, "/orders", "[data-refund-strip]");
        Assert.Equal((2, 1), (await browser.EvaluateAsync<int>("document.querySelectorAll('.wasla-refund-strip__row').length", Ct), await browser.EvaluateAsync<int>("document.querySelectorAll('[data-refund-open]').length", Ct)));
        await AssertReadableAsync(browser, "[data-refund-strip]");
        await SaveAsync(browser, "siparisler-iki-talep");

        await LoadAsync(browser, "/orders/live-display", Toast);
        var text = await TextAsync(browser, Toast);
        Assert.Contains("98765432109", text, StringComparison.Ordinal);
        Assert.Contains("Wasla'da yok", text, StringComparison.Ordinal);
        Assert.False(await ShownAsync(browser, Toast + " [data-refund-go]"));
        await AssertReadableAsync(browser, Toast);
        await SaveAsync(browser, "canli-ekran-siparissiz");

        // Closed: the other request's turn, and then the chip for both.
        await ClickAsync(browser, Toast + " [data-refund-close]");
        Assert.Contains("138", await TextAsync(browser, Toast), StringComparison.Ordinal);
        await ClickAsync(browser, Toast + " [data-refund-close]");
        Assert.Contains("2 iade talebi", await TextAsync(browser, Chip), StringComparison.Ordinal);
    }

    // ---- Helpers ----------------------------------------------------------------------------------------------------

    private static string Shown(string selector) => $"(e => !!e && e.getClientRects().length > 0)(document.querySelector(\"{selector}\"))";

    private static Task<bool> ShownAsync(HeadlessChromium browser, string selector) => browser.EvaluateAsync<bool>(Shown(selector), Ct);

    private static Task<string> TextAsync(HeadlessChromium browser, string selector) => browser.EvaluateAsync<string>($"document.querySelector(\"{selector}\").innerText.replace(/\\s+/g, ' ')", Ct);

    private static async Task ClickAsync(HeadlessChromium browser, string selector) =>
        Assert.True(await browser.EvaluateAsync<bool>($"(() => {{ const e = [...document.querySelectorAll(\"{selector}\")].find(x => x.getClientRects().length); if (!e) return false; e.click(); return true; }})()", Ct), "Nothing to click: " + selector);

    /// <summary>The element is shown and has stopped moving: the same place in two looks.</summary>
    private static string Settled(string selector) => $$"""
        (() => {
          const e = document.querySelector("{{selector}}");
          if (!e || !e.getClientRects().length) return false;
          const at = JSON.stringify(e.getBoundingClientRect()), same = window.__was379At === at;
          window.__was379At = at;
          return same;
        })()
        """;

    private async Task RefreshAsync(HeadlessChromium browser)
    {
        await browser.EvaluateAsync<bool>("(() => { window.__rendered = false; document.addEventListener('wasla:live-rendered', () => { window.__rendered = true; }, { once: true }); WaslaOrders.liveStore.requestRefresh(); return true; })()", Ct);
        Assert.True(await browser.WaitForAsync("window.__rendered === true", Wait, Ct), _host.ServerErrors);
    }

    /// <summary>The box is readable, and there is nothing in it to press but the links of the photos.</summary>
    private static async Task AssertBoxAsync(HeadlessChromium browser, string selector)
    {
        await AssertReadableAsync(browser, selector);
        Assert.Equal(0, await browser.EvaluateAsync<int>($"document.querySelectorAll(\"{selector} :is(button, input, select, a:not([target='_blank'][rel~='noreferrer']))\").length", Ct));
        // The platform's host is asked for nothing: a photo is a link and no image.
        Assert.Equal(0, await browser.EvaluateAsync<int>($"document.querySelectorAll(\"{selector} img\").length", Ct));
    }

    /// <summary>Every text in the shown elements is inside the window, whole, at least 12 px, and stands out from its ground.</summary>
    private static async Task AssertReadableAsync(HeadlessChromium browser, string selector)
    {
        var faults = await browser.EvaluateAsync<string>($$"""
            (() => {
              const shown = [...document.querySelectorAll("{{selector}}")].filter(x => x.getClientRects().length);
              if (!shown.length) return 'nothing is shown';
              if (document.documentElement.scrollWidth > document.documentElement.clientWidth) return 'the page scrolls sideways';
              const canvas = document.createElement('canvas').getContext('2d', { willReadFrequently: true });
              const rgba = c => { canvas.clearRect(0, 0, 1, 1); canvas.fillStyle = '#000'; canvas.fillStyle = c; canvas.fillRect(0, 0, 1, 1); return [...canvas.getImageData(0, 0, 1, 1).data]; };
              const light = ([r, g, b]) => { const f = v => (v /= 255) <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; return 0.2126 * f(r) + 0.7152 * f(g) + 0.0722 * f(b); };
              const faults = [];
              for (const root of shown) for (const e of [root, ...root.querySelectorAll('*')]) {
                const text = [...e.childNodes].filter(n => n.nodeType === 3).map(n => n.nodeValue.trim()).join('');
                if (!text || !e.getClientRects().length || e.closest('.visually-hidden')) continue;
                const box = e.getBoundingClientRect(), style = getComputedStyle(e);
                let ground = e; while (ground.parentElement && rgba(getComputedStyle(ground).backgroundColor)[3] < 250) ground = ground.parentElement;
                const [a, b] = [light(rgba(style.color)), light(rgba(getComputedStyle(ground).backgroundColor))].sort((x, y) => y - x);
                if (box.left < -0.5 || box.right > innerWidth + 0.5) faults.push(`outside: ${text}`);
                const block = e.closest('p, li, div, button, a, section'); // an inline text is cut by the block that holds it
                if ([e, block].some(x => x && getComputedStyle(x).display !== 'inline' && x.scrollWidth > x.clientWidth + 1)) faults.push(`cut: ${text}`);
                if (parseFloat(style.fontSize) < 12) faults.push(`small (${style.fontSize}): ${text}`);
                if ((a + 0.05) / (b + 0.05) < 4.5) faults.push(`contrast ${((a + 0.05) / (b + 0.05)).toFixed(2)}: ${text}`);
              }
              return faults.join(' | ');
            })()
            """, Ct);
        Assert.True(faults.Length == 0, $"{selector}: {faults}");
    }

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, string theme, string view = "board", string? signInAs = null)
    {
        var browser = await _host.BrowserAsync(culture, width, width < 768 ? 844 : 900, mobile: width < 768, Ct, signInAs);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the refund request checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, Ct);
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), Ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); localStorage.setItem('Wasla.liveScreen.viewMode', '{view}'); return true; }})()", Ct);
        });
    }

    private async Task LoadAsync(HeadlessChromium browser, string path, string selector)
    {
        await browser.NavigateAsync(new Uri(_host.BaseAddress, path), Ct);
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, Ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be measured.");
        Assert.True(await browser.WaitForAsync($"[...document.querySelectorAll(\"{selector}\")].some(e => e.getClientRects().length)", Wait, Ct), $"{path} did not show {selector}. {_host.ServerErrors}");
    }

    private static async Task SaveAsync(HeadlessChromium browser, string name)
    {
        if (Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS") is not { Length: > 0 } folder)
            return;
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"{name}.png"), await browser.CaptureScreenshotAsync(Ct), Ct);
    }

    private sealed class MovedClock : TimeProvider
    {
        private long _shift;

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _shift));

        public void Advance(TimeSpan by) => Interlocked.Add(ref _shift, by.Ticks);
    }
}
