using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The first printer setup ("Kabloyu tak", 2026-12-31) in a real headless browser: each step of the owner's drawing with the
/// scene in the state that belongs to it, at its width, in the night theme and in Arabic. Texts are whole and readable, the
/// step's button is in sight on a common laptop, the plug stands at its stop and is in the printer only after the server has
/// confirmed the connection. With <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the pages are saved as PNG. Same browser and
/// CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class PrintBridgeFirstInstallBrowserTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("tr-TR", 1440, 900, "light")]
    [InlineData("tr-TR", 390, 844, "light")]
    [InlineData("tr-TR", 1440, 900, "dark")]
    [InlineData("ar-SA", 1440, 900, "light")]
    [InlineData("ar-SA", 390, 844, "dark")]
    [InlineData("ru-RU", 1440, 900, "light")]
    [InlineData("ru-RU", 390, 844, "light")]
    [InlineData("en-US", 1366, 657, "light")]
    [InlineData("tr-TR", 820, 1180, "light")]
    public async Task EveryStep_IsWholeAndReadable_WithTheSceneThatBelongsToIt(string culture, int width, int height, string theme)
    {
        await using var host = await StartAsync();
        await using var browser = await BrowserAsync(host, culture, width, height, theme);
        var name = $"{culture}-{width}-{theme}";
        // A phone is told where to do this; a Windows computer is not.
        Assert.Equal(width < 640, await browser.EvaluateAsync<bool>("document.getElementById('pbNotWindowsNotice').checkVisibility()", Ct));

        await CheckAsync(browser, $"kurulum-1-indir-{name}", "pbStepDownload", stage: 0);

        // Following the link would leave a file on the machine; the page only needs the click.
        await browser.EvaluateAsync<bool>("(() => { const link = document.getElementById('pbDownloadBtn'); link.addEventListener('click', e => e.preventDefault()); return true; })()", Ct);
        await ClickAsync(browser, "pbDownloadBtn");
        await CheckAsync(browser, $"kurulum-2-kur-{name}", "pbStepPrepare", stage: 1);
        await ClickAsync(browser, "pbPreparedBtn");
        await CheckAsync(browser, $"kurulum-3-baglan-{name}", "pbStepConnect", stage: 2);
        await ClickAsync(browser, "pbChooseManualBtn");
        await ClickAsync(browser, "pbManualTokenActionBtn");
        Assert.True(await browser.WaitForAsync("document.getElementById('pbManualTokenValue').value !== ''", Wait, Ct), $"No token arrived. {host.ServerErrors}");
        await CheckAsync(browser, $"kurulum-4-elle-{name}", "pbManualSetup", stage: 2, buttonInSight: false);
        Assert.Equal("password", await browser.EvaluateAsync<string>("document.getElementById('pbManualTokenValue').type", Ct));

        // The device's first request with its token, as the server records it.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<CentralDbContext>().PrintBridgeDevices
                .ExecuteUpdateAsync(set => set.SetProperty(d => d.LastSeenAt, DateTime.UtcNow).SetProperty(d => d.Name, "KASA-PC"), Ct);
        }
        Assert.True(await browser.WaitForAsync("!document.getElementById('pbFirstInstallDone').hidden && document.getElementById('pbFirstInstallDevice').textContent === 'KASA-PC'", Wait, Ct), $"The connection was not shown. {host.ServerErrors}");
        await CheckAsync(browser, $"kurulum-5-baglandi-{name}", "pbFirstInstallDone", stage: 3, buttonInSight: false);
        // The connected printer is what the user sees first, however far down the token was.
        Assert.True(await browser.EvaluateAsync<double>("document.getElementById('pbFirstInstallScene').getBoundingClientRect().top", Ct) >= -1, "The scene is out of sight.");
        Assert.Equal("pbFirstInstallDoneTitle", await browser.EvaluateAsync<string>("document.activeElement.id", Ct));
        Assert.Null(host.ServerErrors);
    }

    /// <summary>Someone who asked for less motion gets the next picture at once.</summary>
    [Fact]
    public async Task TheCableMovesWithItsPlug_AndNotAtAllUnderReducedMotion()
    {
        await using var host = await StartAsync();
        await using var browser = await BrowserAsync(host, "tr-TR", 1440, 900, "light");
        const string durations = "['.pb-cable', '.pb-plug'].map(s => getComputedStyle(document.querySelector(s)).transitionDuration).join()";

        Assert.Equal("0.6s,0.6s", await browser.EvaluateAsync<string>(durations, Ct));
        await browser.SetReducedMotionAsync("reduce", Ct);
        Assert.Equal("0s,0s", await browser.EvaluateAsync<string>(durations, Ct));
    }

    private static async Task CheckAsync(HeadlessChromium browser, string picture, string step, int stage, bool buttonInSight = true)
    {
        Assert.True(await browser.WaitForAsync($$"""
            (() => {
              const shown = ['pbStepDownload', 'pbStepPrepare', 'pbStepConnect', 'pbManualSetup', 'pbFirstInstallDone'].filter(id => !document.getElementById(id).hidden);
              const scene = document.getElementById('pbFirstInstallScene');
              return shown.join() === '{{step}}' && scene.dataset.stage === '{{stage}}' && scene.getAnimations({ subtree: true }).length === 0;
            })()
            """, Wait, Ct), $"{picture}: not the step {step} alone, or the scene does not stand still.");
        await SaveAsync(browser, picture);

        var page = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const root = document.getElementById('pbFirstInstall'), step = document.getElementById('{{step}}'), scene = document.getElementById('pbFirstInstallScene');
              const rgb = c => { const n = (c.match(/[\d.]+/g) || []).map(Number); return c.startsWith('color(srgb') ? [...n.slice(0, 3).map(v => v * 255), ...n.slice(3)] : n; };
              const light = ([r, g, b]) => { const f = v => (v /= 255) <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; return 0.2126 * f(r) + 0.7152 * f(g) + 0.0722 * f(b); };
              const over = ([r, g, b, a = 1], [x, y, z]) => [r * a + x * (1 - a), g * a + y * (1 - a), b * a + z * (1 - a)];
              const ground = e => { const layers = []; for (; e; e = e.parentElement) layers.push(rgb(getComputedStyle(e).backgroundColor)); return layers.reverse().reduce((below, c) => c.length ? over(c, below) : below, [255, 255, 255]); };
              const ratio = e => { const [a, b] = [light(rgb(getComputedStyle(e).color)), light(ground(e))].sort((x, y) => y - x); return (a + 0.05) / (b + 0.05); };
              const box = e => { const boxes = [...e.childNodes].filter(n => n.nodeType === 3 && n.textContent.trim()).map(n => { const r = document.createRange(); r.selectNodeContents(n); return r.getBoundingClientRect(); });
                return { left: Math.min(...boxes.map(b => b.left)), right: Math.max(...boxes.map(b => b.right)), top: Math.min(...boxes.map(b => b.top)) + 4, bottom: Math.max(...boxes.map(b => b.bottom)) - 4 }; };
              const texts = [...root.querySelectorAll('*')].filter(e => !e.closest('svg, .visually-hidden, .wasla-pb-first__help') && [...e.childNodes].some(n => n.nodeType === 3 && n.textContent.trim()) && e.checkVisibility({ visibilityProperty: true }));
              const spots = texts.map(e => [e, box(e)]).filter(([, r]) => r.right > r.left);
              const covers = (a, b) => a.left < b.right - 1 && b.left < a.right - 1 && a.top < b.bottom && b.top < a.bottom;
              const name = e => `${e.id || e.className || e.tagName}: ${e.textContent.trim().slice(0, 40)}`;
              // The drawn receipt's words stay on its paper.
              const paper = scene.querySelector('.pb-connected .is-upright > rect').getBoundingClientRect();
              const receipt = [...scene.querySelectorAll('.pb-receipt')].filter(t => t.getClientRects().length && t.textContent.trim()).map(t => [t.textContent.trim(), t.getBoundingClientRect()]);
              const centre = e => { const r = e.getBoundingClientRect(); return r.left + r.width / 2; };
              const button = step.querySelector('.btn-primary');
              return {
                sideways: document.documentElement.scrollWidth - document.documentElement.clientWidth,
                outside: spots.filter(([, r]) => r.left < 0 || r.right > innerWidth).map(([e]) => name(e)),
                covered: spots.flatMap(([a, x], i) => spots.slice(i + 1).filter(([b, y]) => !a.contains(b) && !b.contains(a) && covers(x, y)).map(([b]) => `${name(a)} / ${name(b)}`)),
                faint: texts.filter(e => ratio(e) < 4.5 && !(e.closest('.btn-primary') && ratio(e) >= 2.7)).map(e => `${name(e)} ${ratio(e).toFixed(2)}`),
                offPaper: receipt.filter(([, r]) => r.left < paper.left + 2 || r.right > paper.right - 2).map(([t]) => t),
                receipt: receipt.length,
                plugToSocket: Math.abs(centre(scene.querySelector('.pb-plug')) - centre(scene.querySelector('.pb-base'))) / scene.getBoundingClientRect().width,
                buttonBottom: button ? button.getBoundingClientRect().bottom + scrollY : 0,
                height: innerHeight, heading: getComputedStyle(step.querySelector('h2')).fontSize
              };
            })()
            """, Ct);
        Assert.True(page.GetProperty("sideways").GetDouble() <= 0, $"{picture} scrolls sideways: {page}");
        foreach (var fault in new[] { "outside", "covered", "faint", "offPaper" })
            Assert.True(page.GetProperty(fault).GetArrayLength() == 0, $"{picture} {fault}: {page.GetProperty(fault)}");
        // Before the connection there is no receipt; after it, it carries the word, the device with the time, and the wish.
        Assert.Equal(stage == 3 ? 3 : 0, page.GetProperty("receipt").GetInt32());
        Assert.True(page.GetProperty("plugToSocket").GetDouble() < 0.03 == (stage == 3), $"{picture}: the plug is {page.GetProperty("plugToSocket")} of the scene from the socket.");
        if (buttonInSight)
            Assert.True(page.GetProperty("buttonBottom").GetDouble() <= page.GetProperty("height").GetDouble(), $"{picture}: the step's button is below the window: {page}");
    }

    /// <summary>A real press with the mouse, so that the page looks as it does for one.</summary>
    private static async Task ClickAsync(HeadlessChromium browser, string id)
    {
        var at = await browser.EvaluateAsync<JsonElement>($"(() => {{ const e = document.getElementById('{id}'); e.scrollIntoView({{ block: 'nearest', behavior: 'instant' }}); const r = e.getBoundingClientRect(); return {{ x: r.left + r.width / 2, y: r.top + r.height / 2 }}; }})()", Ct);
        await browser.ClickAtAsync(at.GetProperty("x").GetDouble(), at.GetProperty("y").GetDouble(), Ct);
    }

    private static async Task<TenantVisualWebHost> StartAsync()
    {
        // A stand-in for the setup file, so that the page offers the download.
        var package = Path.Combine(Path.GetTempPath(), "wasla-first-install-stand-in.exe");
        await File.WriteAllTextAsync(package, "stand-in", Ct);
        var host = await TenantVisualWebHost.StartAsync(configuration: new Dictionary<string, string?>
        {
            ["Wasla:PrintBridgeDownload:PackagePath"] = package,
            ["Wasla:TenantWebBaseUrl"] = "https://ornek-lokanta.app.wasla.tr"
        });
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<CentralDbContext>().PrintBridgeDevices.ExecuteDeleteAsync(Ct);
        return host;
    }

    private static async Task<HeadlessChromium> BrowserAsync(TenantVisualWebHost host, string culture, int width, int height, string theme)
    {
        var browser = await host.BrowserAsync(culture, width, height, mobile: width < 992, Ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the first setup checks.");
        return await browser.SetUpAsync(async started =>
        {
            if (width < 640)
                await started.AddScriptBeforePageScriptsAsync("Object.defineProperty(navigator, 'userAgentData', { value: { mobile: true, platform: 'Android' } });", Ct);
            await started.NavigateAsync(new Uri(host.BaseAddress, "/css/site.css"), Ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); return true; }})()", Ct);
            await started.NavigateAsync(new Uri(host.BaseAddress, "/print-bridge/setup"), Ct);
            if (!await started.WaitForAsync("!!window.bootstrap", Wait, Ct))
                Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be measured.");
            Assert.True(await started.WaitForAsync("document.readyState === 'complete' && !!document.getElementById('pbFirstInstallScene')", Wait, Ct), $"The first setup did not open. {host.ServerErrors}");
        });
    }

    private static async Task SaveAsync(HeadlessChromium browser, string name)
    {
        if (Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS") is not { Length: > 0 } folder)
            return;
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"{name}.png"), await browser.CaptureScreenshotAsync(Ct), Ct);
    }
}
