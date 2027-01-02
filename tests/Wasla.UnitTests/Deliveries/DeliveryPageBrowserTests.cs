using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Web;
using static Wasla.UnitTests.Deliveries.DeliveryPageSeed;

namespace Wasla.UnitTests.Deliveries;

/// <summary>
/// The assignment page (WAS-384) in a real headless Chromium browser against <see cref="TenantVisualWebHost"/>:
/// real controllers, views, scripts, stylesheets and services over seeded SQLite, with the mock platforms. With
/// <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the screens are saved as PNG files; nothing asserts on them. Skips only when
/// no Chromium browser is installed or Bootstrap cannot be loaded from its CDN.
/// </summary>
[Trait("Category", "Browser")]
public sealed class DeliveryPageBrowserTests
{
    private const string Page = "/deliveries";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string, int> Layouts() => new()
    {
        { "tr-TR", "light", 1440 },
        { "tr-TR", "dark", 1440 },
        { "tr-TR", "light", 390 },
        { "ar-SA", "light", 1280 },
        { "ru-RU", "dark", 360 },
        { "en-US", "light", 820 }
    };

    /// <summary>Two orders are chosen and given together, then taken back; the notices stand and nothing is out of the window.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task ReadyOrders_AreChosen_Given_AndTakenBack(string culture, string theme, int width)
    {
        var label = $"{culture} {theme} {width}px";
        var name = $"{culture}-{theme}-{width}";
        await using var host = await StartHostAsync();
        await using var browser = await OpenAsync(host, culture, width, theme);
        // Oldest first: 14, 12 and 11 minutes. The platform's courier, the pickup and the new order are not here.
        Assert.Equal("149,150,151", await browser.EvaluateAsync<string>("Array.from(document.querySelectorAll('input[data-pick]')).map(i => i.dataset.code).join()", Ct));
        Assert.Equal("undelivered,platform", await browser.EvaluateAsync<string>("Array.from(document.querySelectorAll('[data-delivery-notice]')).map(n => n.dataset.deliveryNotice).join()", Ct));
        Assert.Equal(2, await browser.EvaluateAsync<int>("document.querySelectorAll('.wasla-delivery-order--preparing').length", Ct));
        Assert.Equal(0, await browser.EvaluateAsync<int>("document.querySelectorAll('.wasla-delivery-order--preparing :is(input, button, a)').length", Ct));
        await AssertFitsAsync(browser, label);
        await SaveAsync(browser, $"{name}-1-notices");

        // With the keyboard: Space chooses, and the heading asks who takes them.
        await FocusAsync(browser, $"[data-pick=\"{Cash}\"]");
        await browser.PressKeyAsync(" ", shift: false, Ct);
        await browser.PressKeyAsync("Tab", shift: false, Ct);
        await browser.PressKeyAsync("Tab", shift: false, Ct);
        await browser.PressKeyAsync(" ", shift: false, Ct);
        Assert.True(await browser.WaitForAsync("document.querySelectorAll('input[data-pick]:checked').length === 2 && (matchMedia('(max-width: 767.98px)').matches ? !document.querySelector('[data-delivery-bar]').hidden : /149.*151/.test(document.querySelector('[data-delivery-question]').textContent))", Wait, Ct), $"{label}: two orders are not chosen.");
        await AssertFitsAsync(browser, label);
        await SaveAsync(browser, $"{name}-2-chosen");

        // The board is read again under the choice: it stays, and so does the focus.
        Assert.True(await browser.EvaluateAsync<bool>("WaslaOrders.table.refreshOrdersTable()", Ct));
        Assert.Equal((2, "151"), (
            await browser.EvaluateAsync<int>("document.querySelectorAll('input[data-pick]:checked').length", Ct),
            await browser.EvaluateAsync<string>("document.activeElement.dataset.code || document.activeElement.tagName", Ct)));

        if (width < 768)
        {
            await ClickAsync(browser, "[data-delivery-choose]");
            Assert.True(await browser.WaitForAsync("document.querySelectorAll('.wasla-delivery-sheet.show [data-give-to]').length === 3", Wait, Ct), $"{label}: the couriers are not offered.");
            await AssertFitsAsync(browser, label);
            await SaveAsync(browser, $"{name}-3-couriers");
            await ClickAsync(browser, $"[data-give-to=\"{Emre}\"]");
        }
        else
        {
            await ClickAsync(browser, $"[data-courier=\"{Emre}\"] [data-give]");
        }

        Assert.True(await browser.WaitForAsync($"!!document.querySelector('[data-courier=\"{Emre}\"] [data-take-back]') && !document.querySelector('[data-pick=\"{Cash}\"]') && !!document.querySelector('.wasla-toast') && !document.querySelector('.is-choosing')", Wait, Ct), $"{label}: the orders were not given. {host.ServerErrors}");
        await AssertFitsAsync(browser, label);
        await SaveAsync(browser, $"{name}-4-given");
        await ArabicNumbersBrowserTests.AssertLatinAsync(browser, label);
        Assert.Equal(2, await CountAsync(host, d => d.CourierId == Emre && d.Status == DeliveryStatus.Assigned));

        await ClickAsync(browser, $"[data-courier=\"{Emre}\"] [data-take-back]");
        Assert.True(await browser.WaitForAsync($"!document.querySelector('[data-courier=\"{Emre}\"] [data-take-back]') && !!document.querySelector('[data-pick=\"{Cash}\"]')", Wait, Ct), $"{label}: the orders were not taken back. {host.ServerErrors}");
        Assert.Equal(2, await CountAsync(host, d => d.CourierId == Emre && d.Status == DeliveryStatus.Withdrawn));
    }

