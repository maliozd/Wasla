using System.Text.Json;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Wasla.UnitTests.Contact;

namespace Wasla.UnitTests.Admin;

/// <summary>
/// Renders the real Admin pages in a headless Chromium browser (Edge or Chrome) and measures them. AdminLTE's live
/// region used <c>left: -10000px</c>, which in a right-to-left document produced about 10,000px of page-level
/// horizontal overflow; on phones the RTL sidebar also covered the content. Skips only when no Chromium browser is
/// installed (set <see cref="HeadlessChromium.BrowserVariable"/> to point at one) or AdminLTE cannot be loaded.
/// </summary>
[Trait("Category", "Browser")]
public sealed class AdminRtlLayoutBrowserTests : IAsyncLifetime
{
    private static readonly (int Width, int Height, bool Mobile)[] Viewports = [(375, 812, true), (1366, 860, false)];

    private const string Metrics = """
        (() => {
          const root = document.documentElement;
          const live = document.getElementById('live-region');
          const style = live && getComputedStyle(live);
          const rect = live && live.getBoundingClientRect();
          const sidebar = document.querySelector('.app-sidebar').getBoundingClientRect();
          return {
            dir: root.dir,
            innerWidth: window.innerWidth,
            clientWidth: root.clientWidth,
            scrollWidth: root.scrollWidth,
            liveRole: live && live.getAttribute('role'),
            liveAriaLive: live && live.getAttribute('aria-live'),
            liveDisplay: style && style.display,
            liveVisibility: style && style.visibility,
            liveClipPath: style && style.clipPath,
            liveLeft: rect && rect.left,
            liveRight: rect && rect.right,
            sidebarLeft: sidebar.left,
            sidebarRight: sidebar.right
          };
        })()
        """;

    private readonly CentralTestDatabase _central = new();
    private readonly RecordingTenantDbFactory _tenants = new();
    private AdminWebHost _host = null!;
    private Guid _tenantId;
    private Guid _correctablePriceId;
    private Guid _referencedPriceId;
    private Guid _pilotId;
    private Guid _yemeksepetiSetupId;

