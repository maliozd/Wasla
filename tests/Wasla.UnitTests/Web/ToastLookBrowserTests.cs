using System.Globalization;
using System.Text.Json;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The shared toast's look (WAS-351, from the Claude Design canvas "Wasla toast tasarımı") in a real headless Chromium
/// against <see cref="TenantVisualWebHost"/>, on the tenant shell and the Live Screen, light and dark, left to right and
/// right to left: one row with the 32 px icon, the message at 14 px 600 and the 36 px close button on one centre line;
/// each type's own icon, its inner parts in the type's tone and its drawing in the text colour; a named icon and tone (a
/// rejected order's confirmation in the danger tone) and the fallback for unknown names; the 3 px time bar along the
/// bottom edge, anchored at the reading direction's start and shrinking over the toast's time, hidden under reduced
/// motion; an error's tinted edge; and the approve and reject confirmations on the same opaque card as every other
/// toast, without the former glass variant. With <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the toasts are saved as
/// PNG files.
/// </summary>
[Trait("Category", "Browser")]
public sealed class ToastLookBrowserTests : IAsyncLifetime
{
    private const string TenantKey = "Wasla.tenant.theme";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("tr-TR", "light", "/settings/orders")]
    [InlineData("tr-TR", "dark", "/orders/live-display")]
    [InlineData("ar-SA", "light", "/orders/live-display")]
    [InlineData("ar-SA", "dark", "/settings/orders")]
    public async Task EachType_ShowsItsIconInItsTone_OnOneRow_WithTheTimeBarAtTheStart(string culture, string theme, string path)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, theme, ct);
        await LoadAsync(browser, path, ct);
        var rtl = culture.StartsWith("ar", StringComparison.Ordinal);
        var page = $"{path} {culture} {theme}";

        var successBorder = "";
        foreach (var (type, icon, tone) in new[]
                 {
                     ("success", "approve", "#46B37B"),
                     ("info", "info", "#5E9CEB"),
                     ("warning", "warning", "#E2AE2E"),
                     ("error", "error", "#E5646B")
                 })
        {
            var look = await ShowAsync(browser, $"WaslaToast.{type}('Sipariş onaylandı ve hazırlanıyor.', {{ key: 'look-{type}', durationMs: 60000 }})", $"look-{type}", ct);
            var where = $"{page} {type}: {look}";

            Assert.Equal(icon, look.GetProperty("icon").GetString());
            Assert.Equal(type == "error" ? "danger" : type, look.GetProperty("tone").GetString());
            AssertRow(look, rtl, where);

            // The inner parts take the tone, the drawing the toast's text colour.
            Assert.Equal(Rgb(tone), look.GetProperty("fill").GetString());
            Assert.Equal(look.GetProperty("text").GetString(), look.GetProperty("line").GetString());
            Assert.NotEqual(look.GetProperty("text").GetString(), look.GetProperty("fill").GetString());
            Assert.Equal("600", look.GetProperty("weight").GetString());
            Assert.Equal("14px", look.GetProperty("size").GetString());

            // An opaque card, at most 408 px wide.
            Assert.True(look.GetProperty("width").GetDouble() <= 408.5, where);
            Assert.True(look.GetProperty("opaque").GetBoolean(), where);

            // The time bar: 3 px along the bottom edge, over the toast's whole time, from the reading direction's start.
            var timer = look.GetProperty("timer");
            Assert.Equal("block", timer.GetProperty("display").GetString());
            Assert.Equal(3.0, timer.GetProperty("height").GetDouble(), 1.0);
            Assert.True(timer.GetProperty("bottomGap").GetDouble() <= 1.5, where);
            Assert.True(timer.GetProperty("startGap").GetDouble() <= 1.5, where);
            Assert.Equal("waslaToastTimer", timer.GetProperty("name").GetString());
            Assert.Equal("60s", timer.GetProperty("duration").GetString());

            if (type == "success")
                successBorder = look.GetProperty("border").GetString()!;
            else if (type == "error")
                Assert.NotEqual(successBorder, look.GetProperty("border").GetString());
            else
                Assert.Equal(successBorder, look.GetProperty("border").GetString());
        }

        // The bar shrinks while the toast is shown, toward the reading direction's start, where it stays anchored.
        var shrinking = await browser.EvaluateAsync<JsonElement>("""
            (async () => {
              document.querySelectorAll('.wasla-toast').forEach(t => t.remove());
              WaslaToast.warning('-', { key: 'look-shrink', durationMs: 4000 });
              const toast = document.querySelector('.wasla-toast[data-key="look-shrink"]');
              const bar = () => toast.querySelector('.wasla-toast__timer').getBoundingClientRect();
              await new Promise(r => setTimeout(r, 400));
              const first = bar().width;
              await new Promise(r => setTimeout(r, 1200));
              const t = toast.getBoundingClientRect(), b = bar(), border = parseFloat(getComputedStyle(toast).borderTopWidth) || 0;
              return { first, second: b.width, leftGap: b.left - t.left - border, rightGap: t.right - border - b.right };
            })()
            """, ct);
        Assert.True(shrinking.GetProperty("second").GetDouble() < shrinking.GetProperty("first").GetDouble() - 20, $"{page}: the time bar does not shrink: {shrinking}");
        var startGap = shrinking.GetProperty(rtl ? "rightGap" : "leftGap").GetDouble();
        var endGap = shrinking.GetProperty(rtl ? "leftGap" : "rightGap").GetDouble();
        Assert.True(startGap <= 1.5 && endGap > 20, $"{page}: the time bar is not anchored at the reading direction's start: {shrinking}");

        // The confirmations of an approved and a rejected order, and an error, as the Live Screen stacks them.
        var approve = await ShowAsync(browser, "WaslaToast.success('Sipariş onaylandı ve hazırlanıyor.', { key: 'order-approve-success', icon: 'approve', durationMs: 60000 })", "order-approve-success", ct, clear: true);
        var reject = await ShowAsync(browser, "WaslaToast.success('Sipariş reddedildi.', { key: 'order-reject-success', icon: 'reject', tone: 'danger', durationMs: 60000 })", "order-reject-success", ct, clear: false);
        var error = await ShowAsync(browser, "WaslaToast.error('Sipariş onaylanamadı.', { key: 'look-stack-error', durationMs: 60000 })", "look-stack-error", ct, clear: false);
        foreach (var confirmation in new[] { approve, reject })
        {
            Assert.True(confirmation.GetProperty("width").GetDouble() <= 408.5, $"{page}: {confirmation}");
            Assert.True(confirmation.GetProperty("opaque").GetBoolean(), $"{page}: {confirmation}");
            Assert.Equal("none", confirmation.GetProperty("backdrop").GetString());
            Assert.Equal("600", confirmation.GetProperty("weight").GetString());
            AssertRow(confirmation, rtl, $"{page}: {confirmation}");
        }
        Assert.Equal("reject", reject.GetProperty("icon").GetString());
        Assert.Equal("danger", reject.GetProperty("tone").GetString());
        Assert.Equal(Rgb("#E5646B"), reject.GetProperty("fill").GetString());
        Assert.Equal(error.GetProperty("timer").GetProperty("background").GetString(), reject.GetProperty("timer").GetProperty("background").GetString());
        // A rejection is not an error: its edge is the plain one.
        Assert.Equal(approve.GetProperty("border").GetString(), reject.GetProperty("border").GetString());
        await SaveScreenshotAsync(browser, $"toast-look-{culture}-{theme}{path.Replace('/', '-')}", ct);

        // An unknown icon or tone falls back to the type's own.
        var unknown = await ShowAsync(browser, "WaslaToast.info('-', { key: 'look-unknown', icon: 'nope', tone: 'purple', durationMs: 60000 })", "look-unknown", ct);
        Assert.Equal("info", unknown.GetProperty("icon").GetString());
        Assert.Equal("info", unknown.GetProperty("tone").GetString());
    }

    [Theory]
    [InlineData("tr-TR", "light")]
    [InlineData("ar-SA", "dark")]
    public async Task UnderReducedMotion_TheTimeBarIsHidden_AndTheCardKeepsItsRow(string culture, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, theme, ct);
        await browser.SetReducedMotionAsync("reduce", ct);
        await LoadAsync(browser, "/orders/live-display", ct);

        var look = await ShowAsync(browser, "WaslaToast.success('Fiş yazdırma kuyruğuna gönderildi.', { key: 'look-reduced', icon: 'receipt', tone: 'info', durationMs: 60000 })", "look-reduced", ct);

        Assert.Equal("none", look.GetProperty("timer").GetProperty("display").GetString());
        Assert.Equal("receipt", look.GetProperty("icon").GetString());
        Assert.Equal(Rgb("#5E9CEB"), look.GetProperty("fill").GetString());
        AssertRow(look, culture.StartsWith("ar", StringComparison.Ordinal), $"{culture} {theme} reduced motion: {look}");
    }

    /// <summary>The 32 px icon, the message and the 36 px close button on one centre line, the icon at the start.</summary>
    private static void AssertRow(JsonElement look, bool rtl, string where)
    {
        Assert.Equal(32.0, look.GetProperty("iconWidth").GetDouble(), 1.0);
        Assert.Equal(32.0, look.GetProperty("iconHeight").GetDouble(), 1.0);
        Assert.Equal(36.0, look.GetProperty("closeWidth").GetDouble(), 1.0);
        Assert.Equal(36.0, look.GetProperty("closeHeight").GetDouble(), 1.0);
        var centres = look.GetProperty("centres").EnumerateArray().Select(c => c.GetDouble()).ToArray();
        Assert.True(centres.Max() - centres.Min() <= 1, $"{where}: the icon, message and close button are not on one centre line");
        Assert.True(rtl ? look.GetProperty("iconStartsAfterMessage").GetBoolean() : look.GetProperty("iconEndsBeforeMessage").GetBoolean(),
            $"{where}: the icon is not at the reading direction's start");
    }

    private static string Rgb(string hex) => string.Create(CultureInfo.InvariantCulture,
        $"rgb({Convert.ToInt32(hex[1..3], 16)}, {Convert.ToInt32(hex[3..5], 16)}, {Convert.ToInt32(hex[5..7], 16)})");

    /// <summary>Shows a toast with <paramref name="call"/> and measures the one with <paramref name="key"/> once it has come in.</summary>
    private static async Task<JsonElement> ShowAsync(HeadlessChromium browser, string call, string key, CancellationToken ct, bool clear = true)
    {
        await browser.EvaluateAsync<bool>($"(() => {{ {(clear ? "document.querySelectorAll('.wasla-toast').forEach(t => t.remove());" : "")} {call}; return true; }})()", ct);
        var selector = $".wasla-toast[data-key=\"{key}\"]";
        Assert.True(await browser.WaitForAsync($"(() => {{ const t = document.querySelector('{selector}'); return !!t && getComputedStyle(t).opacity === '1'; }})()", Wait, ct),
            $"The toast {key} did not come in.");
        return await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const t = document.querySelector('{{selector}}');
              const r = e => e.getBoundingClientRect();
              const icon = t.querySelector('.wasla-toast__icon');
              const message = t.querySelector('.wasla-toast__message');
              const close = t.querySelector('.wasla-toast__close');
              const timer = t.querySelector('.wasla-toast__timer');
              const fill = t.querySelector('.wasla-toast__icon-fill');
              const band = t.querySelector('.wasla-toast__icon-band');
              const line = t.querySelector('.wasla-toast__icon-line');
              const style = getComputedStyle(t);
              const border = parseFloat(style.borderTopWidth) || 0;
              const tr = r(t);
              const background = style.backgroundColor;
              const timerStyle = getComputedStyle(timer);
              const rtl = getComputedStyle(document.documentElement).direction === 'rtl';
              return {
                icon: icon.getAttribute('data-icon'),
                tone: t.getAttribute('data-tone'),
                iconWidth: r(icon).width, iconHeight: r(icon).height,
                closeWidth: r(close).width, closeHeight: r(close).height,
                centres: [icon, message, close].map(e => r(e).top + r(e).height / 2),
                iconEndsBeforeMessage: r(icon).right <= r(message).left + 0.5,
                iconStartsAfterMessage: r(icon).left >= r(message).right - 0.5,
                fill: fill ? getComputedStyle(fill).fill : getComputedStyle(band).stroke,
                line: getComputedStyle(line).stroke,
                text: style.color,
                weight: getComputedStyle(message).fontWeight,
                size: getComputedStyle(message).fontSize,
                width: tr.width,
                opaque: /^rgb\(/.test(background),
                backdrop: style.backdropFilter || 'none',
                border: style.borderTopColor,
                timer: {
                  display: timerStyle.display,
                  height: r(timer).height,
                  bottomGap: tr.bottom - border - r(timer).bottom,
                  startGap: rtl ? tr.right - border - r(timer).right : r(timer).left - tr.left - border,
                  name: timerStyle.animationName,
                  duration: timerStyle.animationDuration,
                  background: timerStyle.backgroundColor
                }
              };
            })()
            """, ct);
    }

    /// <summary>A signed-in browser at 1,280 px with the tenant theme stored before any tenant page loads.</summary>
    private async Task<HeadlessChromium> BrowserAsync(string culture, string theme, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync(culture, 1280, 860, mobile: false, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the toast look checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, ct);
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('{TenantKey}', '{theme}'); return true; }})()", ct);
        });
    }

    private async Task LoadAsync(HeadlessChromium browser, string path, CancellationToken ct)
    {
        // The layouts load Bootstrap from its CDN; one retry absorbs a slow CDN response.
        try { await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct); }
        catch (TimeoutException) { await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct); }
        Assert.True(await browser.WaitForAsync("!!window.WaslaToast && document.readyState === 'complete'", Wait, ct), $"{path} did not load the toasts. {_host.ServerErrors}");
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
}
