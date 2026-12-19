using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Text.Json;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Auth;
using Wasla.Web.Models.Signup;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The opening page of a pilot invitation (<c>Views/Signup/InviteWelcome.cshtml</c>, Figma "Pilot davet · Hardal Burger
/// açılışı") in a real headless Chromium browser, with the real public layout, styles and <c>wasla-invite-welcome.js</c>.
/// The page is served by a controller that exists only in this test, with a fixed invitation; the invitation route
/// itself is covered by the invitation's own tests. The page's timers are sped up twenty times by a script installed
/// before the page's scripts, so the photo loop (about 6 s per photo, 1.2 s slide) runs through in seconds. Every wait
/// is on page state. Skips only when no Chromium browser is installed (see <see cref="HeadlessChromium.BrowserVariable"/>).
/// </summary>
[Trait("Category", "Browser")]
public sealed class PilotInviteWelcomeBrowserTests : IAsyncLifetime
{
    private const string MarketingHost = "wasla.local";
    private const string PagePath = "/__test/pilot-invite-welcome";
    private static readonly ResourceManager Resources = new("Wasla.Web.Resources.SharedResource", typeof(Wasla.Web.SharedResource).Assembly);
    private static readonly string[] Credits = ["Hasan Hüseyin Turan", "iMin Technology", "Saad Emris", "Yasin Onuş"];

    private const string FastTimers = """
        (() => {
          const setInterval0 = window.setInterval.bind(window);
          const setTimeout0 = window.setTimeout.bind(window);
          window.setInterval = (fn, delay, ...args) => setInterval0(fn, Math.max(10, (delay || 0) / 20), ...args);
          window.setTimeout = (fn, delay, ...args) => setTimeout0(fn, Math.max(10, (delay || 0) / 20), ...args);
        })();
        """;

    private TenantSessionWebHost _host = null!;

    public async ValueTask InitializeAsync() =>
        _host = await TenantSessionWebHost.StartAsync(configureServices: services =>
            services.AddControllersWithViews().ConfigureApplicationPartManager(parts =>
                parts.FeatureProviders.Add(new OnlyThisController(typeof(PilotInviteWelcomeTestController)))));

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("tr-TR", "ltr", 1440, 900, false)]
    [InlineData("en-US", "ltr", 1280, 800, false)]
    [InlineData("ar-SA", "rtl", 390, 844, true)]
    [InlineData("ru-RU", "ltr", 390, 844, true)]
    public async Task ThePage_ShowsTheInvitationOnTheTicket_WithoutAPriceOrSideScroll(string culture, string dir, int width, int height, bool mobile)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, height, mobile, reducedMotion: false, ct);

        await browser.NavigateAsync(new Uri($"http://{MarketingHost}{PagePath}"), ct);
        await WaitForAsync(browser, "document.querySelector('[data-invite-welcome]').classList.contains('wm-invite--animate')", ct);
        // The opening ends with the actions; wait until they are fully shown.
        await WaitForAsync(browser, "getComputedStyle(document.querySelector('.wm-invite__actions')).opacity === '1'", ct);
        await WaitForAsync(browser, "[...document.querySelectorAll('.wasla-logo')].every(i => i.complete && i.naturalWidth > 0)", ct);

        var state = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const q = s => document.querySelector(s);
              const open = q('[data-invite-open]');
              const ticket = q('.wm-invite-ticket').getBoundingClientRect();
              return {
                dir: document.documentElement.getAttribute('dir'),
                headings: document.querySelectorAll('h1').length,
                title: q('.wm-invite__title').textContent.replace(/\s+/g, ' ').trim(),
                rows: [...document.querySelectorAll('.wm-invite-ticket__row')].map(r => [r.querySelector('dt').textContent.trim(), r.querySelector('dd').textContent.trim()]),
                host: q('.wm-invite-ticket__host').textContent.trim(),
                address: q('.wm-invite__address-value').textContent.trim(),
                openText: open.textContent.trim(),
                openHref: open.getAttribute('href'),
                credit: q('[data-invite-credit]').textContent.trim(),
                firstPhotoLoaded: q('[data-invite-photo] img').complete && q('[data-invite-photo] img').naturalWidth > 0,
                overflow: document.documentElement.scrollWidth - document.documentElement.clientWidth,
                ticketInView: ticket.top >= 0 && ticket.bottom <= innerHeight + 1 && ticket.left >= 0 && ticket.right <= innerWidth + 1,
                text: document.body.innerText
              };
            })()
            """, ct);

        Assert.Equal(dir, state.GetProperty("dir").GetString());
        Assert.Equal(1, state.GetProperty("headings").GetInt32());
        Assert.Equal($"{Text("PilotInvite.Welcome.TitleLead", culture, "Hardal Burger")} {Text("PilotInvite.Welcome.TitleAccent", culture)}", state.GetProperty("title").GetString());
        Assert.Equal(
            new[]
            {
                (Text("PilotInvite.Welcome.Ticket.Restaurant", culture), "Hardal Burger"),
                (Text("PilotInvite.Welcome.Ticket.Location", culture), "Akyazı / Sakarya"),
                (Text("PilotInvite.Welcome.Ticket.Contact", culture), "Sedat Can ÖZSOY"),
                (Text("PilotInvite.Welcome.Ticket.Plan", culture), Text("PilotInvite.Welcome.Ticket.PlanValue", culture, "Pro"))
            },
            state.GetProperty("rows").EnumerateArray().Select(r => (r[0].GetString()!, r[1].GetString()!)).ToArray());
        Assert.Equal("hardal-burger.app.wasla.tr", state.GetProperty("host").GetString());
        Assert.Equal("hardal-burger.app.wasla.tr", state.GetProperty("address").GetString());
        Assert.Equal(Text("PilotInvite.Welcome.Open", culture), state.GetProperty("openText").GetString());
        Assert.Equal("/signup", state.GetProperty("openHref").GetString());
        Assert.True(state.GetProperty("firstPhotoLoaded").GetBoolean(), "The first background photo did not load.");
        Assert.True(state.GetProperty("overflow").GetDouble() <= 0, $"The page scrolls sideways at {width} px.");
        if (!mobile)
            Assert.True(state.GetProperty("ticketInView").GetBoolean(), "The ticket is not fully on screen.");

        // The pilot has no price and no payment: neither appears on the page.
        var text = state.GetProperty("text").GetString()!;
        Assert.DoesNotContain(" TL", text);
        Assert.DoesNotContain("₺", text);
        Assert.DoesNotContain("8.990", text);
    }

    [Theory]
    [InlineData("tr-TR", "ltr", 1440, 900, false)]
    [InlineData("ar-SA", "rtl", 390, 844, true)]
    public async Task TheBackgroundPhotos_SlideInALoop_AndTheCreditFollowsThePhoto(string culture, string dir, int width, int height, bool mobile)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, height, mobile, reducedMotion: false, ct);
        await browser.AddScriptBeforePageScriptsAsync(FastTimers, ct);

        await browser.NavigateAsync(new Uri($"http://{MarketingHost}{PagePath}"), ct);

        // The next photos slide in from the inline end: to the left in Turkish, to the right in Arabic. The credit and the
        // track are read together, because the sped-up loop may already be past the second photo.
        await WaitForAsync(browser, $"document.querySelector('[data-invite-credit]').textContent.trim() === {JsonSerializer.Serialize(Credit(culture, 1))}", ct);
        var shown = await browser.EvaluateAsync<JsonElement>("""
            (() => ({
              credit: document.querySelector('[data-invite-credit]').textContent.trim(),
              transform: document.querySelector('[data-invite-photos]').style.transform
            }))()
            """, ct);
        var photo = Array.FindIndex(Credits, name => Credit(culture, Array.IndexOf(Credits, name)) == shown.GetProperty("credit").GetString());
        if (photo > 0)
            Assert.Equal($"translateX({(dir == "rtl" ? 1 : -1) * photo * 100}%)", shown.GetProperty("transform").GetString());

        // Every photo comes once, and after the last one the loop is back at the first photo, in place.
        await WaitForAsync(browser, $"document.querySelector('[data-invite-credit]').textContent.trim() === {JsonSerializer.Serialize(Credit(culture, 3))}", ct);
        await WaitForAsync(browser, $"document.querySelector('[data-invite-credit]').textContent.trim() === {JsonSerializer.Serialize(Credit(culture, 0))}", ct);
        await WaitForAsync(browser, "document.querySelector('[data-invite-photos]').style.transform === 'translateX(0%)'", ct);
        await WaitForAsync(browser, $"document.querySelector('[data-invite-credit]').textContent.trim() === {JsonSerializer.Serialize(Credit(culture, 1))}", ct);
    }

    [Fact]
    public async Task UnderReducedMotion_NothingMoves_AndTheFirstPhotoStays()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, false, reducedMotion: true, ct);
        await browser.AddScriptBeforePageScriptsAsync(FastTimers, ct);

        await browser.NavigateAsync(new Uri($"http://{MarketingHost}{PagePath}"), ct);
        await WaitForAsync(browser, "document.readyState === 'complete'", ct);
        // Sped up, two seconds are more than five whole turns of the loop.
        await browser.EvaluateAsync<bool>("new Promise(r => setTimeout(() => r(true), 2000 * 20))", ct);

        var state = await browser.EvaluateAsync<JsonElement>("""
            (() => ({
              animated: document.querySelector('[data-invite-welcome]').classList.contains('wm-invite--animate'),
              transform: document.querySelector('[data-invite-photos]').style.transform,
              credit: document.querySelector('[data-invite-credit]').textContent.trim(),
              actionsOpacity: getComputedStyle(document.querySelector('.wm-invite__actions')).opacity
            }))()
            """, ct);
        Assert.False(state.GetProperty("animated").GetBoolean());
        Assert.Equal("translateX(0%)", state.GetProperty("transform").GetString());
        Assert.Equal(Credit("tr-TR", 0), state.GetProperty("credit").GetString());
        Assert.Equal("1", state.GetProperty("actionsOpacity").GetString());
    }

    private static string Text(string key, string culture, params object[] args)
    {
        var value = Resources.GetString(key, CultureInfo.GetCultureInfo(culture)) ?? throw new InvalidOperationException(key);
        return args.Length == 0 ? value : string.Format(CultureInfo.GetCultureInfo(culture), value, args);
    }

    private static string Credit(string culture, int photo) => Text("Marketing.PhotoCredit", culture, Credits[photo]);

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, int height, bool mobile, bool reducedMotion, CancellationToken ct)
    {
        var executable = HeadlessChromium.FindExecutable();
        if (executable is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the pilot invitation page checks.");

        var browser = await HeadlessChromium.StartAsync(
            executable, [$"--host-resolver-rules=MAP {MarketingHost} 127.0.0.1:{_host.BaseAddress.Port}"], ct);
        return await browser.SetUpAsync(async started =>
        {
            var cookie = Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)));
            await started.SetCookieAsync(new Uri($"http://{MarketingHost}/"), CookieRequestCultureProvider.DefaultCookieName, cookie, ct);
            await started.SetViewportAsync(width, height, mobile, ct);
            await started.SetReducedMotionAsync(reducedMotion ? "reduce" : "no-preference", ct);
        });
    }

    private static async Task WaitForAsync(HeadlessChromium browser, string expression, CancellationToken ct)
    {
        if (!await browser.WaitForAsync(expression, TimeSpan.FromSeconds(30), ct))
            Assert.Fail($"Waited for {expression}; the browser is at {await browser.EvaluateAsync<string>("location.href", ct)}.");
    }

    /// <summary>Adds only the test controller below to the host, not every controller of the test assembly.</summary>
    private sealed class OnlyThisController(Type controller) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            var type = controller.GetTypeInfo();
            if (!feature.Controllers.Contains(type))
                feature.Controllers.Add(type);
        }
    }
}

/// <summary>Serves the opening page with a fixed invitation, for <see cref="PilotInviteWelcomeBrowserTests"/> only.</summary>
public sealed class PilotInviteWelcomeTestController : Controller
{
    [HttpGet("/__test/pilot-invite-welcome")]
    public IActionResult Show() => View("~/Views/Signup/InviteWelcome.cshtml", new PilotInviteWelcomeViewModel
    {
        RestaurantName = "Hardal Burger",
        LocationLabel = "Akyazı / Sakarya",
        ContactName = "Sedat Can ÖZSOY",
        PlanName = "Pro",
        PanelHost = "hardal-burger.app.wasla.tr",
        ContinueUrl = "/signup",
        LanguageReturnUrl = "/signup/welcome"
    });
}
