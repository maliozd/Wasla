using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Web;

namespace Wasla.UnitTests.Couriers;

/// <summary>
/// WAS-381 in a real headless Chromium browser against <see cref="TenantVisualWebHost"/> (real controller, view, script,
/// stylesheets and services over seeded SQLite). The Owner adds a courier, sees the QR code and the digits, a phone uses
/// them while the dialog is open and the page says so; a new code replaces the one on the screen, an ended one says it,
/// and a courier with packages is removed. Turkish at desktop and (dark) at phone width, Arabic right to left, and Russian, whose words are the longest, on the smallest phone. With
/// <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the screens are saved as PNG files; nothing asserts on them. Skips only
/// when no Chromium browser is installed or Bootstrap cannot be loaded from its CDN.
/// </summary>
[Trait("Category", "Browser")]
public sealed class CourierPageBrowserTests
{
    private const string Page = "/deliveries/couriers";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    public static TheoryData<string, string, int> Layouts() => new()
    {
        { "tr-TR", "light", 1440 },
        { "tr-TR", "dark", 390 },
        { "ar-SA", "light", 1024 },
        { "ru-RU", "dark", 360 }
    };

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheOwner_AddsACourier_SeesThePhoneConnect_AndRemovesOne(string culture, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px";
        await using var host = await StartHostAsync(ct);
        await using var browser = await OpenAsync(host, culture, width, theme, ct);
        await AssertFitsAsync(browser, label, ct);
        await SaveAsync(browser, $"{culture}-{theme}-{width}-1-empty", ct);

        // A missing name is said at the field, and the dialog stays.
        await ClickAsync(browser, "[data-courier-add]", ct);
        Assert.True(await browser.WaitForAsync("document.activeElement === document.querySelector('[data-courier-field=\"name\"]')", Wait, ct), $"{label}: the name does not have the focus.");
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync("document.querySelector('[data-courier-field=\"name\"]').getAttribute('aria-invalid') === 'true' && document.querySelector('[data-courier-error=\"name\"]').textContent.length > 0", Wait, ct), $"{label}: the missing name was not said.");
        await SaveAsync(browser, $"{culture}-{theme}-{width}-2-name-missing", ct);