    public async ValueTask InitializeAsync()
    {
        var tenant = _central.AddTenant("rtl-kebap", name: "RTL Kebap", planCode: "Pro");
        _tenantId = tenant.Id;
        _central.AddDevice(tenant.Id, "Kitchen", true, DateTime.UtcNow);
        _central.AddRegistration("rtl-waiting", Wasla.Domain.Enums.PendingRegistrationStatus.PaymentSucceeded, paymentSucceededAt: DateTime.UtcNow.AddHours(-2));
        _tenants.CreateTenantDatabase(tenant.Id);
        _tenants.Seed(tenant.Id, db => TenantSeed.HealthyTenant(db, DateTime.UtcNow));
        SeedPlanPrices();
        await using (var db = _central.CreateContext())
        {
            // A pilot application with its province catalog, for the WAS-222 status and data request pages.
            db.Cities.AddRange(PilotProvinceSeed.All(idOffset: 1000));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            _pilotId = await PilotRetentionTestData.AddPilotAsync(db, DateTime.UtcNow.AddDays(-3), ct: TestContext.Current.CancellationToken);

            // A Yemeksepeti setup with a problem (the longest step text) and an order for an unknown Remote ID (WAS-328).
            _yemeksepetiSetupId = Guid.NewGuid();
            db.YemeksepetiRestaurantLinks.Add(new Wasla.Domain.Entities.Central.YemeksepetiRestaurantLink
            {
                Id = _yemeksepetiSetupId,
                TenantId = tenant.Id,
                RemoteId = "wasla-rtl-kebap",
                RestaurantReference = "https://www.yemeksepeti.com/restaurant/ab12/rtl-kebap-with-a-rather-long-restaurant-name-in-its-link",
                VendorCode = "ab12",
                Status = Wasla.Domain.Enums.YemeksepetiLinkStatus.Problem,
                Problem = Wasla.Domain.Enums.YemeksepetiLinkProblem.FirstOrderNotRouted,
                RequestedAtUtc = DateTime.UtcNow.AddDays(-2),
                SentAtUtc = DateTime.UtcNow.AddDays(-2),
                MappedAtUtc = DateTime.UtcNow.AddDays(-1),
                ProblemAtUtc = DateTime.UtcNow.AddHours(-1),
                UpdatedAtUtc = DateTime.UtcNow
            });
            db.YemeksepetiUnroutedOrders.Add(new Wasla.Domain.Entities.Central.YemeksepetiUnroutedOrder
            {
                Id = Guid.NewGuid(),
                RemoteId = "wasla-unknown-remote-id-of-some-length",
                ExternalOrderId = "tok-rtl",
                OrderCode = "c-2001",
                VendorCode = "ab12",
                FirstReceivedAtUtc = DateTime.UtcNow.AddMinutes(-10),
                LastReceivedAtUtc = DateTime.UtcNow,
                Attempts = 2
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        _host = await AdminWebHost.StartAsync(_central, _tenants);
    }

    /// <summary>A scheduled price that can be corrected and one in effect that a subscription references (GitHub #64).</summary>
    private void SeedPlanPrices()
    {
        using var db = _central.CreateContext();
        var today = Wasla.Application.Billing.BillingPlanPriceInput.TurkeyDate(DateTime.UtcNow);
        var scheduled = Wasla.Domain.Entities.Central.BillingPlanPrice.Create(
            "Starter", "Monthly", new Wasla.Domain.Billing.BillingPrice(499.90m, "TRY"), true,
            Wasla.Application.Billing.BillingPlanPriceInput.EffectiveFromUtc(today.AddDays(5)), Guid.NewGuid(), DateTime.UtcNow);
        var inEffect = Wasla.Domain.Entities.Central.BillingPlanPrice.Create(
            "Pro", "Yearly", new Wasla.Domain.Billing.BillingPrice(9999.00m, "TRY"), false,
            Wasla.Application.Billing.BillingPlanPriceInput.EffectiveFromUtc(today.AddDays(-3)), Guid.NewGuid(), DateTime.UtcNow);
        var registration = Wasla.UnitTests.Billing.BillingTestData.Registration();
        db.BillingPlanPrices.AddRange(scheduled, inEffect);
        db.PendingRegistrations.Add(registration);
        db.BillingSubscriptions.Add(Wasla.Domain.Entities.Central.BillingSubscription.StartPending(
            registration.Id, Wasla.Domain.Enums.BillingProvider.Iyzico, Wasla.Domain.Enums.BillingEnvironment.Sandbox, inEffect, DateTime.UtcNow));
        db.SaveChanges();
        _correctablePriceId = scheduled.Id;
        _referencedPriceId = inEffect.Id;
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _tenants.Dispose();
        _central.Dispose();
    }

    [Theory]
    [InlineData("ar-SA", "rtl")]
    [InlineData("en-US", "ltr")]
    public async Task AdminPages_HaveNoPageLevelHorizontalOverflow_AndKeepAnAccessibleLiveRegion(string culture, string direction)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await SignedInBrowserAsync(culture, ct);

        foreach (var (width, height, mobile) in Viewports)
        {
            await browser.SetViewportAsync(width, height, mobile, ct);
            foreach (var path in new[]
                     {
                         "/admin",
                         "/admin/restaurants?sort=name&dir=asc",
                         $"/admin/restaurants/{_tenantId}",
                         "/admin/pending-registrations",
                         "/admin/billing/plan-prices",
                         $"/admin/billing/plan-prices/{_correctablePriceId}/correct",
                         $"/admin/billing/plan-prices/{_referencedPriceId}/correct",
                         $"/admin/billing/plan-prices/{_referencedPriceId}/supersede",
                         $"/admin/contact-messages/{_pilotId}",
                         $"/admin/contact-messages/{_pilotId}/correct",
                         "/admin/contact-messages/find",
                         "/admin/yemeksepeti",
                         $"/admin/yemeksepeti/{_yemeksepetiSetupId}"
                     })
            {
                var page = $"{path} at {width}px ({culture})";
                var m = await LoadAsync(browser, path, ct);
                if (path.StartsWith("/admin/yemeksepeti", StringComparison.Ordinal))
                    await SaveScreenshotAsync(browser, $"admin{path.Replace('/', '-').Replace("-admin", string.Empty)}-{culture}-{width}", ct);

                Assert.Equal(direction, m.GetProperty("dir").GetString());
                Assert.Equal(width, m.GetProperty("innerWidth").GetInt32());
                Assert.True(m.GetProperty("scrollWidth").GetInt32() <= m.GetProperty("clientWidth").GetInt32() + 1,
                    $"{page}: document {m.GetProperty("scrollWidth")}px wide in a {m.GetProperty("clientWidth")}px viewport");

                // The live region stays exposed to assistive technology, clipped in place inside the viewport.
                Assert.Equal("status", m.GetProperty("liveRole").GetString());
                Assert.Equal("polite", m.GetProperty("liveAriaLive").GetString());
                Assert.NotEqual("none", m.GetProperty("liveDisplay").GetString());
                Assert.Equal("visible", m.GetProperty("liveVisibility").GetString());
                Assert.Equal("inset(50%)", m.GetProperty("liveClipPath").GetString());
                Assert.InRange(m.GetProperty("liveLeft").GetDouble(), -1, width + 1);
                Assert.InRange(m.GetProperty("liveRight").GetDouble(), -1, width + 1);

                if (mobile)
                {
                    // Off-canvas: the sidebar lies entirely outside the viewport on the inline-start side.
                    var offCanvas = direction == "rtl"
                        ? m.GetProperty("sidebarLeft").GetDouble() >= width - 1
                        : m.GetProperty("sidebarRight").GetDouble() <= 1;
                    Assert.True(offCanvas, $"{page}: sidebar {m.GetProperty("sidebarLeft")}..{m.GetProperty("sidebarRight")} covers the content");
                }
            }
        }
    }

    [Fact]
    public async Task LiveRegion_StillAnnouncesAdminLteStatusMessages()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await SignedInBrowserAsync("ar-SA", ct);
        await browser.SetViewportAsync(375, 812, mobile: true, ct);
        await LoadAsync(browser, "/admin", ct);

        await browser.EvaluateAsync<bool>(
            "(() => { const a = document.createElement('div'); a.className = 'alert alert-success'; a.textContent = 'Saved for test'; document.querySelector('main').appendChild(a); return true; })()",
            ct);

        Assert.True(await browser.WaitForAsync("document.getElementById('live-region').textContent === 'Saved for test'", TimeSpan.FromSeconds(5), ct));
        Assert.True(await browser.EvaluateAsync<bool>("document.documentElement.scrollWidth <= document.documentElement.clientWidth + 1", ct));
    }

    [Fact]
    public async Task WithoutTheLayoutCorrection_ArabicPagesOverflow_SoTheCheckIsMeaningful()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await SignedInBrowserAsync("ar-SA", ct);
        await browser.SetViewportAsync(375, 812, mobile: true, ct);
        await LoadAsync(browser, "/admin", ct);

        var overflow = await browser.EvaluateAsync<int>(
            "(async () => { document.querySelector('link[href*=\"wasla-admin-layout.css\"]').disabled = true; await new Promise(r => setTimeout(r, 200)); return document.documentElement.scrollWidth; })()",
            ct);

        Assert.True(overflow > 5000, $"Expected the uncorrected AdminLTE live region to overflow; document was {overflow}px wide.");
    }