    /// <summary>
    /// A delivery from start to end without a courier app, in the order's window over the page: given, left, not delivered,
    /// given again, left again, delivered. The first "left" and "delivered" are the order's own buttons.
    /// </summary>
    [Fact]
    public async Task ADelivery_RunsFromStartToEnd_WithoutACourierApp()
    {
        await using var host = await StartHostAsync(busy: false);
        await using var browser = await OpenAsync(host, "tr-TR", 1440, "light");
        await SaveAsync(browser, "tr-TR-light-1440-0-quiet");

        await ClickAsync(browser, $"[data-pick=\"{Online}\"]");
        await ClickAsync(browser, $"[data-courier=\"{Merve}\"] [data-give]");
        await ClickAsync(browser, $"[data-courier=\"{Merve}\"] .wasla-delivery-stops a");
        await ShowsAsync(browser, host, "Assigned");
        await SaveAsync(browser, "tr-TR-light-1440-5-window-assigned");

        await ClickAsync(browser, "[data-order-window] [data-order-action=\"hand-to-courier\"]");
        await ConfirmAsync(browser);
        await ShowsAsync(browser, host, "OnTheWay");

        await ClickAsync(browser, "[data-delivery-undelivered]");
        await ClickAsync(browser, "[data-reason=\"CustomerUnreachable\"]");
        await SaveAsync(browser, "tr-TR-light-1440-6-undelivered-question");
        await ConfirmAsync(browser);
        await ShowsAsync(browser, host, "Undelivered");
        await SaveAsync(browser, "tr-TR-light-1440-7-window-undelivered");
        await AssertFitsAsync(browser, "undelivered");

        // "Give to a courier again" opens the page with the order chosen, once.
        await ClickAsync(browser, "[data-delivery-give]");
        Assert.True(await browser.WaitForAsync($"document.querySelector('[data-pick=\"{Online}\"]')?.getAttribute('aria-pressed') === 'true' && location.pathname === '{Page}' && location.search === ''", Wait, Ct), "The order is not chosen again.");
        await SaveAsync(browser, "tr-TR-light-1440-8-give-again");
        await ClickAsync(browser, $"[data-courier=\"{Kaan}\"] [data-give]");
        await ClickAsync(browser, $"[data-courier=\"{Kaan}\"] .wasla-delivery-stops a");
        await ShowsAsync(browser, host, "Assigned");
        await ClickAsync(browser, "[data-delivery-step$=\"/leave\"]");
        await ConfirmAsync(browser);
        await ShowsAsync(browser, host, "OnTheWay");
        await ClickAsync(browser, "[data-order-window] [data-order-action=\"mark-delivered\"]");
        await ConfirmAsync(browser);
        await ShowsAsync(browser, host, "Delivered");
        await SaveAsync(browser, "tr-TR-light-1440-9-window-delivered");

        // Escape closes the window, the address is the page's again and the focus is on it.
        await browser.PressKeyAsync("Escape", shift: false, Ct);
        Assert.True(await browser.WaitForAsync($"!document.querySelector('[data-order-window].show') && location.pathname === '{Page}' && document.querySelector('[data-deliveries]').contains(document.activeElement) && document.querySelectorAll('.wasla-delivery-stops').length === 0", Wait, Ct), "The page is not back.");
        Assert.Equal(1, await CountAsync(host, d => d.OrderId == Online && d.Status == DeliveryStatus.Delivered && d.Attempt == 2));
    }

