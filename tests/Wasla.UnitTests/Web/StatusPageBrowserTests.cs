using System.Text.Json;
using Microsoft.AspNetCore.Localization;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Auth;
using Wasla.Web.StatusPages;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The panel's 404 and outdated-form pages (WAS-118) in a real headless Chromium browser: every drawing in every language,
/// light and dark, on a computer and on a phone, and the 404 of the public site, which shows the same drawings between the
/// site's header and footer. The pages load nothing from a CDN. Skips only when no Chromium browser is installed (see
/// <see cref="HeadlessChromium.BrowserVariable"/>).
/// </summary>
[Trait("Category", "Browser")]
public sealed class StatusPageBrowserTests : IClassFixture<StatusPageHost>
{
    private const string State = """
        (() => {
          const html = document.documentElement, body = document.body;
          const rgb = c => (c.match(/\d+(\.\d+)?/g) || []).map(Number);
          const lum = c => { const [r, g, b] = rgb(c).slice(0, 3).map(v => { v /= 255; return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4); }); return 0.2126 * r + 0.7152 * g + 0.0722 * b; };
          const ratio = (a, b) => { const x = lum(a), y = lum(b); return (Math.max(x, y) + 0.05) / (Math.min(x, y) + 0.05); };
          const page = getComputedStyle(body).backgroundColor;
          const box = e => { const r = e.getBoundingClientRect(); return { l: r.left, t: r.top + scrollY, r: r.right, b: r.bottom + scrollY }; };
          const overlap = (a, b) => Math.min(a.r, b.r) - Math.max(a.l, b.l) > 1 && Math.min(a.b, b.b) - Math.max(a.t, b.t) > 1;
          const texts = [...document.querySelectorAll('.wasla-status-page__text h1, .wasla-status-page__text p')];
          const buttons = [...document.querySelectorAll('.wasla-status-page__button')];
          const art = document.querySelector('.wasla-status-page__art, .wasla-status-page__number, .wasla-status-page__bag');
          const range = document.createRange();
          const lines = e => { range.selectNodeContents(e); return [...range.getClientRects()].map(r => ({ l: r.left, t: r.top + scrollY, r: r.right, b: r.bottom + scrollY })); };
          const inside = r => r.l >= -0.5 && r.r <= html.clientWidth + 0.5;
          return {
            scene: body.dataset.scene, lang: html.lang, dir: html.dir, theme: html.getAttribute('data-bs-theme'),
            overflow: html.scrollWidth - html.clientWidth,
            texts: texts.map(e => ({ name: e.className || e.tagName, contrast: ratio(getComputedStyle(e).color, page), inside: lines(e).every(inside),
              clear: !art || !lines(e).some(l => overlap(l, box(art))) })),
            buttons: buttons.map(e => {
              e.scrollIntoView({ block: 'center' });
              const r = e.getBoundingClientRect(), s = getComputedStyle(e), hit = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
              const fill = rgb(s.backgroundColor)[3] === 0 ? page : s.backgroundColor;
              return { height: r.height, inside: inside(box(e)), hit: hit === e, contrast: ratio(s.color, fill) };
            }),
            images: [...document.images].map(i => i.complete && i.naturalWidth > 0),
            fonts: document.fonts.check('700 40px "Bricolage Grotesque"')
          };
        })()
        """;

    private const string MarketingHost = "wasla.local";

    private readonly StatusPageHost _fixture;
    private readonly TenantSessionWebHost _host;

    public StatusPageBrowserTests(StatusPageHost fixture)
    {
        _fixture = fixture;
        _host = fixture.Host;
    }

    [Theory]
    [InlineData("tr-TR", 1440, 900, false)]
    [InlineData("en-US", 1024, 700, true)]
    [InlineData("ar-SA", 1440, 900, true)]
    [InlineData("ar-SA", 390, 844, false)]
    [InlineData("ru-RU", 1280, 720, false)]
    [InlineData("ru-RU", 390, 844, true)]
    [InlineData("tr-TR", 360, 640, true)]
    [InlineData("en-US", 768, 1024, false)]
    public async Task EveryDrawing_KeepsItsTextReadableAndItsButtonsInReach(string culture, int width, int height, bool dark)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(Origin, culture, width, height, dark, ct);
        var seen = new List<string>();

        foreach (var kind in new[] { StatusPageKind.PageNotFound, StatusPageKind.NotSaved })
        for (var i = 0; i < StatusPageScenePicker.ScenesOf(kind).Count; i++)
        {
            // The browser saw a drawing of the other kind last, so none of this kind is left out.
            _fixture.Choice = i;
            await browser.SetCookieAsync(Origin, StatusPageMiddleware.LastSceneCookie,
                (kind == StatusPageKind.NotSaved ? StatusPageScene.Cat : StatusPageScene.Milk).ToString(), ct);
            if (kind == StatusPageKind.NotSaved)
                await SubmitRefusedFormAsync(browser, ct);
            else
                await browser.NavigateAsync(new Uri(Origin, "/no-such-page"), ct);
            seen.Add(await AssertReadableAsync(browser, culture, dark ? "dark" : "light", $"{width}x{height}", ct));
        }

