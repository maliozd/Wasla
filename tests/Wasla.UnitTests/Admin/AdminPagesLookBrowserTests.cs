using System.Text.Json;
using Wasla.Domain.Enums;

namespace Wasla.UnitTests.Admin;

/// <summary>
/// The overview and the tenant page in a real headless Chromium browser: every visible text keeps WCAG AA contrast in
/// both themes, on a desktop and on a phone, and the menu stays in the window while a long page scrolls. Skips only when
/// no Chromium browser is installed or Bootstrap cannot be loaded from its CDN.
/// </summary>
[Trait("Category", "Browser")]
public sealed class AdminPagesLookBrowserTests : IAsyncLifetime
{
    // Text whose contrast with the colour behind it is below 4.5:1, as "text ratio". Translucent layers are blended.
    private const string WeakText = """
        (() => {
          const canvas = document.createElement('canvas'); canvas.width = canvas.height = 1;
          const g = canvas.getContext('2d', { willReadFrequently: true });
          const rgba = c => { g.clearRect(0, 0, 1, 1); g.fillStyle = c; g.fillRect(0, 0, 1, 1); return [...g.getImageData(0, 0, 1, 1).data]; };
          const behind = e => {
            const layers = [];
            for (let n = e; n; n = n.parentElement) { const c = rgba(getComputedStyle(n).backgroundColor); if (c[3]) { layers.push(c); if (c[3] === 255) break; } }
            return layers.reverse().reduce((o, c) => o.map((v, i) => v * (1 - c[3] / 255) + c[i] * c[3] / 255), [255, 255, 255]);
          };
          const light = c => { const f = v => { v /= 255; return v <= .03928 ? v / 12.92 : ((v + .055) / 1.055) ** 2.4; }; return .2126 * f(c[0]) + .7152 * f(c[1]) + .0722 * f(c[2]); };
          const weak = [], walk = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
          let read = 0;
          while (walk.nextNode()) {
            const text = walk.currentNode.textContent.trim(), e = walk.currentNode.parentElement;
            if (!text || e.closest('script, style, .visually-hidden, .modal, thead')) continue;
            const box = e.getBoundingClientRect();
            if (!box.width || !box.height || box.right <= 0 || box.left >= innerWidth || getComputedStyle(e).visibility === 'hidden') continue;
            read++;
            const a = light(rgba(getComputedStyle(e).color)), b = light(behind(e));
            const ratio = (Math.max(a, b) + .05) / (Math.min(a, b) + .05);
            if (ratio < 4.5) weak.push(text.slice(0, 40) + ' ' + ratio.toFixed(2));
          }
          return { read, weak };
        })()
        """;

    private readonly CentralTestDatabase _central = new();
    private readonly RecordingTenantDbFactory _tenants = new();
    private AdminWebHost _host = null!;
    private Guid _tenant;

    public async ValueTask InitializeAsync()
    {
        var now = DateTime.UtcNow;
        _tenant = _central.AddTenant("usta-doner", name: "Usta Döner", planCode: "Pro").Id;
        _central.AddTenant("closed", isActive: false);
        _central.AddTenant("failed", createdAt: now.AddDays(-2), lastMigrationResult: SecretMarkers.MigrationFailureText);
        foreach (var (name, seen) in new (string, DateTime?)[] { ("online", now), ("stale", now.AddMinutes(-3)), ("offline", now.AddHours(-3)), ("never", null) })
            _central.AddDevice(_tenant, name, true, seen);
        _central.AddRegistration("late", PendingRegistrationStatus.PaymentSucceeded, paymentSucceededAt: now.AddDays(-3));
        _central.AddRegistration("fresh", PendingRegistrationStatus.PaymentSucceeded, paymentSucceededAt: now.AddHours(-1));
        _tenants.CreateTenantDatabase(_tenant);
        _tenants.Seed(_tenant, db => TenantSeed.HealthyTenant(db, now, TenantOperationalMode.Setup));
        _host = await AdminWebHost.StartAsync(_central, _tenants);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _tenants.Dispose();
        _central.Dispose();
    }

    [Theory]
    [InlineData("light", 1440)]
    [InlineData("dark", 1440)]
    [InlineData("light", 390)]
    [InlineData("dark", 390)]
    public async Task EveryText_KeepsReadableContrast(string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(ct);
        await browser.SetViewportAsync(width, 900, mobile: width < 992, ct);
        await LoadAsync(browser, "/admin", ct);
        await browser.EvaluateAsync<bool>($"(() => {{ localStorage.setItem('Wasla.theme', '{theme}'); return true; }})()", ct);

        foreach (var path in new[] { "/admin", $"/admin/restaurants/{_tenant}" })
        {
            await LoadAsync(browser, path, ct);
            Assert.Equal(theme, await browser.EvaluateAsync<string>("document.documentElement.getAttribute('data-bs-theme')", ct));
            await browser.EvaluateAsync<bool>("(() => { document.querySelectorAll('details').forEach(d => d.open = true); return true; })()", ct);

            var result = await browser.EvaluateAsync<JsonElement>(WeakText, ct);

            Assert.True(result.GetProperty("read").GetInt32() > 40, $"{path} {theme} {width}px: too little text was read");
            Assert.True(result.GetProperty("weak").GetArrayLength() == 0, $"{path} {theme} {width}px: {result.GetProperty("weak")}");
        }
    }

    [Fact]
    public async Task OnADesktop_TheMenuStaysInTheWindow_WhileThePageScrolls()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(ct);
        await browser.SetViewportAsync(1280, 640, mobile: false, ct);
        await LoadAsync(browser, $"/admin/restaurants/{_tenant}", ct);

        await browser.WheelAsync(900, 400, 600, ct);
        Assert.True(await browser.WaitForAsync("window.scrollY > 200", TimeSpan.FromSeconds(3), ct), "The page did not scroll.");

        var menu = await browser.EvaluateAsync<JsonElement>(
            "(() => { const b = document.getElementById('app-sidebar-tenant').getBoundingClientRect(); return { top: b.top, bottom: b.bottom }; })()", ct);
        Assert.InRange(menu.GetProperty("top").GetDouble(), -1, 1);
        Assert.InRange(menu.GetProperty("bottom").GetDouble(), 639, 641);
    }

    private async Task<HeadlessChromium> BrowserAsync(CancellationToken ct)
    {
        var executable = HeadlessChromium.FindExecutable();
        if (executable is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser checks.");

        using var session = await _host.SignedInAdminAsync("tr-TR");
        var browser = await HeadlessChromium.StartAsync(executable, ct);
        return await browser.SetUpAsync(async started =>
        {
            foreach (var cookie in session.Cookies)
                await started.SetCookieAsync(_host.BaseAddress, cookie.Name, cookie.Value, ct);
        });
    }

    private async Task LoadAsync(HeadlessChromium browser, string path, CancellationToken ct)
    {
        await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct);
        if (!await browser.WaitForAsync("!!window.bootstrap && getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", TimeSpan.FromSeconds(15), ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the pages cannot be measured.");
        await Task.Delay(300, ct);
    }
}