    /// <summary>
    /// The board is read again while the mouse is down on "Give": it stays until the button is let go, so the press counts.
    /// Let go elsewhere, nothing is given. The new board follows in both cases.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APressDuringARefresh_IsNotLost(bool letGoOnTheButton)
    {
        await using var host = await StartHostAsync(busy: false);
        await using var browser = await OpenAsync(host, "tr-TR", 1440, "light");
        await ClickAsync(browser, $"[data-pick=\"{Cash}\"]");
        await browser.EvaluateAsync<bool>("(() => { window.__board = document.querySelector('[data-delivery-board]'); return true; })()", Ct);
        var at = await browser.EvaluateAsync<JsonElement>($"(() => {{ const r = document.querySelector('[data-courier=\"{Emre}\"] [data-give]').getBoundingClientRect(); return {{ x: r.left + r.width / 2, y: r.top + r.height / 2 }}; }})()", Ct);
        var (x, y) = (at.GetProperty("x").GetDouble(), at.GetProperty("y").GetDouble());

        await browser.PressMouseAsync(x, y, Ct);
        await browser.EvaluateAsync<bool>("(() => { window.__read = false; WaslaOrders.table.refreshOrdersTable().then(() => { window.__read = true; }); return true; })()", Ct);
        Assert.True(await browser.WaitForAsync("performance.getEntriesByType('resource').some(r => r.name.endsWith('/deliveries/board') && r.responseEnd > 0)", Wait, Ct), "The board was not read again.");
        await Task.Delay(500, Ct);
        Assert.True(await browser.EvaluateAsync<bool>("window.__board.isConnected && !window.__read", Ct), "The board was replaced under the press.");
        await browser.ReleaseMouseAsync(letGoOnTheButton ? x : 5, letGoOnTheButton ? y : 5, Ct);

        Assert.True(await browser.WaitForAsync("window.__read && !window.__board.isConnected", Wait, Ct), "The board did not follow after the press.");
        if (letGoOnTheButton)
            Assert.True(await browser.WaitForAsync($"!!document.querySelector('[data-courier=\"{Emre}\"] [data-take-back]')", Wait, Ct), $"The press was lost. {host.ServerErrors}");
        Assert.Equal(letGoOnTheButton ? 1 : 0, await CountAsync(host, d => d.OrderId == Cash));
    }

