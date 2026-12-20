using System.Text.Json;
using System.Xml.Linq;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-301 slice 5: the one shared notification settings modal after the Figma section 2776:1902 (desktop 2776:1903, night
/// 2778:1957, phone 2778:2809, states 2778:2408), in a real headless Chromium browser against
/// <see cref="TenantVisualWebHost"/> (fake data, Mock providers). The header carries the title, the "Only you" chip and the
/// persistent-setting note above a thin line; the status sits beside the Notifications switch; browser notifications are a
/// switch of their own; the highlight colours are named chips; Close comes before Save, both full width on a phone; a
/// blocked browser permission is shown on the warning surface; and the shared toast is the plain one. The same modal opens
/// from Order settings and from the Live Screen. With <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the screens are saved as
/// PNG files. Skips only when no Chromium browser is installed or Bootstrap cannot be loaded from its CDN.
/// </summary>
[Trait("Category", "Browser")]
public sealed class NotificationSettingsModalBrowserTests
{
    private const string TenantThemeKey = "Wasla.tenant.theme";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    // Where the modal's parts are, measured in the open modal.
    private const string LayoutProbe = """
        (() => {
          const m = document.getElementById('notificationSettingsModal');
          const q = s => m.querySelector(s);
          const r = e => e.getBoundingClientRect();
          const rtl = document.documentElement.getAttribute('dir') === 'rtl';
          const middle = e => { const b = r(e); return (b.top + b.bottom) / 2; };
          const header = q('.modal-header'), footer = q('.modal-footer'), body = q('.modal-body');
          const label = q('label[for="NewOrderSoundEnabledToggle"]'), badge = q('#notificationStatusBadge');
          const select = q('#newOrderSoundSelect'), test = q('#testSelectedSoundBtn');
          const close = footer.querySelector('[data-bs-dismiss="modal"]'), save = q('#saveNotificationsBtn');
          const lum = c => { const v = c.match(/[\d.]+/g).slice(0, 3).map(x => { x /= 255; return x <= 0.03928 ? x / 12.92 : ((x + 0.055) / 1.055) ** 2.4; }); return 0.2126 * v[0] + 0.7152 * v[1] + 0.0722 * v[2]; };
          return {
            width: r(q('.modal-content')).width, viewport: document.documentElement.clientWidth,
            title: q('.modal-title').textContent.trim(),
            header: header.textContent.replace(/\s+/g, ' ').trim(),
            headerLine: getComputedStyle(header).borderBottomWidth, footerLine: getComputedStyle(footer).borderTopWidth,
            badgeBesideLabel: Math.abs(middle(label) - middle(badge)) <= 3
              && (rtl ? r(badge).right <= r(label).left + 1 : r(badge).left >= r(label).right - 1),
            browserApart: q('#ShowBrowserNotification').closest('section') !== q('#NewOrderSoundVolumePercent').closest('section')
              && Math.abs(middle(q('#ShowBrowserNotification')) - middle(q('#NewOrderSoundVolumePercent'))) > 20,
            chips: [...m.querySelectorAll('[data-highlight-chip]')].map(c => c.textContent.trim()),
            pressed: [...m.querySelectorAll('.wasla-color-swatch[data-highlight-color]')].map(b => b.getAttribute('aria-pressed')),
            testBelowSelect: r(test).top >= r(select).bottom - 1,
            footerOrder: [...footer.querySelectorAll('button')].map(b => b === close ? 'close' : b === save ? 'save' : b.id),
            closeBeforeSave: rtl ? r(close).left >= r(save).right - 1 : r(close).right <= r(save).left + 1,
            footerFill: (r(close).width + r(save).width) / footer.clientWidth,
            bodyOverflow: body.scrollWidth > body.clientWidth + 1,
            footerShown: r(save).bottom <= innerHeight + 1 && r(save).top >= 0,
            platformLum: lum(getComputedStyle(q('[data-preview-platform]')).backgroundColor)
          };
        })()
        """;

    [Theory]
    [InlineData("tr-TR", "light", 1440, 980)]
    [InlineData("tr-TR", "dark", 1440, 980)]
    [InlineData("tr-TR", "light", 390, 844)]
    [InlineData("ar-SA", "dark", 390, 844)]
    [InlineData("ar-SA", "light", 1440, 980)]
    public async Task TheModal_FollowsTheSettingsLayout_InEveryLanguageThemeAndWidth(string culture, string theme, int width, int height)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        await using var browser = await OpenAsync(host, culture, width, height, theme, "/settings/orders", ct);

        await OpenModalAsync(browser, host, "#notificationSettingsBtn", ct);
        await SaveScreenshotAsync(browser, $"{culture}-{theme}-{width}", ct);
        var layout = await browser.EvaluateAsync<JsonElement>(LayoutProbe, ct);
        var label = $"{culture} {theme} {width}px";

        var phone = width < 576;
        Assert.InRange(layout.GetProperty("width").GetDouble(), phone ? layout.GetProperty("viewport").GetDouble() - 20 : 519, phone ? layout.GetProperty("viewport").GetDouble() - 12 : 521);
        Assert.Equal(Resource(culture, "Notification.Settings"), layout.GetProperty("title").GetString());
        Assert.Contains(Resource(culture, "Settings.Scope.OnlyYou"), layout.GetProperty("header").GetString());
        Assert.Contains(Resource(culture, "Notification.PersistentHelp"), layout.GetProperty("header").GetString());
        Assert.Equal("1px", layout.GetProperty("headerLine").GetString());
        Assert.Equal("1px", layout.GetProperty("footerLine").GetString());
        Assert.True(layout.GetProperty("badgeBesideLabel").GetBoolean(), $"{label}: the status is not beside the Notifications label.");
        Assert.True(layout.GetProperty("browserApart").GetBoolean(), $"{label}: browser notifications are not a section of their own.");

        // Both choices are switches, named by their labels.
        AssertSwitch(await browser.AccessibleNodesAsync("#NewOrderSoundEnabledToggle", ct), Resource(culture, "Notification.Notifications"));
        AssertSwitch(await browser.AccessibleNodesAsync("#ShowBrowserNotification", ct), Resource(culture, "Notification.BrowserNotification"));

        // The colours by name, in the code's order; the saved one (the default yellow) is the pressed one.
        Assert.Equal(
            new[] { "Yellow", "Orange", "Blue", "Green", "Red", "Custom" }.Select(c => Resource(culture, "Notification.HighlightColor" + c)).ToArray(),
            layout.GetProperty("chips").EnumerateArray().Select(c => c.GetString()).ToArray());
        Assert.Equal("[\"true\",\"false\",\"false\",\"false\",\"false\"]", layout.GetProperty("pressed").GetRawText());

        // Close before Save in reading order; on a phone the two fill the row and the sound buttons go under the choice.
        Assert.Equal("[\"close\",\"save\"]", layout.GetProperty("footerOrder").GetRawText());
        Assert.True(layout.GetProperty("closeBeforeSave").GetBoolean(), $"{label}: Close does not come before Save.");
        Assert.Equal(phone, layout.GetProperty("testBelowSelect").GetBoolean());
        if (phone)
            Assert.True(layout.GetProperty("footerFill").GetDouble() >= 0.9, $"{label}: the footer buttons do not fill the row ({layout.GetProperty("footerFill").GetDouble():0.00}).");
        Assert.False(layout.GetProperty("bodyOverflow").GetBoolean(), $"{label}: the modal body scrolls sideways.");
        Assert.True(layout.GetProperty("footerShown").GetBoolean(), $"{label}: Save is outside the viewport.");

        // The preview's platform badge follows the theme.
        var platform = layout.GetProperty("platformLum").GetDouble();
        Assert.True(theme == "dark" ? platform < 0.2 : platform > 0.8, $"{label}: the preview's platform badge has luminance {platform:0.00}.");
        Assert.Null(host.ServerErrors);
    }

    // The browser reports blocked notifications, and the save answers with a server error.
    private const string BlockedPermissionAndFailingSave = """
        try { Object.defineProperty(window.Notification, 'permission', { configurable: true, get: () => 'denied' }); } catch (e) { }
        const fetchBeforeFailure = window.fetch;
        window.fetch = (url, options) => {
          const target = String((url && url.url) || url);
          if (options && options.method === 'POST' && new URL(target, location.href).pathname === '/notification-settings')
            return Promise.resolve(new Response('', { status: 500 }));
          return fetchBeforeFailure(url, options);
        };
        """;

    [Theory]
    [InlineData("tr-TR", "light", 1440, 980)]
    [InlineData("ar-SA", "dark", 390, 844)]
    public async Task ABlockedPermission_IsShownAsAWarning_AndAFailedSave_ShowsThePlainToast(string culture, string theme, int width, int height)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        await using var browser = await OpenAsync(host, culture, width, height, theme, "/settings/orders", ct, BlockedPermissionAndFailingSave);
        var label = $"{culture} {theme} {width}px";

        await OpenModalAsync(browser, host, "#notificationSettingsBtn", ct);
        await ClickAsync(browser, "#ShowBrowserNotification", ct);
        var denied = Resource(culture, "Notification.BrowserPermission.Denied");
        Assert.True(await browser.WaitForAsync($"document.getElementById('browserNotificationPermissionHelp').textContent.trim() === {JsonSerializer.Serialize(denied)}", Wait, ct),
            $"{label}: the blocked permission text is not shown.");
        var warning = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const help = document.getElementById('browserNotificationPermissionHelp');
              const cs = getComputedStyle(help), icon = getComputedStyle(help, '::before');
              return { state: help.getAttribute('data-permission'), checked: document.getElementById('ShowBrowserNotification').checked,
                       surface: cs.backgroundColor, icon: icon.content, iconFont: icon.fontFamily };
            })()
            """, ct);
        Assert.Equal("denied", warning.GetProperty("state").GetString());
        Assert.True(warning.GetProperty("checked").GetBoolean());
        Assert.NotEqual("rgba(0, 0, 0, 0)", warning.GetProperty("surface").GetString());
        Assert.NotEqual("none", warning.GetProperty("icon").GetString());
        Assert.Contains("bootstrap-icons", warning.GetProperty("iconFont").GetString());

        // The save fails: the modal stays open with the error toast, plain, in the top right corner.
        var failed = Resource(culture, "Notification.SettingsSaveFailed");
        await WatchToastAsync(browser, "error", failed, ct);
        await ClickAsync(browser, "#saveNotificationsBtn", ct);
        Assert.True(await browser.WaitForAsync($"[...document.querySelectorAll('.wasla-toast--error .wasla-toast__message')].some(e => e.textContent === {JsonSerializer.Serialize(failed)})", Wait, ct),
            $"{label}: the failed save showed no error toast.");
        AssertPlainToast(await ToastAsync(browser, "error", label, ct), label);
        await Task.Delay(400, ct);
        await SaveScreenshotAsync(browser, $"{culture}-{theme}-{width}-blocked-save-failed", ct);
        Assert.True(await browser.EvaluateAsync<bool>("document.getElementById('notificationSettingsModal').classList.contains('show')", ct),
            $"{label}: the modal closed after a failed save.");
        Assert.Null(host.ServerErrors);
    }

    [Theory]
    [InlineData("tr-TR", "light", 1280)]
    [InlineData("ar-SA", "dark", 1280)]
    public async Task TheLiveScreen_OpensTheSameModal_AndASavedChoice_ShowsThePlainToast(string culture, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        await using var browser = await OpenAsync(host, culture, width, 900, theme, "/orders/live-display", ct);
        var label = $"Live Screen {culture} {theme} {width}px";

        await ClickAsync(browser, "#ordersLiveDisplaySettingsToggle", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#ordersLiveDisplaySettingsMenu.show')", Wait, ct), $"{label}: the settings menu did not open.");
        await OpenModalAsync(browser, host, "#ordersLiveDisplayNotificationSettings", ct);
        var layout = await browser.EvaluateAsync<JsonElement>(LayoutProbe, ct);
        Assert.InRange(layout.GetProperty("width").GetDouble(), 519, 521);
        Assert.Equal("[\"close\",\"save\"]", layout.GetProperty("footerOrder").GetRawText());
        Assert.True(layout.GetProperty("closeBeforeSave").GetBoolean(), $"{label}: Close does not come before Save.");
        Assert.True(layout.GetProperty("badgeBesideLabel").GetBoolean(), $"{label}: the status is not beside the Notifications label.");

        // A colour of one's own: its chip is the chosen one and the preview takes it.
        await browser.EvaluateAsync<bool>("""
            (() => {
              const input = document.getElementById('NewOrderHighlightColorCustom');
              input.value = '#a0d8ef';
              input.dispatchEvent(new Event('input', { bubbles: true }));
              return true;
            })()
            """, ct);
        var custom = await browser.EvaluateAsync<JsonElement>("""
            (() => ({
              saved: document.getElementById('NewOrderHighlightColor').value,
              customChosen: document.querySelector('[data-highlight-custom]').classList.contains('active'),
              pressed: [...document.querySelectorAll('.wasla-color-swatch[data-highlight-color]')].filter(b => b.getAttribute('aria-pressed') === 'true').length,
              tone: document.querySelector('.order-highlight-preview-states').hasAttribute('data-new-tone')
            }))()
            """, ct);
        Assert.Equal("#a0d8ef", custom.GetProperty("saved").GetString());
        Assert.True(custom.GetProperty("customChosen").GetBoolean(), $"{label}: the custom chip is not shown as chosen.");
        Assert.Equal(0, custom.GetProperty("pressed").GetInt32());
        Assert.True(custom.GetProperty("tone").GetBoolean(), $"{label}: the preview did not take the custom colour.");
        await Task.Delay(300, ct);
        await SaveScreenshotAsync(browser, $"live-screen-{culture}-{theme}-{width}", ct);

        // Saving closes the modal and shows the saved toast, the same plain toast as everywhere else.
        var saved = Resource(culture, "Notification.SettingsSaved");
        await WatchToastAsync(browser, "success", saved, ct);
        await ClickAsync(browser, "#saveNotificationsBtn", ct);
        Assert.True(await browser.WaitForAsync($"[...document.querySelectorAll('.wasla-toast--success .wasla-toast__message')].some(e => e.textContent === {JsonSerializer.Serialize(saved)})", Wait, ct),
            $"{label}: saving showed no success toast. {host.ServerErrors}");
        AssertPlainToast(await ToastAsync(browser, "success", label, ct), label);
        Assert.True(await browser.WaitForAsync("!document.body.classList.contains('modal-open')", Wait, ct), $"{label}: the modal did not close after saving.");
        await Task.Delay(250, ct);
        await SaveScreenshotAsync(browser, $"live-screen-{culture}-{theme}-{width}-saved-toast", ct);
        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// Has the page read the next toast of this type that shows this message the moment it has come fully in. A toast
    /// leaves on its own (the success toast after 1.4 s, then a 0.18 s slide out), so the page reads it when its entry
    /// animation ends, whatever the test is doing then. Read later by the test, a slow runner found it sliding out
    /// (13.3 px from the edge) or already removed (WAS-316). Call it before the action that shows the toast.
    /// </summary>
    private static Task WatchToastAsync(HeadlessChromium browser, string type, string message, CancellationToken ct) =>
        browser.EvaluateAsync<bool>($$"""
            (() => {
              window.__waslaToastRead = null;
              const read = toast => {
                const cs = getComputedStyle(toast), r = toast.getBoundingClientRect();
                const alpha = c => { const v = c.match(/[\d.]+/g); return v.length > 3 ? +v[3] : 1; };
                const close = toast.querySelector('.wasla-toast__close');
                window.__waslaToastRead = { leaving: toast.classList.contains('is-leaving'),
                  backdrop: cs.backdropFilter, alpha: alpha(cs.backgroundColor), radius: cs.borderTopLeftRadius,
                  right: document.documentElement.clientWidth - r.right, top: r.top,
                  closeIcon: !!close.querySelector('svg'), closeName: close.getAttribute('aria-label') || '' };
              };
              const observer = new MutationObserver(records => records.forEach(record => record.addedNodes.forEach(node => {
                if (!(node instanceof Element) || !node.classList.contains('wasla-toast--{{type}}')
                    || node.querySelector('.wasla-toast__message')?.textContent !== {{JsonSerializer.Serialize(message)}})
                  return;
                observer.disconnect();
                Promise.all(node.getAnimations().map(a => a.finished)).then(() => read(node), () => read(node));
              })));
              observer.observe(document.body, { childList: true, subtree: true });
              return true;
            })()
            """, ct);

    /// <summary>Returns what <see cref="WatchToastAsync"/> read, once the page has read it.</summary>
    private static async Task<JsonElement> ToastAsync(HeadlessChromium browser, string type, string label, CancellationToken ct)
    {
        Assert.True(await browser.WaitForAsync("!!window.__waslaToastRead", Wait, ct), $"{label}: the {type} toast never came fully in.");
        var toast = await browser.EvaluateAsync<JsonElement>("window.__waslaToastRead", ct);
        Assert.False(toast.GetProperty("leaving").GetBoolean(), $"{label}: the {type} toast was already leaving when it came fully in.");
        return toast;
    }

    private static void AssertPlainToast(JsonElement toast, string label)
    {
        Assert.Equal("none", toast.GetProperty("backdrop").GetString());
        Assert.Equal(1, toast.GetProperty("alpha").GetDouble());
        Assert.Equal("14px", toast.GetProperty("radius").GetString());
        Assert.InRange(toast.GetProperty("right").GetDouble(), 14, 18);
        Assert.InRange(toast.GetProperty("top").GetDouble(), 14, 18);
        Assert.True(toast.GetProperty("closeIcon").GetBoolean(), $"{label}: the toast's close button has no icon.");
        Assert.NotEqual(string.Empty, toast.GetProperty("closeName").GetString());
    }

    private static void AssertSwitch(IReadOnlyList<AccessibleNode> nodes, string name)
    {
        var node = Assert.Single(nodes);
        Assert.Equal("switch", node.Role);
        Assert.Equal(name, node.Name);
    }

    /// <summary>Opens the modal from its button with a real click and waits until it is shown with focus inside.</summary>
    private static async Task OpenModalAsync(HeadlessChromium browser, TenantVisualWebHost host, string trigger, CancellationToken ct)
    {
        await ClickAsync(browser, trigger, ct);
        Assert.True(await browser.WaitForAsync(
                "!!document.querySelector('#notificationSettingsModal.show') && !!document.getElementById('NewOrderSoundRepeatCount') " +
                "&& document.getElementById('notificationSettingsModal').contains(document.activeElement)", Wait, ct),
            $"The notification settings modal did not open. {host.ServerErrors}");
        // The fade-in ends before the measurements and the screenshot.
        await Task.Delay(400, ct);
    }

    private static async Task<HeadlessChromium> OpenAsync(
        TenantVisualWebHost host, string culture, int width, int height, string theme, string path, CancellationToken ct, string? beforePage = null)
    {
        var browser = await host.BrowserAsync(culture, width, height, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser notification settings checks.");
        browser = await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, ct);
            await started.NavigateAsync(new Uri(host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('{TenantThemeKey}', '{theme}'); return true; }})()", ct);
            if (beforePage is not null)
                await started.AddScriptBeforePageScriptsAsync(beforePage, ct);
        });

        try
        {
            // The layout loads Bootstrap from its CDN; one retry absorbs a slow CDN response.
            try
            {
                await browser.NavigateAsync(new Uri(host.BaseAddress, path), ct);
            }
            catch (TimeoutException)
            {
                await browser.NavigateAsync(new Uri(host.BaseAddress, path), ct);
            }

            if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
                Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
            Assert.True(await browser.WaitForAsync(
                    "document.readyState === 'complete' && !!window.bootstrap && !!window.WaslaToast && !!(window.WaslaOrders && window.WaslaOrders.state && window.WaslaOrders.state.notificationSettings)",
                    Wait, ct),
                $"{path} did not finish loading. {host.ServerErrors}");
            return browser;
        }
        catch
        {
            await browser.DisposeAsync();
            throw;
        }
    }

    /// <summary>A real mouse click in the middle of the element.</summary>
    private static async Task ClickAsync(HeadlessChromium browser, string selector, CancellationToken ct)
    {
        var point = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const el = document.querySelector({{JsonSerializer.Serialize(selector)}});
              // Instant: Bootstrap makes scrolling smooth unless reduced motion is asked for.
              el.scrollIntoView({ block: 'center', behavior: 'instant' });
              const r = el.getBoundingClientRect();
              return { x: r.left + r.width / 2, y: r.top + r.height / 2 };
            })()
            """, ct);
        await browser.ClickAtAsync(point.GetProperty("x").GetDouble(), point.GetProperty("y").GetDouble(), ct);
    }

    /// <summary>Saves the viewport as a PNG when WASLA_TEST_SCREENSHOTS names a folder; otherwise does nothing.</summary>
    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"notification-modal-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }

    private static string Resource(string culture, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .Where(element => element.Attribute("name")?.Value == key)
            .Select(element => element.Element("value")?.Value)
            .SingleOrDefault() ?? $"[missing {key} in {culture}]";
}
