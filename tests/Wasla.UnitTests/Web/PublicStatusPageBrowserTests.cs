using System.Text.Json;
using Microsoft.AspNetCore.Localization;
using Wasla.UnitTests.Admin;
using Wasla.Web.StatusPages;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The public site's 404 in a real headless Chromium browser, closed and open, on a computer and on a phone: every drawing
/// keeps its text readable and its button in reach, and the site's header and footer, which take the drawing's colour, stay
/// readable on it. Skips only when no Chromium browser is installed (see <see cref="HeadlessChromium.BrowserVariable"/>).
/// </summary>
[Trait("Category", "Browser")]
public sealed class PublicStatusPageBrowserTests(PublicStatusPageHosts hosts) : IClassFixture<PublicStatusPageHosts>
{
    private const string MarketingHost = "wasla.local";

    /// <summary>
    /// The brand's orange logo reaches 2.3 to 2.8 to 1 on the light colours, here as in the panel. On an orange ground it
    /// would fall to about 1.6, so there the page paints it white.
    /// </summary>
    private const double LogoContrast = 2;

    /// <summary>
    /// What is visible in the header and the footer, on the colour that lies behind it: each text, each filled button
    /// against the page, the logo as it is painted (the file's colour after the page's filter), and whether the header's
    /// links and buttons can be pressed.
    /// </summary>
    private const string Around = """
        (() => {
          scrollTo(0, 0);
          const rgb = c => { const v = (c.match(/\d+(\.\d+)?/g) || []).map(Number); return v.length < 4 ? [...v, 1] : v; };
          const lum = c => { const [r, g, b] = c.slice(0, 3).map(v => { v /= 255; return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4); }); return 0.2126 * r + 0.7152 * g + 0.0722 * b; };
          const ratio = (a, b) => { const x = lum(a), y = lum(b); return (Math.max(x, y) + 0.05) / (Math.min(x, y) + 0.05); };
          const over = (c, g) => c.slice(0, 3).map((v, i) => v * c[3] + g[i] * (1 - c[3]));
          const ground = e => { if (!e) return [255, 255, 255]; const c = rgb(getComputedStyle(e).backgroundColor); return c[3] === 1 ? c : over(c, ground(e.parentElement)); };
          const shown = e => e.checkVisibility({ visibilityProperty: true, opacityProperty: true }) && !e.closest('.wm-visually-hidden');
          const all = s => [...document.querySelectorAll(s)].filter(shown);
          const name = e => `${e.className || e.tagName} "${(e.innerText || e.alt || e.ariaLabel || '').trim().slice(0, 24)}"`;
          const painted = logo => {
            const canvas = document.createElement('canvas'), c = canvas.getContext('2d');
            canvas.width = logo.width * 4; canvas.height = logo.height * 4;
            c.filter = getComputedStyle(logo).filter;
            c.drawImage(logo, 0, 0, canvas.width, canvas.height);
            const d = c.getImageData(0, 0, canvas.width, canvas.height).data, sum = [0, 0, 0]; let n = 0;
            for (let i = 0; i < d.length; i += 4) if (d[i + 3] === 255) { n++; for (let k = 0; k < 3; k++) sum[k] += d[i + k]; }
            return sum.map(v => v / n);
          };
          return {
            texts: all('.wm-header :is(a, button), .wm-footer :is(a, button, p, h2)').filter(e => e.innerText.trim() || e.querySelector('.bi'))
              .map(e => ({ name: name(e), contrast: ratio(over(rgb(getComputedStyle(e).color), ground(e)), ground(e)) })),
            fills: all('.wasla-status-page__button, .wm-header .wm-btn--primary')
              .map(e => ({ name: name(e), contrast: ratio(ground(e), ground(e.parentElement)) })),
            logos: all('.wasla-logo').map(e => ({ name: name(e), contrast: ratio(painted(e), ground(e.parentElement)) })),
            covered: all('.wm-header :is(a, button)').filter(e => {
              const r = e.getBoundingClientRect(), hit = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
              return !e.contains(hit);
            }).map(name)
          };
        })()
        """;

    /// <summary>The page has one look, light, whatever theme the browser remembers from the panel.</summary>
    [Theory]
    [InlineData(false, "tr-TR", 1440, 900)]
    [InlineData(false, "ar-SA", 390, 844)]
    [InlineData(true, "ru-RU", 1280, 720)]
    [InlineData(true, "en-US", 360, 640)]
    public async Task EveryDrawing_KeepsThePageAndTheSitesHeaderAndFooterReadable(bool fullSite, string culture, int width, int height)
    {
        var ct = TestContext.Current.CancellationToken;
        var origin = new Uri($"http://{MarketingHost}:{hosts.For(fullSite).BaseAddress.Port}");
        await using var browser = await BrowserAsync(origin, culture, width, height, ct);

        var scenes = StatusPageScenePicker.ScenesOf(StatusPageKind.PageNotFound);
        for (var i = 0; i < scenes.Count; i++)
        {
            var scene = scenes[i];
            hosts.Choice = i;
            await browser.NavigateAsync(new Uri(origin, "/no-such-page"), ct);
            var size = $"{width}x{height}, {(fullSite ? "full site" : "coming soon")}";
            Assert.Equal(scene.ToString().ToLowerInvariant(), await StatusPageBrowserTests.AssertReadableAsync(browser, culture, theme: null, size, ct));

            var around = await browser.EvaluateAsync<JsonElement>(Around, ct);
            var context = $"{scene} {culture} {size}: {around}";
            AssertContrast(around, "texts", 4.5, context);
            // A button has to stand out from the page as a shape; the text in it is measured with the page's own text.
            AssertContrast(around, "fills", 3, context);
            AssertContrast(around, "logos", LogoContrast, context);
            Assert.True(around.GetProperty("covered").GetArrayLength() == 0, context);
        }
    }

    private static void AssertContrast(JsonElement around, string group, double least, string context)
    {
        Assert.NotEmpty(around.GetProperty(group).EnumerateArray());
        Assert.All(around.GetProperty(group).EnumerateArray(), item => Assert.True(
            item.GetProperty("contrast").GetDouble() >= least, $"{item.GetProperty("name")} is below {least}:1. {context}"));
    }

    private static async Task<HeadlessChromium> BrowserAsync(Uri origin, string culture, int width, int height, CancellationToken ct)
    {
        var executable = HeadlessChromium.FindExecutable();
        if (executable is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser status page checks.");

        var browser = await HeadlessChromium.StartAsync(executable, [$"--host-resolver-rules=MAP {MarketingHost} 127.0.0.1"], ct);
        return await browser.SetUpAsync(async started =>
        {
            await started.SetCookieAsync(origin, CookieRequestCultureProvider.DefaultCookieName,
                Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture))), ct);
            await started.SetViewportAsync(width, height, mobile: width < 768, ct);
            await started.AddScriptBeforePageScriptsAsync("try { localStorage.setItem('Wasla.tenant.theme', 'dark'); } catch { }", ct);
        });
    }
}