    /// <summary>
    /// The owner's decision of 2026-12-28: an undelivered order can be closed while the package is closed. The Orders list
    /// names it until then, and offers no way to a courier.
    /// </summary>
    [Fact]
    public async Task WithoutThePackage_AnUndeliveredOrder_IsClosedFromTheOrdersList()
    {
        await using var host = await StartHostAsync();
        await SetPackageAsync(host, CourierPackage.Closed);
        await using var browser = await OpenAsync(host, "tr-TR", 1440, "light", "/orders");
        Assert.Equal(CameBack.ToString(), await browser.EvaluateAsync<string>("Array.from(document.querySelectorAll('[data-undelivered-strip] [data-order-id]')).map(r => r.dataset.orderId).join()", Ct));
        await AssertFitsAsync(browser, "strip");
        await SaveAsync(browser, "tr-TR-light-1440-10-orders-strip");

        await ClickAsync(browser, "[data-undelivered-strip] [data-order-open]");
        await ShowsAsync(browser, host, "Undelivered");
        Assert.Equal(0, await browser.EvaluateAsync<int>("document.querySelectorAll('[data-delivery-give], [data-delivery-step^=\"/deliveries\"], a[href^=\"/deliveries\"]').length", Ct));
        await SaveAsync(browser, "tr-TR-light-1440-11-closed-package");
        await ClickAsync(browser, "[data-delivery-step$=\"/close-undelivered\"]");
        await ConfirmAsync(browser);
        Assert.True(await browser.WaitForAsync("document.querySelector('[data-order-window] [data-od-sheet]')?.dataset.orderStatus === 'Failed' && !document.querySelector('[data-order-window] [data-order-delivery]')", Wait, Ct), $"The order was not closed. {host.ServerErrors}");

        // The notice goes with the order, without a reload.
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-undelivered-host]') && !document.querySelector('[data-undelivered-strip]')", Wait, Ct), "The notice is still there.");
    }

    /// <summary>The order page and its phone layout, in the other languages and at night.</summary>
    [Theory]
    [InlineData("tr-TR", "dark", 1440)]
    [InlineData("ar-SA", "light", 1280)]
    [InlineData("ru-RU", "light", 360)]
    public async Task TheOrderPage_ShowsTheDelivery(string culture, string theme, int width)
    {
        await using var host = await StartHostAsync();
        foreach (var (order, notice) in new[] { (CameBack, "undelivered"), (Unanswered, "platform") })
        {
            await using var browser = await OpenAsync(host, culture, width, theme, $"/orders/details/{order}");
            Assert.True(await browser.WaitForAsync($"Array.from(document.querySelectorAll('[data-delivery-notice=\"{notice}\"]')).some(n => n.offsetParent)", Wait, Ct), $"{culture}: no notice.");
            await AssertFitsAsync(browser, $"{culture} {width}");
            await SaveAsync(browser, $"{culture}-{theme}-{width}-page-{notice}");
        }
    }

    /// <summary>The package closed while the page was open: the next reading leaves it.</summary>
    [Fact]
    public async Task WhenThePackageCloses_AnOpenPageLeaves()
    {
        await using var host = await StartHostAsync();
        await using var browser = await OpenAsync(host, "tr-TR", 1280, "light");
        await SetPackageAsync(host, CourierPackage.Closed);

        await ClickAsync(browser, $"[data-courier=\"{Kaan}\"] [data-take-back]");

        Assert.True(await browser.WaitForAsync("document.readyState === 'complete' && !document.querySelector('[data-deliveries]')", Wait, Ct), "The page is still open.");
        Assert.Equal(1, await CountAsync(host, d => d.Id == WithKaanDelivery && d.Status == DeliveryStatus.Assigned));
    }

    private static async Task<TenantVisualWebHost> StartHostAsync(bool busy = true)
    {
        var host = await TenantVisualWebHost.StartAsync(seed: (db, now) => Fill(db, now, busy));
        await SetPackageAsync(host, CourierPackage.Basic);
        return host;
    }

    private static async Task SetPackageAsync(TenantVisualWebHost host, CourierPackage package)
    {
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<CentralDbContext>().Tenants
            .Where(t => t.Id == TenantVisualWebHost.TenantId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.CourierPackage, package), Ct);
    }

    private static async Task<int> CountAsync(TenantVisualWebHost host, System.Linq.Expressions.Expression<Func<Delivery, bool>> which)
    {
        using var scope = host.Services.CreateScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct);
        return await db.Deliveries.CountAsync(which, Ct);
    }

    private static async Task<HeadlessChromium> OpenAsync(TenantVisualWebHost host, string culture, int width, string theme, string page = Page)
    {
        var browser = await host.BrowserAsync(culture, width, width < 768 ? 844 : 900, mobile: width < 768, Ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser checks.");

        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, Ct);
            await started.NavigateAsync(new Uri(host.BaseAddress, "/css/site.css"), Ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); return true; }})()", Ct);
            await started.NavigateAsync(new Uri(host.BaseAddress, page), Ct);
            if (!await started.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, Ct))
                Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
            Assert.True(await started.WaitForAsync("document.readyState === 'complete' && !!window.bootstrap && !!window.WaslaConfirm && !!window.WaslaOrders", Wait, Ct), $"The page did not finish loading. {host.ServerErrors}");
        });
    }

    /// <summary>The window shows the order's delivery in this state.</summary>
    private static async Task ShowsAsync(HeadlessChromium browser, TenantVisualWebHost host, string status)
    {
        if (await browser.WaitForAsync($"document.querySelector('[data-order-window].show [data-delivery-status]')?.dataset.deliveryStatus === '{status}' && !document.querySelector('.modal.show, .modal-backdrop')", Wait, Ct))
            return;

        await SaveAsync(browser, $"failed-{status}");
        var seen = await browser.EvaluateAsync<string>("[document.querySelector('[data-order-window]')?.className, document.querySelector('[data-order-window] [data-delivery-status]')?.dataset.deliveryStatus, document.querySelector('.modal.show')?.textContent, ...Array.from(document.querySelectorAll('.wasla-toast')).map(t => t.textContent)].join(' | ').replace(/\\s+/g, ' ')", Ct);
        Assert.Fail($"The window does not show {status}: {seen}. {host.ServerErrors}");
    }

    private static async Task ConfirmAsync(HeadlessChromium browser)
    {
        Assert.True(await browser.WaitForAsync("document.querySelector('#waslaConfirmDialog').classList.contains('show')", Wait, Ct), "Nothing was asked.");
        await ClickAsync(browser, "[data-wasla-confirm-accept]");
    }

    private static async Task FocusAsync(HeadlessChromium browser, string selector) =>
        Assert.True(await browser.EvaluateAsync<bool>($"(() => {{ const e = document.querySelector({JsonSerializer.Serialize(selector)}); e.focus(); return document.activeElement === e; }})()", Ct), $"{selector} takes no focus.");

    /// <summary>Nothing scrolls sideways, and no text or button leaves its card or the window.</summary>
    private static async Task AssertFitsAsync(HeadlessChromium browser, string label)
    {
        await Task.Delay(400, Ct);
        var problems = await browser.EvaluateAsync<string>("""
            (() => {
              const problems = [];
              const root = document.documentElement;
              if (root.scrollWidth > root.clientWidth + 1) problems.push('page scrolls sideways: ' + root.scrollWidth + ' > ' + root.clientWidth);
              document.querySelectorAll('.wasla-delivery-courier, .wasla-delivery-order, .wasla-delivery-notice, .wasla-delivery-bar, .wasla-delivery-sheet.show, .wasla-delivery-tabs, .wasla-od-delivery, .wasla-undelivered-strip').forEach(card => {
                if (!card.offsetParent && getComputedStyle(card).position !== 'fixed') return;
                const c = card.getBoundingClientRect();
                card.querySelectorAll('a, button, h2, h3, p, span, li').forEach(el => {
                  const r = el.getBoundingClientRect();
                  if (r.width === 0 || el.closest('.visually-hidden') || getComputedStyle(el).visibility === 'hidden') return;
                  if (r.left < c.left - 1 || r.right > c.right + 1) problems.push(card.className + ' > ' + (el.className || el.tagName) + ': ' + Math.round(r.left) + '..' + Math.round(r.right) + ' in ' + Math.round(c.left) + '..' + Math.round(c.right));
                });
              });
              return problems.join('; ');
            })()
            """, Ct);
        Assert.True(problems.Length == 0, $"{label}: {problems}");
    }

    /// <summary>A real click in the middle of the element, once it is there and nothing covers it.</summary>
    private static async Task ClickAsync(HeadlessChromium browser, string selector)
    {
        var s = JsonSerializer.Serialize(selector);
        Assert.True(await browser.WaitForAsync(
            $"(() => {{ const e = document.querySelector({s}); if (!e) return false; e.scrollIntoView({{ block: 'center', behavior: 'instant' }}); const r = e.getBoundingClientRect(); const h = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2); return r.width > 0 && !!h && (e === h || e.contains(h)); }})()", Wait, Ct),
            $"{selector} cannot be clicked.");
        // The confirmation dialog ignores a press in its first quarter second.
        await Task.Delay(300, Ct);
        var at = await browser.EvaluateAsync<JsonElement>($"(() => {{ const r = document.querySelector({s}).getBoundingClientRect(); return {{ x: r.left + r.width / 2, y: r.top + r.height / 2 }}; }})()", Ct);
        await browser.ClickAtAsync(at.GetProperty("x").GetDouble(), at.GetProperty("y").GetDouble(), Ct);
    }

    private static async Task SaveAsync(HeadlessChromium browser, string name)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        await Task.Delay(350, Ct);
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"teslimat-{name}.png"), await browser.CaptureScreenshotAsync(Ct), Ct);
    }
}
