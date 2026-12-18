using System.Text.Json;
using System.Xml.Linq;
using Wasla.Application.Branding;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Branding;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-301 Account settings in a real headless Chromium browser against <see cref="TenantVisualWebHost"/> (fake data):
/// the one-column layout of the Figma page (2751:522, night 2752:1010, phone 2753:1149, Arabic 2753:1525), the theme
/// choice with "Match device" kept in the same browser store as the sidebar's button, the phone strip of section links
/// (2763:1677), the panel language as the sidebar's culture link, and the restaurant logo's preview, Cancel and the
/// confirmation before removing it. With <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the screens are saved as PNG
/// files. Skips only when no Chromium browser is installed or Bootstrap cannot be loaded from its CDN.
/// </summary>
[Trait("Category", "Browser")]
public sealed class AccountSettingsBrowserTests
{
    private const string TenantThemeKey = "Wasla.tenant.theme";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    public static TheoryData<string, string, int, int> Layouts() => new()
    {
        { "tr-TR", "light", 1440, 1000 },
        { "tr-TR", "dark", 1440, 1000 },
        { "tr-TR", "light", 390, 844 },
        { "ar-SA", "dark", 390, 844 }
    };

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheLayout_FollowsTheFigmaColumn_InEachThemeDirectionAndWidth(string culture, string theme, int width, int height)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: SeedLogo);
        await using var browser = await OpenAsync(host, culture, width, height, theme, ct);
        var phone = width < 576;

        var layout = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const r = el => el.getBoundingClientRect();
              const size = el => [Math.round(r(el).width), Math.round(r(el).height)];
              const groups = [...document.querySelectorAll('.wasla-settings-group')].map(g => ({
                id: g.id,
                headerAbove: r(g.querySelector('.wasla-settings-group__header')).bottom < r(g.querySelector('.wasla-settings-panel')).top,
                scope: (g.querySelector('.wasla-settings-group__header .wasla-settings-scope') || { textContent: '' }).textContent.trim()
              }));
              const strip = document.querySelector('[data-settings-sections]');
              const emailRow = document.getElementById('emailLanguageForm');
              const save = emailRow.querySelector('.wasla-settings-primary');
              const select = document.getElementById('emailLanguage');
              const profile = document.querySelector('.wasla-account-profile');
              return {
                dir: document.documentElement.getAttribute('dir'),
                pageWidth: Math.round(r(document.querySelector('.wasla-settings-page')).width),
                titleLeft: Math.round(r(document.querySelector('h1')).left), pageLeft: Math.round(r(document.querySelector('.wasla-settings-page')).left),
                groups,
                strip: getComputedStyle(strip).display === 'none' ? null : { top: Math.round(r(strip).top), links: [...strip.querySelectorAll('a')].map(a => [a.textContent.trim(), a.getAttribute('aria-current')]) },
                avatar: size(document.querySelector('.wasla-account-avatar')), avatarRadius: getComputedStyle(document.querySelector('.wasla-account-avatar')).borderRadius,
                select: size(select), panelLanguage: size(document.getElementById('panelLanguageToggle')),
                chevron: getComputedStyle(select).backgroundPosition,
                saveColours: [getComputedStyle(save).backgroundColor, getComputedStyle(save).color], saveHeight: Math.round(r(save).height),
                controlBelowText: r(emailRow.querySelector('.wasla-settings-row__control')).top >= r(emailRow.querySelector('.wasla-settings-row__text')).bottom,
                lastLoginBelow: r(profile.querySelector('.wasla-account-profile__last-login')).top >= r(profile.querySelector('.wasla-account-profile__identity')).bottom,
                themeChecked: (document.querySelector('input[name="themeChoice"]:checked') || {}).value || null,
                choices: [...document.querySelectorAll('.wasla-settings-choice')].map(c => Math.round(r(c).left)),
                rem: parseFloat(getComputedStyle(document.documentElement).fontSize),
                overflow: document.documentElement.scrollWidth > document.documentElement.clientWidth
              };
            })()
            """, ct);

        Assert.Equal(culture.StartsWith("ar", StringComparison.Ordinal) ? "rtl" : "ltr", layout.GetProperty("dir").GetString());
        Assert.False(layout.GetProperty("overflow").GetBoolean(), $"{culture} {width}px: the page overflows sideways");
        var groups = layout.GetProperty("groups").EnumerateArray().ToArray();
        Assert.Equal(["profile", "preferences", "restaurant"], groups.Select(g => g.GetProperty("id").GetString()));
        Assert.All(groups, g => Assert.True(g.GetProperty("headerAbove").GetBoolean()));
        Assert.Equal(Resource(culture, "Settings.Scope.OnlyYou"), groups[0].GetProperty("scope").GetString());
        Assert.Equal("", groups[1].GetProperty("scope").GetString());
        Assert.Equal(Resource(culture, "Settings.Scope.Restaurant"), groups[2].GetProperty("scope").GetString());
        // Figma's 48 px avatar and 180 × 36 lists at the page's rem (16 px on a desktop; a phone's text size scales them).
        var rem = layout.GetProperty("rem").GetDouble();
        string Size(double w, double h) => $"[{Math.Round(w * rem)},{Math.Round(h * rem)}]";
        Assert.Equal(Size(3, 3), layout.GetProperty("avatar").GetRawText());
        Assert.Equal("50%", layout.GetProperty("avatarRadius").GetString());
        Assert.Equal(Size(11.25, 2.25), layout.GetProperty("select").GetRawText());
        Assert.Equal(Size(11.25, 2.25), layout.GetProperty("panelLanguage").GetRawText());
        // The chevron sits after the text: on the right left to right, on the left right to left.
        var chevron = layout.GetProperty("chevron").GetString() ?? "";
        // Chromium reports "right 0.75rem" as "calc(100% - 12px)" and "left 0.75rem" as "12px".
        Assert.True(culture.StartsWith("ar", StringComparison.Ordinal) ? !chevron.Contains("100%", StringComparison.Ordinal) : chevron.StartsWith("calc(100% -", StringComparison.Ordinal),
            $"{culture}: the list's chevron is at {chevron}");
        // The Figma action orange in light mode (white 4.7:1), the night palette's action orange in dark mode.
        Assert.Equal(theme == "dark" ? "rgb(194, 83, 43)" : "rgb(200, 75, 15)", layout.GetProperty("saveColours")[0].GetString());
        Assert.Equal("rgb(255, 255, 255)", layout.GetProperty("saveColours")[1].GetString());
        Assert.Equal(Math.Round(2.5 * rem), layout.GetProperty("saveHeight").GetInt32());
        Assert.Equal(theme, layout.GetProperty("themeChecked").GetString());

        if (width >= 992)
        {
            Assert.Equal(920, layout.GetProperty("pageWidth").GetInt32());
            Assert.Equal(layout.GetProperty("pageLeft").GetInt32(), layout.GetProperty("titleLeft").GetInt32());
            Assert.Equal(JsonValueKind.Null, layout.GetProperty("strip").ValueKind);
            Assert.False(layout.GetProperty("controlBelowText").GetBoolean());
            Assert.False(layout.GetProperty("lastLoginBelow").GetBoolean());
            Assert.Equal(2, layout.GetProperty("choices").EnumerateArray().Select(x => x.GetInt32()).Distinct().Count());
        }
        else
        {
            var strip = layout.GetProperty("strip");
            Assert.Equal(
                [
                    $"{Resource(culture, "Settings.AccountSettings.Section.Profile")}:true",
                    $"{Resource(culture, "Settings.AccountSettings.Section.Preferences")}:",
                    $"{Resource(culture, "Settings.AccountSettings.Section.Restaurant")}:"
                ],
                strip.GetProperty("links").EnumerateArray().Select(l => $"{l[0].GetString()}:{l[1].GetString()}"));
            Assert.True(phone);
            Assert.True(layout.GetProperty("controlBelowText").GetBoolean());
            Assert.True(layout.GetProperty("lastLoginBelow").GetBoolean());
            Assert.Single(layout.GetProperty("choices").EnumerateArray().Select(x => x.GetInt32()).Distinct());
        }

        await SaveScreenshotAsync(browser, $"{culture}-{theme}-{width}-top", ct);
        await browser.EvaluateAsync<bool>("(() => { document.getElementById('preferences').scrollIntoView({ behavior: 'instant' }); return true; })()", ct);
        await SaveScreenshotAsync(browser, $"{culture}-{theme}-{width}-preferences", ct);
        await browser.EvaluateAsync<bool>("(() => { document.getElementById('restaurant').scrollIntoView({ behavior: 'instant' }); return true; })()", ct);
        await SaveScreenshotAsync(browser, $"{culture}-{theme}-{width}-restaurant", ct);
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task TheThemeChoice_AppliesAtOnce_MatchDeviceFollowsTheSystemAgain_AndShowsTheSidebarsChoice()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 1000, "light", ct, systemScheme: "dark");

        Assert.Equal("light|light|light", await ThemeAsync(browser, ct));

        await ClickAsync(browser, "label[for='themeChoiceDark']", ct);
        Assert.Equal("dark|dark|dark", await ThemeAsync(browser, ct));

        // Match device drops the choice: the system's dark applies, and a later system change follows.
        await ClickAsync(browser, "label[for='themeChoiceSystem']", ct);
        Assert.Equal("system|dark|", await ThemeAsync(browser, ct));
        await browser.SetSystemColorSchemeAsync("light", ct);
        Assert.True(await browser.WaitForAsync("document.documentElement.getAttribute('data-bs-theme') === 'light'", Wait, ct), "The page did not follow the system theme.");
        Assert.Equal("system|light|", await ThemeAsync(browser, ct));

        // The sidebar's button is the same store: its choice shows here, and stays after a reload.
        await ClickAsync(browser, ".wasla-theme-toggle", ct);
        Assert.Equal("dark|dark|dark", await ThemeAsync(browser, ct));
        await browser.NavigateAsync(new Uri(host.BaseAddress, "/settings/account"), ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('input[name=\"themeChoice\"]:checked')", Wait, ct));
        Assert.Equal("dark|dark|dark", await ThemeAsync(browser, ct));

        // Keyboard: the options are one radio group; an arrow key moves the choice.
        await browser.EvaluateAsync<bool>("(() => { document.getElementById('themeChoiceDark').focus(); return true; })()", ct);
        await browser.PressKeyAsync("ArrowRight", false, ct);
        Assert.Equal("system|light|", await ThemeAsync(browser, ct));
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task TheSectionLinks_OnAPhone_StayUnderTheTopBar_AndShowTheTappedOrScrolledSection()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: SeedLogo);
        await using var browser = await OpenAsync(host, "tr-TR", 390, 844, "light", ct);

        // A slow phone: the smooth scroll takes longer than on a desktop, and the tapped section stays current throughout.
        await browser.SetCpuThrottlingAsync(6, ct);
        await ClickAsync(browser, "a[href='#preferences']", ct, scroll: false);
        Assert.True(await browser.WaitForAsync(Settled("preferences"), Wait, ct), "Tapping Preferences did not bring its section under the strip.");
        await browser.SetCpuThrottlingAsync(1, ct);
        await Task.Delay(400, ct);
        var tapped = await SectionsAsync(browser, ct);
        Assert.Equal("preferences", tapped.GetProperty("current").GetString());
        Assert.Equal(0, tapped.GetProperty("stripTop").GetInt32());

        // By hand: a section resting at its scroll margin under the strip is the current one.
        await browser.EvaluateAsync<bool>("(() => { window.scrollTo({ top: 0, behavior: 'instant' }); return true; })()", ct);
        Assert.True(await browser.WaitForAsync("document.querySelector('a[href=\"#profile\"]').getAttribute('aria-current') === 'true'", Wait, ct));
        await browser.EvaluateAsync<bool>("(() => { document.getElementById('preferences').scrollIntoView({ behavior: 'instant' }); return true; })()", ct);
        Assert.True(await browser.WaitForAsync("document.querySelector('a[href=\"#preferences\"]').getAttribute('aria-current') === 'true'", Wait, ct),
            "A section resting at its scroll margin under the strip was not shown as current.");

        await browser.EvaluateAsync<bool>("(() => { window.scrollTo({ top: document.documentElement.scrollHeight, behavior: 'instant' }); return true; })()", ct);
        Assert.True(await browser.WaitForAsync("document.querySelector('a[href=\"#restaurant\"]').getAttribute('aria-current') === 'true'", Wait, ct),
            "Scrolling to the end did not show Restaurant as the current section.");
        Assert.Equal(0, (await SectionsAsync(browser, ct)).GetProperty("stripTop").GetInt32());

        await browser.EvaluateAsync<bool>("(() => { window.scrollTo({ top: 0, behavior: 'instant' }); return true; })()", ct);
        Assert.True(await browser.WaitForAsync("document.querySelector('a[href=\"#profile\"]').getAttribute('aria-current') === 'true'", Wait, ct),
            "Scrolling back up did not show Profile as the current section.");

        await ClickAsync(browser, "a[href='#restaurant']", ct, scroll: false);
        Assert.True(await browser.WaitForAsync(Settled("restaurant"), Wait, ct), "Tapping Restaurant did not bring its section under the strip.");
        Assert.Equal("restaurant", (await SectionsAsync(browser, ct)).GetProperty("current").GetString());
        await SaveScreenshotAsync(browser, "tr-TR-light-390-restaurant-tapped", ct);
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task ThePanelLanguage_IsTheSidebarsSetting_AndComesBackToAccountSettings()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 1000, "light", ct);

        await ClickAsync(browser, "#panelLanguageToggle", ct);
        Assert.True(await browser.WaitForAsync("document.querySelector('.wasla-settings-menu__list').classList.contains('show')", Wait, ct), "The language menu did not open.");
        await ClickAsync(browser, ".wasla-settings-menu__item[lang='en']", ct);
        Assert.True(await browser.WaitForAsync("document.documentElement.lang === 'en-US' && location.pathname === '/settings/account' && document.readyState === 'complete'", Wait, ct),
            "Choosing English did not come back to Account settings in English.");

        var after = await browser.EvaluateAsync<JsonElement>("""
            (() => ({
              title: document.querySelector('h1').textContent.trim(),
              toggle: document.getElementById('panelLanguageToggle').textContent.trim(),
              current: document.querySelector('.wasla-settings-menu__item[aria-current="true"]').getAttribute('lang'),
              sidebar: document.querySelector('.wasla-sidebar-lang-toggle .wasla-sidebar-action-label').textContent.trim()
            }))()
            """, ct);
        Assert.Equal(Resource("en-US", "Settings.AccountSettings.Title"), after.GetProperty("title").GetString());
        Assert.Equal("English", after.GetProperty("toggle").GetString());
        Assert.Equal("en", after.GetProperty("current").GetString());
        Assert.Equal("English", after.GetProperty("sidebar").GetString());
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task TheLogo_IsPreviewedWithSaveAndCancel_AndRemovingItAsksFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: SeedLogo);
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 1000, "light", ct);

        // A picked file is previewed with Save and Cancel in place of Remove; Cancel drops it.
        var picked = await browser.EvaluateAsync<JsonElement>($$"""
            (async () => {
              const q = s => document.querySelector(s);
              const state = () => ({ save: !q('[data-logo-save]').hidden, cancel: !q('[data-logo-cancel]').hidden, remove: !q('[data-logo-remove]').hidden,
                                     caption: q('[data-logo-preview-caption]').textContent.trim(), blob: !!(q('.wasla-restaurant-logo-frame img') || { src: '' }).src.startsWith('blob:') });
              const atRest = state();
              const input = document.getElementById('restaurantLogoFile');
              const png = Uint8Array.from(atob('{{Convert.ToBase64String(TestImages.Png(40, 40))}}'), c => c.charCodeAt(0));
              const dt = new DataTransfer(); dt.items.add(new File([png], 'logo.png', { type: 'image/png' }));
              input.files = dt.files; input.dispatchEvent(new Event('change', { bubbles: true }));
              const preview = state();
              q('[data-logo-cancel]').click();
              return { atRest, preview, cancelled: { ...state(), files: input.files.length, focus: document.activeElement.id } };
            })()
            """, ct);
        Assert.Equal("{\"save\":false,\"cancel\":false,\"remove\":true,\"caption\":\"" + Resource("tr-TR", "Settings.RestaurantLogo.Current") + "\",\"blob\":false}", picked.GetProperty("atRest").GetRawText());
        var preview = picked.GetProperty("preview");
        Assert.True(preview.GetProperty("save").GetBoolean());
        Assert.True(preview.GetProperty("cancel").GetBoolean());
        Assert.False(preview.GetProperty("remove").GetBoolean());
        Assert.True(preview.GetProperty("blob").GetBoolean());
        Assert.Equal(Resource("tr-TR", "Settings.RestaurantLogo.Preview"), preview.GetProperty("caption").GetString());
        var cancelled = picked.GetProperty("cancelled");
        Assert.False(cancelled.GetProperty("save").GetBoolean());
        Assert.True(cancelled.GetProperty("remove").GetBoolean());
        Assert.False(cancelled.GetProperty("blob").GetBoolean());
        Assert.Equal(0, cancelled.GetProperty("files").GetInt32());
        Assert.Equal("restaurantLogoFile", cancelled.GetProperty("focus").GetString());

        // Remove asks in the shared dialog; Cancel sends nothing and returns focus to the button.
        await ClickAsync(browser, "[data-logo-remove]", ct);
        var dialog = await DialogAsync(browser, ct);
        Assert.Equal(Resource("tr-TR", "Settings.RestaurantLogo.RemoveConfirm.Title"), dialog.GetProperty("title").GetString());
        Assert.Equal(Resource("tr-TR", "Settings.RestaurantLogo.RemoveConfirm.Body"), dialog.GetProperty("body").GetString());
        Assert.Equal(Resource("tr-TR", "Settings.RestaurantLogo.Remove"), dialog.GetProperty("accept").GetString());
        Assert.Contains("btn-danger", dialog.GetProperty("acceptClass").GetString(), StringComparison.Ordinal);
        await SaveScreenshotAsync(browser, "tr-TR-light-1440-remove-confirm", ct);
        await ClickAsync(browser, "[data-wasla-confirm-cancel]", ct);
        Assert.True(await browser.WaitForAsync("!document.querySelector('#waslaConfirmDialog.show') && document.activeElement && document.activeElement.hasAttribute('data-logo-remove')", Wait, ct),
            "Cancel did not close the dialog and return focus to Remove logo.");
        Assert.Equal(200, await LogoStatusAsync(browser, ct));

        // Confirming removes the logo: the page comes back with the storefront icon and the saved message.
        await ClickAsync(browser, "[data-logo-remove]", ct);
        await DialogAsync(browser, ct);
        await ClickAsync(browser, "[data-wasla-confirm-accept]", ct);
        Assert.True(await browser.WaitForAsync("document.readyState === 'complete' && !document.querySelector('[data-logo-remove]') && !document.querySelector('.wasla-restaurant-logo-frame img')", Wait, ct),
            "Confirming did not remove the logo.");
        var removed = await browser.EvaluateAsync<JsonElement>("""
            (() => ({ path: location.pathname, choose: document.querySelector('[data-logo-choose]').textContent.trim(), message: document.body.textContent }))()
            """, ct);
        Assert.Equal("/settings/account", removed.GetProperty("path").GetString());
        Assert.Equal(Resource("tr-TR", "Settings.RestaurantLogo.Add"), removed.GetProperty("choose").GetString());
        Assert.Contains(Resource("tr-TR", "Settings.RestaurantLogo.Removed"), removed.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Null(host.ServerErrors);
    }

    private static void SeedLogo(TenantDbContext db, DateTime now)
    {
        var content = TestImages.Png(64, 64);
        db.RestaurantLogos.Add(new RestaurantLogo
        {
            Id = Guid.Parse("00000000-0000-0000-0000-000000000001"),
            Content = content,
            Background = RestaurantLogoBackground.ThemeAware,
            ContentType = RestaurantLogoImage.Png,
            Version = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content), 0, 16).ToLowerInvariant()
        });
    }

    private static async Task<HeadlessChromium> OpenAsync(
        TenantVisualWebHost host, string culture, int width, int height, string theme, CancellationToken ct, string? systemScheme = null)
    {
        var browser = await host.BrowserAsync(culture, width, height, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser Account settings checks.");
        browser = await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(systemScheme ?? theme, ct);
            await started.NavigateAsync(new Uri(host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('{TenantThemeKey}', '{theme}'); return true; }})()", ct);
        });

        try
        {
            // The layout loads Bootstrap from its CDN; one retry absorbs a slow CDN response.
            try
            {
                await browser.NavigateAsync(new Uri(host.BaseAddress, "/settings/account"), ct);
            }
            catch (TimeoutException)
            {
                await browser.NavigateAsync(new Uri(host.BaseAddress, "/settings/account"), ct);
            }

            if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
                Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
            Assert.True(await browser.WaitForAsync("document.readyState === 'complete' && !!window.bootstrap && !!window.WaslaConfirm && !!window.WaslaTheme", Wait, ct),
                $"Account settings did not finish loading. {host.ServerErrors}");
            return browser;
        }
        catch
        {
            await browser.DisposeAsync();
            throw;
        }
    }

    /// <summary>A real mouse click in the middle of the element, scrolled into view first unless it is already on screen.</summary>
    private static async Task ClickAsync(HeadlessChromium browser, string selector, CancellationToken ct, bool scroll = true)
    {
        var point = await browser.EvaluateAsync<JsonElement>($$"""
            (async () => {
              const el = document.querySelector({{JsonSerializer.Serialize(selector)}});
              // Instant: Bootstrap makes scrolling smooth unless reduced motion is asked for.
              if ({{(scroll ? "true" : "false")}}) el.scrollIntoView({ block: 'center', behavior: 'instant' });
              // A smooth scroll already under way (focus moved by the page, a tapped in-page link) can still move the
              // page: wait until the element stays put for two frames.
              const frame = () => new Promise(resolve => requestAnimationFrame(() => resolve()));
              for (let i = 0, last = null, still = 0; i < 120 && still < 2; i++) {
                await frame();
                const top = el.getBoundingClientRect().top;
                still = top === last ? still + 1 : 0;
                last = top;
              }
              const r = el.getBoundingClientRect();
              const x = r.left + r.width / 2, y = r.top + r.height / 2;
              const hit = document.elementFromPoint(x, y);
              const describe = n => n ? n.tagName.toLowerCase() + (n.id ? '#' + n.id : '') + (n.className && n.className.baseVal === undefined ? '.' + String(n.className).trim().split(/\s+/).join('.') : '') : 'nothing';
              return { x, y, hit: hit && (hit === el || el.contains(hit)) ? '' : describe(hit), scrollY: window.scrollY };
            })()
            """, ct);
        Assert.True(point.GetProperty("hit").GetString() == "",
            $"{selector} is covered at its centre by {point.GetProperty("hit").GetString()} (scrollY {point.GetProperty("scrollY").GetDouble()})");
        await browser.ClickAtAsync(point.GetProperty("x").GetDouble(), point.GetProperty("y").GetDouble(), ct);
    }

    /// <summary>The checked theme option, the painted theme and the stored choice, joined with "|".</summary>
    private static Task<string> ThemeAsync(HeadlessChromium browser, CancellationToken ct) =>
        browser.EvaluateAsync<string>($$"""
            (() => [(document.querySelector('input[name="themeChoice"]:checked') || {}).value || '',
                    document.documentElement.getAttribute('data-bs-theme'),
                    localStorage.getItem('{{TenantThemeKey}}') || ''].join('|'))()
            """, ct);

    // The section has scrolled to just under the strip (its scroll margin) and the page has stopped moving.
    private static string Settled(string id) => $$"""
        (() => {
          const strip = document.querySelector('[data-settings-sections]').getBoundingClientRect();
          const top = document.getElementById('{{id}}').getBoundingClientRect().top;
          const atEnd = window.innerHeight + window.scrollY >= document.documentElement.scrollHeight - 2;
          const still = window.__lastY === window.scrollY;
          window.__lastY = window.scrollY;
          return still && (atEnd || (top >= strip.bottom - 1 && top <= strip.bottom + 40));
        })()
        """;

    private static Task<JsonElement> SectionsAsync(HeadlessChromium browser, CancellationToken ct) =>
        browser.EvaluateAsync<JsonElement>("""
            (() => {
              const strip = document.querySelector('[data-settings-sections]');
              const current = strip.querySelector('a[aria-current="true"]');
              return { current: current ? current.getAttribute('href').slice(1) : null, stripTop: Math.round(strip.getBoundingClientRect().top) };
            })()
            """, ct);

    /// <summary>Waits until the confirmation dialog is open and can be answered (it ignores answers for 250 ms).</summary>
    private static async Task<JsonElement> DialogAsync(HeadlessChromium browser, CancellationToken ct)
    {
        if (!await browser.WaitForAsync("!!document.querySelector('#waslaConfirmDialog.show') && document.getElementById('waslaConfirmDialog').contains(document.activeElement)", Wait, ct))
        {
            var state = await browser.EvaluateAsync<string>("""
                (() => { const d = document.getElementById('waslaConfirmDialog'); const a = document.activeElement;
                  return 'dialog: ' + d.className + ' display ' + getComputedStyle(d).display + '; focus: ' + (a ? a.tagName + '#' + a.id + '.' + a.className : 'none') + '; open: ' + window.WaslaConfirm.isOpen() + '; url: ' + location.href; })()
                """, ct);
            Assert.Fail("The confirmation dialog did not open. " + state);
        }

        await Task.Delay(300, ct);
        return await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const d = document.getElementById('waslaConfirmDialog');
              const part = n => d.querySelector('[data-wasla-confirm-' + n + ']');
              return { title: part('title').textContent, body: part('body').textContent, accept: part('accept').textContent, acceptClass: part('accept').className };
            })()
            """, ct);
    }

    private static Task<int> LogoStatusAsync(HeadlessChromium browser, CancellationToken ct) =>
        browser.EvaluateAsync<int>("fetch('/restaurant-logo', { cache: 'no-store' }).then(r => r.status)", ct);

    /// <summary>Saves the viewport as a PNG when WASLA_TEST_SCREENSHOTS names a folder; otherwise does nothing.</summary>
    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"account-settings-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }

    private static string Resource(string culture, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .Where(element => element.Attribute("name")?.Value == key)
            .Select(element => element.Element("value")?.Value)
            .SingleOrDefault() ?? $"[missing {key} in {culture}]";
}