    [Theory]
    [InlineData("ar-SA", 375, 812, true)]
    [InlineData("tr-TR", 1366, 860, false)]
    public async Task ThePilotRequestControls_AreNamedByTheirLabels_AndADeletionNeedsTheIdentityBoxTicked(string culture, int width, int height, bool mobile)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await SignedInBrowserAsync(culture, ct);
        await browser.SetViewportAsync(width, height, mobile, ct);
        await LoadAsync(browser, $"/admin/contact-messages/{_pilotId}", ct);

        var select = Assert.Single(await browser.AccessibleNodesAsync("#pilot-status", ct));
        Assert.Equal(Resource(culture, "Admin.Pilot.Status"), select.Name);
        var box = Assert.Single(await browser.AccessibleNodesAsync("#pilot-identity-verified", ct));
        Assert.Equal("checkbox", box.Role);
        // Chromium adds the required state to the name it reports; the label is what names it.
        Assert.StartsWith(Resource(culture, "Admin.Pilot.IdentityVerified"), box.Name, StringComparison.Ordinal);
        var delete = Assert.Single(await browser.AccessibleNodesAsync("[data-pilot-delete] button", ct));
        Assert.Equal(Resource(culture, "Admin.Pilot.Delete"), delete.Name);

        // A real click on Delete without the box ticked: the browser refuses the form and the application stays.
        await ClickAsync(browser, "[data-pilot-delete] button", ct);
        Assert.True(await browser.WaitForAsync("document.querySelector('#pilot-identity-verified').matches(':invalid')", TimeSpan.FromSeconds(5), ct));
        Assert.Equal($"/admin/contact-messages/{_pilotId}", await browser.EvaluateAsync<string>("location.pathname", ct));
        Assert.True(await StoredAsync());