        Assert.Equal(Enum.GetNames<StatusPageScene>().Select(name => name.ToLowerInvariant()), seen);
    }

    /// <summary>The public site has one look, light, and no remembered drawing.</summary>
    [Theory]
    [InlineData("tr-TR", 1440, 900)]
    [InlineData("ru-RU", 1024, 700)]
    [InlineData("ar-SA", 390, 844)]
    [InlineData("en-US", 360, 640)]
    public async Task OnThePublicSite_EveryDrawing_KeepsItsTextReadableAndTheHeaderInReach(string culture, int width, int height)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(PublicOrigin, culture, width, height, dark: true, ct);
        var scenes = StatusPageScenePicker.ScenesOf(StatusPageKind.PageNotFound);

        for (var i = 0; i < scenes.Count; i++)
        {
            _fixture.Choice = i;
            await browser.NavigateAsync(new Uri(PublicOrigin, "/no-such-page"), ct);
            var scene = await AssertReadableAsync(browser, culture, theme: null, $"{width}x{height}", ct);

            Assert.Equal(scenes[i].ToString().ToLowerInvariant(), scene);
            Assert.True(await browser.EvaluateAsync<bool>("""
                (() => {
                  scrollTo(0, 0);
                  const button = document.querySelector('.wm-header .wm-lang__toggle'), r = button.getBoundingClientRect();
                  return button.contains(document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2));
                })()
                """, ct), $"The language menu is covered: {scene} {culture} {width}x{height}.");
        }
    }

    private Uri Origin => new($"http://{TenantSessionWebHost.AlphaHost}:{_host.BaseAddress.Port}");

    private Uri PublicOrigin => new($"http://{MarketingHost}:{_host.BaseAddress.Port}");

    /// <summary>The page on screen shows its text and buttons readable and in reach. Returns its drawing.</summary>
    private static async Task<string> AssertReadableAsync(HeadlessChromium browser, string culture, string? theme, string size, CancellationToken ct)
    {
        Assert.True(await browser.WaitForAsync(
            "document.readyState === 'complete' && !!document.querySelector('.wasla-status-page') && document.fonts.status === 'loaded'",
            TimeSpan.FromSeconds(15), ct));
        var state = await browser.EvaluateAsync<JsonElement>(State, ct);
        var scene = state.GetProperty("scene").GetString()!;

        var context = $"{scene} {culture} {size} {theme ?? "public site"}: {state}";
        Assert.True(state.GetProperty("lang").GetString() == culture, context);
        Assert.True(state.GetProperty("dir").GetString() == (culture == "ar-SA" ? "rtl" : "ltr"), context);
        Assert.True(state.GetProperty("theme").GetString() == theme, context);
        Assert.True(state.GetProperty("overflow").GetInt32() <= 0, context);
        Assert.True(state.GetProperty("fonts").GetBoolean(), context);
        Assert.All(state.GetProperty("images").EnumerateArray(), loaded => Assert.True(loaded.GetBoolean(), context));
        Assert.All(state.GetProperty("texts").EnumerateArray(), text =>
        {
            Assert.True(text.GetProperty("contrast").GetDouble() >= 4.5, context);
            Assert.True(text.GetProperty("inside").GetBoolean(), context);
            Assert.True(text.GetProperty("clear").GetBoolean(), context);
        });
        Assert.NotEmpty(state.GetProperty("buttons").EnumerateArray());
        Assert.All(state.GetProperty("buttons").EnumerateArray(), button =>
        {
            Assert.True(button.GetProperty("height").GetDouble() >= 44, context);
            Assert.True(button.GetProperty("inside").GetBoolean(), context);
            Assert.True(button.GetProperty("hit").GetBoolean(), context);
            Assert.True(button.GetProperty("contrast").GetDouble() >= 4.5, context);
        });
        return scene;
    }

    /// <summary>A form without a token, as the panel refuses the form of an outdated page.</summary>
    private static async Task SubmitRefusedFormAsync(HeadlessChromium browser, CancellationToken ct)
    {
        await browser.EvaluateAsync<bool>("""
            (() => {
              document.body.dataset.submitted = 'true';
              const form = document.createElement('form');
              form.method = 'post';
              form.action = '/auth/forgot-password';
              document.body.append(form);
              form.submit();
              return true;
            })()
            """, ct);
        Assert.True(await browser.WaitForAsync("!!document.body && !document.body.dataset.submitted && document.body.dataset.statusKind === 'NotSaved'", TimeSpan.FromSeconds(15), ct));
    }

    private static async Task<HeadlessChromium> BrowserAsync(Uri origin, string culture, int width, int height, bool dark, CancellationToken ct)
    {
        var executable = HeadlessChromium.FindExecutable();
        if (executable is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser status page checks.");

        var browser = await HeadlessChromium.StartAsync(
            executable, [$"--host-resolver-rules=MAP {TenantSessionWebHost.AlphaHost} 127.0.0.1,MAP {MarketingHost} 127.0.0.1"], ct);
        return await browser.SetUpAsync(async started =>
        {
            await started.SetCookieAsync(origin, CookieRequestCultureProvider.DefaultCookieName,
                Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture))), ct);
            await started.SetViewportAsync(width, height, mobile: width < 768, ct);
            await started.AddScriptBeforePageScriptsAsync(
                $"try {{ localStorage.setItem('Wasla.tenant.theme', '{(dark ? "dark" : "light")}'); }} catch {{ }}", ct);
        });
    }
}