        await browser.InsertTextAsync("Okan Şen", ct);
        Assert.True(await browser.WaitForAsync("!document.querySelector('[data-courier-field=\"name\"]').hasAttribute('aria-invalid')", Wait, ct), $"{label}: the error stays while the name is typed.");
        await SaveAsync(browser, $"{culture}-{theme}-{width}-3-add", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        var first = await ShownCodeAsync(browser, "", label, ct);
        await AssertFitsAsync(browser, label, ct);
        await SaveAsync(browser, $"{culture}-{theme}-{width}-4-code", ct);

        // A new code takes the old one's place; the old one connects nobody.
        await ClickAsync(browser, "[data-courier-new-code]", ct);
        var second = await ShownCodeAsync(browser, first, label, ct);
        using var scope = host.Services.CreateScope();
        var phones = scope.ServiceProvider.GetRequiredService<ICourierPhoneAccess>();
        Assert.Equal(CourierConnectOutcome.InvalidCode, (await phones.ConnectAsync(first, "203.0.113.7", ct)).Outcome);
        Assert.Equal(CourierConnectOutcome.Connected, (await phones.ConnectAsync(second, "203.0.113.7", ct)).Outcome);
        Assert.True(await browser.WaitForAsync("!document.querySelector('[data-courier-step=\"connected\"]').hidden", Wait, ct), $"{label}: the page did not say that the phone connected.");
        Assert.Equal("", await browser.EvaluateAsync<string>("document.querySelector('[data-courier-digits]').textContent + (document.querySelector('[data-courier-qr-image]').getAttribute('src') || '')", ct));
        await SaveAsync(browser, $"{culture}-{theme}-{width}-5-connected", ct);

        // Closing shows the courier as connected and puts the focus back on the page.
        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-courier-connected=\"true\"]') && !document.querySelector('.modal.show') && document.activeElement === document.querySelector('[data-courier-add]')", Wait, ct), $"{label}: the list or the focus is not back.");

        // The busy restaurant: one courier with packages, one without a phone number, one waiting.
        await SeedCouriersAsync(host, ct);
        await browser.NavigateAsync(new Uri(host.BaseAddress, Page), ct);
        Assert.True(await browser.WaitForAsync("document.readyState === 'complete' && !!window.WaslaConfirm && document.querySelectorAll('[data-courier]').length === 4", Wait, ct), $"{label}: the list is not complete.");
        await AssertFitsAsync(browser, label, ct);
        await SaveAsync(browser, $"{culture}-{theme}-{width}-6-list", ct);

        const string emre = "[data-courier-name=\"Emre Yıldız\"]";
        await ClickAsync(browser, $"{emre} [data-courier-menu]", ct);
        Assert.True(await browser.WaitForAsync($"document.querySelector('{emre} .dropdown-menu').classList.contains('show')", Wait, ct), $"{label}: the menu did not open.");
        await Task.Delay(200, ct);
        await AssertFitsAsync(browser, label, ct);
        await SaveAsync(browser, $"{culture}-{theme}-{width}-7-menu", ct);

        await ClickAsync(browser, $"{emre} [data-courier-action=\"remove\"]", ct);
        Assert.True(await browser.WaitForAsync("document.querySelector('#waslaConfirmDialog').classList.contains('show') && !document.querySelector('[data-wasla-confirm-hint]').hidden", Wait, ct), $"{label}: the question or its packages are missing.");
        await Task.Delay(500, ct);
        await SaveAsync(browser, $"{culture}-{theme}-{width}-8-remove", ct);
        await ClickAsync(browser, "[data-wasla-confirm-accept]", ct);
        Assert.True(await browser.WaitForAsync($"!document.querySelector('{emre}') && !document.querySelector('.modal.show') && !!document.querySelector('.wasla-toast')", Wait, ct), $"{label}: the courier is still there. {host.ServerErrors}");
        await SaveAsync(browser, $"{culture}-{theme}-{width}-9-removed", ct);
    }

    /// <summary>The page was open while the package closed: the next press leaves it, and the address is gone.</summary>
    [Fact]
    public async Task WhenThePackageCloses_AnOpenPageLeaves()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ct);
        await SeedCouriersAsync(host, ct);
        await using var browser = await OpenAsync(host, "tr-TR", 1280, "light", ct);
        await SetPackageAsync(host, CourierPackage.Closed, ct);

        await ClickAsync(browser, "[data-courier-menu]", ct);
        await ClickAsync(browser, "[data-courier-action=\"code\"]", ct);

        Assert.True(await browser.WaitForAsync("document.readyState === 'complete' && !document.querySelector('[data-couriers]')", Wait, ct), "The courier page is still open.");
    }

    /// <summary>An expired code is covered and said, and the same dialog gives a new one.</summary>
    [Fact]
    public async Task AnEndedCode_IsSaid_AndReplaced()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ct);
        await SeedCouriersAsync(host, ct);
        await using var browser = await OpenAsync(host, "tr-TR", 1280, "light", ct);
        const string merve = "[data-courier-name=\"Merve Aksoy\"]";
        await ClickAsync(browser, $"{merve} [data-courier-menu]", ct);
        await ClickAsync(browser, $"{merve} [data-courier-action=\"code\"]", ct);
        var code = await ShownCodeAsync(browser, "", "ended", ct);

        using (var scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<CentralDbContext>().CourierPhones
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.CodeExpiresAtUtc, DateTime.UtcNow.AddMinutes(-1)), ct);
        }

        Assert.True(await browser.WaitForAsync("!document.querySelector('[data-courier-ended]').hidden", Wait, ct), "The expired code was not said.");
        await SaveAsync(browser, "tr-TR-light-1280-code-ended", ct);
        await ClickAsync(browser, "[data-courier-new-code]", ct);
        await ShownCodeAsync(browser, code, "ended", ct);
        Assert.True(await browser.EvaluateAsync<bool>("document.querySelector('[data-courier-ended]').hidden", ct));
    }

    private static async Task<TenantVisualWebHost> StartHostAsync(CancellationToken ct)
    {
        var host = await TenantVisualWebHost.StartAsync();
        await SetPackageAsync(host, CourierPackage.Basic, ct);
        return host;
    }

    private static async Task SetPackageAsync(TenantVisualWebHost host, CourierPackage package, CancellationToken ct)
    {
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<CentralDbContext>().Tenants
            .Where(t => t.Id == TenantVisualWebHost.TenantId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.CourierPackage, package), ct);
    }

    /// <summary>Emre: connected, one package at the restaurant and one on the way. Merve and Kaan have no phone connected.</summary>
    private static async Task SeedCouriersAsync(TenantVisualWebHost host, CancellationToken ct)
    {
        using var scope = host.Services.CreateScope();
        var couriers = scope.ServiceProvider.GetRequiredService<ICourierManagementService>();
        var added = (await couriers.AddAsync(TenantVisualWebHost.TenantId, "Emre Yıldız", "0500 000 00 01", ct)).Code!;
        await scope.ServiceProvider.GetRequiredService<ICourierPhoneAccess>().ConnectAsync(added.QrText, "203.0.113.8", ct);
        await couriers.AddAsync(TenantVisualWebHost.TenantId, "Merve Aksoy", "0500 000 00 03", ct);
        await couriers.AddAsync(TenantVisualWebHost.TenantId, "Kaan Demir", null, ct);

        await using var db = await scope.ServiceProvider.GetRequiredService<Wasla.Infrastructure.Persistence.Tenant.ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        var now = DateTime.UtcNow;
        var orders = await db.Orders.OrderBy(o => o.Id).Select(o => o.Id).Take(4).ToListAsync(ct);
        var trip = new DeliveryTrip { CourierId = added.CourierId, StartedAt = now };
        db.DeliveryTrips.Add(trip);
        db.Deliveries.AddRange(
            new Delivery { OrderId = orders[0], CourierId = added.CourierId, Attempt = 1, Status = DeliveryStatus.Assigned, AssignedAt = now },
            new Delivery { OrderId = orders[1], CourierId = added.CourierId, Attempt = 1, Status = DeliveryStatus.OnTheWay, TripId = trip.Id, AssignedAt = now, DepartedAt = now },
            new Delivery { OrderId = orders[2], CourierId = added.CourierId, Attempt = 1, Status = DeliveryStatus.Delivered, AssignedAt = now, DeliveredAt = now },
            new Delivery { OrderId = orders[3], CourierId = added.CourierId, Attempt = 1, Status = DeliveryStatus.Delivered, AssignedAt = now, DeliveredAt = now });
        await db.SaveChangesAsync(ct);
    }

    private static async Task<HeadlessChromium> OpenAsync(TenantVisualWebHost host, string culture, int width, string theme, CancellationToken ct)
    {
        var browser = await host.BrowserAsync(culture, width, 860, mobile: width < 768, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser checks.");

        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, ct);
            await started.NavigateAsync(new Uri(host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); return true; }})()", ct);
            await started.NavigateAsync(new Uri(host.BaseAddress, Page), ct);
            if (!await started.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
                Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
            Assert.True(await started.WaitForAsync("document.readyState === 'complete' && !!window.bootstrap && !!window.waslaCouriersOptions", Wait, ct), $"The page did not finish loading. {host.ServerErrors}");
        });
    }

    /// <summary>The digits on the screen once they differ from <paramref name="before"/>, with the QR code drawn.</summary>
    private static async Task<string> ShownCodeAsync(HeadlessChromium browser, string before, string label, CancellationToken ct)
    {
        Assert.True(await browser.WaitForAsync(
            "(() => { const d = document.querySelector('[data-courier-digits]').textContent; const q = document.querySelector('[data-courier-qr-image]');"
            + $" return !document.querySelector('[data-courier-step=\"code\"]').hidden && /^\\d{{3}} \\d{{3}}$/.test(d) && d !== {JsonSerializer.Serialize(before)} && q.complete && q.naturalWidth > 0; }})()", Wait, ct),
            $"{label}: no new code on the screen.");
        return await browser.EvaluateAsync<string>("document.querySelector('[data-courier-digits]').textContent", ct);
    }

    /// <summary>Nothing scrolls sideways, an open dialog or menu is inside the window, and nothing (the sidebar) covers the dialog.</summary>
    private static async Task AssertFitsAsync(HeadlessChromium browser, string label, CancellationToken ct)
    {
        await Task.Delay(400, ct);
        Assert.Equal("", await browser.EvaluateAsync<string>("""
            (() => {
              const problems = [];
              const root = document.documentElement;
              if (root.scrollWidth > root.clientWidth + 1) problems.push('page scrolls sideways: ' + root.scrollWidth + ' > ' + root.clientWidth);
              document.querySelectorAll('.modal.show .modal-content, .dropdown-menu.show').forEach(el => {
                const r = el.getBoundingClientRect();
                if (r.left < -1 || r.right > root.clientWidth + 1) problems.push(el.className + ' is outside: ' + r.left + '..' + r.right);
              });
              document.querySelectorAll('.modal.show .modal-content').forEach(el => {
                const r = el.getBoundingClientRect();
                [[r.left + 12, r.top + 12], [r.right - 12, r.top + 12], [r.left + 12, r.bottom - 12], [r.right - 12, r.bottom - 12]].forEach(([x, y]) => {
                  const top = document.elementFromPoint(x, y);
                  if (top && !el.contains(top)) problems.push('the dialog is covered at ' + Math.round(x) + ',' + Math.round(y) + ' by ' + top.className);
                });
              });
              return problems.join('; ');
            })()
            """, ct));
    }

    /// <summary>A real click in the middle of the element, once it is there and nothing covers it.</summary>
    private static async Task ClickAsync(HeadlessChromium browser, string selector, CancellationToken ct)
    {
        var s = JsonSerializer.Serialize(selector);
        Assert.True(await browser.WaitForAsync(
            $"(() => {{ const e = document.querySelector({s}); if (!e) return false; e.scrollIntoView({{ block: 'nearest', behavior: 'instant' }}); const r = e.getBoundingClientRect(); const h = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2); return r.width > 0 && !!h && (e === h || e.contains(h)); }})()", Wait, ct),
            $"{selector} cannot be clicked.");
        // The confirmation dialog ignores a press in its first quarter second.
        await Task.Delay(300, ct);
        var at = await browser.EvaluateAsync<JsonElement>($"(() => {{ const r = document.querySelector({s}).getBoundingClientRect(); return {{ x: r.left + r.width / 2, y: r.top + r.height / 2 }}; }})()", ct);
        await browser.ClickAtAsync(at.GetProperty("x").GetDouble(), at.GetProperty("y").GetDouble(), ct);
    }

    /// <summary>Saves the viewport as a PNG when WASLA_TEST_SCREENSHOTS names a folder; otherwise does nothing.</summary>
    private static async Task SaveAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        await Task.Delay(350, ct);
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"was-381-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }
}