        await ClickAsync(browser, "#pilot-identity-verified", ct);
        await browser.EvaluateAsync<bool>("(() => { window.__pilotDetail = true; return true; })()", ct);
        await ClickAsync(browser, "[data-pilot-delete] button", ct);
        await browser.WaitForNavigationAsync("__pilotDetail", ct);

        Assert.Equal("/admin/contact-messages", await browser.EvaluateAsync<string>("location.pathname", ct));
        Assert.True(await browser.EvaluateAsync<bool>("!!document.querySelector('[data-contact-list-result=\"success\"]')", ct));
        Assert.False(await StoredAsync());
        Assert.True(await browser.EvaluateAsync<bool>("document.documentElement.scrollWidth <= document.documentElement.clientWidth + 1", ct));
    }

    private static async Task ClickAsync(HeadlessChromium browser, string selector, CancellationToken ct)
    {
        var point = await browser.EvaluateAsync<JsonElement>(
            $"(() => {{ const e = document.querySelector({JsonSerializer.Serialize(selector)}); e.scrollIntoView({{ block: 'center', behavior: 'instant' }}); const r = e.getBoundingClientRect(); return {{ x: r.left + r.width / 2, y: r.top + r.height / 2 }}; }})()",
            ct);
        await browser.ClickAtAsync(point.GetProperty("x").GetDouble(), point.GetProperty("y").GetDouble(), ct);
    }

    private async Task<bool> StoredAsync()
    {
        await using var db = _central.CreateContext();
        return await db.ContactMessages.AnyAsync(m => m.Id == _pilotId, TestContext.Current.CancellationToken);
    }

    private static string Resource(string culture, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .Single(e => e.Attribute("name")!.Value == key)
            .Element("value")!.Value;

    private async Task<HeadlessChromium> SignedInBrowserAsync(string culture, CancellationToken ct)
    {
        var executable = HeadlessChromium.FindExecutable();
        if (executable is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser layout checks.");

        using var session = await _host.SignedInAdminAsync(culture);
        var browser = await HeadlessChromium.StartAsync(executable, ct);
        return await browser.SetUpAsync(async started =>
        {
            foreach (var cookie in session.Cookies)
                await started.SetCookieAsync(_host.BaseAddress, cookie.Name, cookie.Value, ct);
        });
    }

    /// <summary>Saves the viewport as a PNG when WASLA_TEST_SCREENSHOTS names a folder; otherwise does nothing.</summary>
    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }

    /// <summary>Loads a page, waits for AdminLTE to create its live region, and returns the layout metrics.</summary>
    private async Task<JsonElement> LoadAsync(HeadlessChromium browser, string path, CancellationToken ct)
    {
        await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct);
        if (!await browser.WaitForAsync("!!document.getElementById('live-region')", TimeSpan.FromSeconds(15), ct))
            Assert.Skip("AdminLTE did not load (its CDN is unreachable), so the live-region layout cannot be measured.");

        return await browser.EvaluateAsync<JsonElement>(Metrics, ct);
    }
}
