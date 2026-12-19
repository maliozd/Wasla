using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-301 Order settings in a real headless Chromium browser against <see cref="TenantVisualWebHost"/> (fake data, Mock
/// providers): the one-column layout of the Figma page (2750:344), turning Order Sync off only after the shared confirmation
/// dialog (2754:1796) while turning it on stays one click, each switch's result in its own row, the confirmation
/// preference saved to the same per-user record as the Live Screen's, the notification summary following the shared
/// modal, the Manager's states (2754:1511), and Arabic right to left in the night palette on a 390 px phone. With
/// <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the screens are saved as PNG files. Skips only when no Chromium browser
/// is installed or Bootstrap cannot be loaded from its CDN.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrderSettingsBrowserTests
{
    private const string TenantThemeKey = "Wasla.tenant.theme";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    // Counts the application's POSTs and the confirmation dialogs opened.
    private const string Recorder = """
        window.__posts = [];
        window.__dialogs = 0;
        document.addEventListener('show.bs.modal', ev => { if (ev.target && ev.target.id === 'waslaConfirmDialog') window.__dialogs++; });
        const realFetch = window.fetch.bind(window);
        window.fetch = (url, options) => {
          if (options && options.method === 'POST') window.__posts.push(String((url && url.url) || url));
          return realFetch(url, options);
        };
        """;

    [Fact]
    public async Task TurningOrderSyncOff_AsksFirst_CancellingSendsNothing_ConfirmingSaves_AndTurningItOnIsOneClick()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 980, "light", ct);

        // The Figma column: 920 px, each group's title, description and scope above its card.
        var layout = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const r = el => el.getBoundingClientRect();
              const page = document.querySelector('.wasla-settings-page');
              const groups = [...document.querySelectorAll('.wasla-settings-group')].map(g => ({
                headerBottom: r(g.querySelector('.wasla-settings-group__header')).bottom,
                panelTop: r(g.querySelector('.wasla-settings-panel')).top,
                scope: g.querySelector('.wasla-settings-scope').textContent.trim(),
                rows: g.querySelectorAll('.wasla-settings-row').length
              }));
              const sw = r(document.getElementById('orderSyncToggle'));
              return { width: Math.round(r(page).width), titleLeft: Math.round(r(document.querySelector('h1')).left), pageLeft: Math.round(r(page).left),
                groups, switchSize: [Math.round(sw.width), Math.round(sw.height)],
                noticeHidden: document.getElementById('orderSyncOffNotice').hidden,
                overflow: document.documentElement.scrollWidth > document.documentElement.clientWidth };
            })()
            """, ct);
        Assert.Equal(920, layout.GetProperty("width").GetInt32());
        Assert.Equal(layout.GetProperty("pageLeft").GetInt32(), layout.GetProperty("titleLeft").GetInt32());
        var groups = layout.GetProperty("groups").EnumerateArray().ToArray();
        Assert.Equal(2, groups.Length);
        Assert.All(groups, g => Assert.True(g.GetProperty("headerBottom").GetDouble() < g.GetProperty("panelTop").GetDouble()));
        Assert.Equal(Resource("tr-TR", "Settings.Scope.Restaurant"), groups[0].GetProperty("scope").GetString());
        Assert.Equal(Resource("tr-TR", "Settings.Scope.OnlyYou"), groups[1].GetProperty("scope").GetString());
        Assert.Equal(3, groups[0].GetProperty("rows").GetInt32());
        Assert.Equal(2, groups[1].GetProperty("rows").GetInt32());
        Assert.Equal("[40,24]", layout.GetProperty("switchSize").GetRawText());
        Assert.True(layout.GetProperty("noticeHidden").GetBoolean());
        Assert.False(layout.GetProperty("overflow").GetBoolean());
        await SaveScreenshotAsync(browser, "tr-light-1440", ct);

        // Off asks first: the switch still shows "on" while the question is open, and nothing is sent.
        await ClickAsync(browser, "#orderSyncToggle", ct);
        var dialog = await DialogAsync(browser, ct);
        Assert.Equal(Resource("tr-TR", "Settings.OrderSynchronization.ConfirmOff.Title"), dialog.GetProperty("title").GetString());
        Assert.Equal(Resource("tr-TR", "Settings.OrderSynchronization.ConfirmOff.Body"), dialog.GetProperty("body").GetString());
        Assert.Equal(Resource("tr-TR", "Settings.OrderSynchronization.ConfirmOff.Hint"), dialog.GetProperty("hint").GetString());
        Assert.Equal(Resource("tr-TR", "Settings.OrderSynchronization.ConfirmOff.Confirm"), dialog.GetProperty("accept").GetString());
        Assert.Contains("btn-danger", dialog.GetProperty("acceptClass").GetString(), StringComparison.Ordinal);
        Assert.True(dialog.GetProperty("switchOn").GetBoolean());
        Assert.Equal(0, dialog.GetProperty("posts").GetInt32());
        await SaveScreenshotAsync(browser, "tr-light-1440-sync-off-confirm", ct);

        await ClickAsync(browser, "[data-wasla-confirm-cancel]", ct);
        Assert.True(await browser.WaitForAsync("!document.querySelector('#waslaConfirmDialog.show') && document.activeElement && document.activeElement.id === 'orderSyncToggle'", Wait, ct),
            "Cancel did not close the dialog and return focus to the switch.");
        var cancelled = await StateAsync(browser, ct);
        Assert.Equal(0, cancelled.GetProperty("posts").GetInt32());
        Assert.True(cancelled.GetProperty("switchOn").GetBoolean());
        Assert.True(cancelled.GetProperty("savedSync").GetBoolean());
        Assert.True(cancelled.GetProperty("noticeHidden").GetBoolean());

        // Confirming saves once; the row says so and the notice explains what off means.
        await ClickAsync(browser, "#orderSyncToggle", ct);
        await DialogAsync(browser, ct);
        await ClickAsync(browser, "[data-wasla-confirm-accept]", ct);
        Assert.True(await browser.WaitForAsync("document.querySelector('#orderSyncToggle').closest('[data-settings-row]').querySelector('[data-settings-feedback]').dataset.state === 'saved'", Wait, ct),
            $"The row did not report the save. {host.ServerErrors}");
        var off = await StateAsync(browser, ct);
        Assert.Equal("[\"/orders/sync-settings\"]", off.GetProperty("postList").GetRawText());
        Assert.False(off.GetProperty("switchOn").GetBoolean());
        Assert.False(off.GetProperty("savedSync").GetBoolean());
        Assert.False(off.GetProperty("noticeHidden").GetBoolean());
        Assert.Equal(Resource("tr-TR", "Common.Saved"), off.GetProperty("syncFeedback").GetString());
        Assert.Equal(Resource("tr-TR", "Settings.Passive"), off.GetProperty("syncState").GetString());
        Assert.Equal("orderSyncToggle", off.GetProperty("focus").GetString());
        await SaveScreenshotAsync(browser, "tr-light-1440-sync-off-saved", ct);

        // On is one click: no dialog.
        await ClickAsync(browser, "#orderSyncToggle", ct);
        Assert.True(await browser.WaitForAsync("window.__posts.length === 2 && document.querySelector('#orderSyncToggle').closest('[data-settings-row]').querySelector('[data-settings-feedback]').dataset.state === 'saved'", Wait, ct));
        var on = await StateAsync(browser, ct);
        Assert.Equal(2, on.GetProperty("dialogs").GetInt32());
        Assert.True(on.GetProperty("switchOn").GetBoolean());
        Assert.True(on.GetProperty("savedSync").GetBoolean());
        Assert.True(on.GetProperty("noticeHidden").GetBoolean());
        Assert.Equal(Resource("tr-TR", "Settings.Active"), on.GetProperty("syncState").GetString());
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task EachSwitch_SavesWhereItBelongs_AndTheNotificationSummaryFollowsTheSharedModal()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 980, "light", ct);
        var turkish = CultureInfo.GetCultureInfo("tr-TR");

        // The saved notification settings, in three short values.
        Assert.Equal(
            $"[\"{string.Format(Resource("tr-TR", "Settings.Notifications.Summary.SoundOn"), 3)}\",\"{Resource("tr-TR", "Settings.Notifications.Summary.BrowserOff")}\",\"{string.Format(Resource("tr-TR", "Settings.Notifications.Summary.Highlight"), Resource("tr-TR", "Notification.HighlightColorYellow"), Resource("tr-TR", "Notification.HighlightBehaviorFade").ToLower(turkish))}\"]",
            await browser.EvaluateAsync<string>("JSON.stringify([...document.querySelectorAll('[data-notification-summary]')].map(e => e.textContent))", ct));

        // Auto Approve: the order settings endpoint, the result in its row, the state word from the switch.
        await ClickAsync(browser, "#autoApproveToggle", ct);
        Assert.True(await browser.WaitForAsync("document.querySelector('#autoApproveToggle').closest('[data-settings-row]').querySelector('[data-settings-feedback]').dataset.state === 'saved'", Wait, ct));
        var autoApprove = await browser.EvaluateAsync<JsonElement>("""
            (async () => {
              const saved = await fetch('/orders/order-settings').then(r => r.json());
              const sw = document.getElementById('autoApproveToggle');
              const visible = [...sw.parentElement.querySelectorAll('.wasla-settings-switch__state')].filter(e => getComputedStyle(e).display !== 'none').map(e => e.textContent);
              return { saved: saved.autoApproveNewOrders, visible, posts: window.__posts, toasts: document.querySelectorAll('.wasla-toast').length };
            })()
            """, ct);
        Assert.True(autoApprove.GetProperty("saved").GetBoolean());
        Assert.Equal($"[\"{Resource("tr-TR", "Settings.Active")}\"]", autoApprove.GetProperty("visible").GetRawText());
        Assert.Equal("[\"/orders/order-settings\"]", autoApprove.GetProperty("posts").GetRawText());
        Assert.Equal(0, autoApprove.GetProperty("toasts").GetInt32());

        // "Ask before Approve and Mark ready" is the same per-user record the Live Screen reads.
        await ClickAsync(browser, "#orderActionPreferenceSwitch", ct);
        Assert.True(await browser.WaitForAsync($"document.querySelector('[data-order-action-preference-status]').textContent === {JsonSerializer.Serialize(Resource("tr-TR", "Orders.ActionPreference.Saved"))}", Wait, ct));
        var preference = await browser.EvaluateAsync<JsonElement>("""
            (async () => ({
              saved: (await fetch('/order-action-preference/current', { cache: 'no-store' }).then(r => r.json())).confirmRoutineActions,
              checked: document.getElementById('orderActionPreferenceSwitch').checked
            }))()
            """, ct);
        Assert.False(preference.GetProperty("saved").GetBoolean());
        Assert.False(preference.GetProperty("checked").GetBoolean());

        // The one shared modal: what it saves is what the summary shows next, and focus returns to its button.
        await ClickAsync(browser, "#notificationSettingsBtn", ct);
        // Fully open: Bootstrap ignores hide() while the modal is still fading in, so a save that finishes before then
        // would leave it open. Focus moves into the modal once the opening is over.
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#notificationSettingsModal.show') && !!document.getElementById('NewOrderSoundRepeatCount') && document.getElementById('notificationSettingsModal').contains(document.activeElement)", Wait, ct),
            $"The notification settings modal did not open. {host.ServerErrors}");
        await browser.EvaluateAsync<bool>("""
            (() => {
              const set = (id, value) => { const el = document.getElementById(id); el.value = value; el.dispatchEvent(new Event('change', { bubbles: true })); };
              set('NewOrderSoundRepeatCount', '2');
              set('NewOrderHighlightBehavior', 'pulse');
              return true;
            })()
            """, ct);
        await ClickAsync(browser, "#saveNotificationsBtn", ct);
        var expected = $"[\"{string.Format(Resource("tr-TR", "Settings.Notifications.Summary.SoundOn"), 2)}\",\"{Resource("tr-TR", "Settings.Notifications.Summary.BrowserOff")}\",\"{string.Format(Resource("tr-TR", "Settings.Notifications.Summary.Highlight"), Resource("tr-TR", "Notification.HighlightColorYellow"), Resource("tr-TR", "Notification.HighlightBehaviorPulse").ToLower(turkish))}\"]";
        Assert.True(await browser.WaitForAsync($"JSON.stringify([...document.querySelectorAll('[data-notification-summary]')].map(e => e.textContent)) === {JsonSerializer.Serialize(expected)}", Wait, ct),
            "The summary did not follow the saved modal: " + await browser.EvaluateAsync<string>("JSON.stringify([...document.querySelectorAll('[data-notification-summary]')].map(e => e.textContent))", ct));
        Assert.True(await browser.WaitForAsync("!document.querySelector('#notificationSettingsModal.show') && document.activeElement && document.activeElement.id === 'notificationSettingsBtn'", Wait, ct));
        Assert.Null(host.ServerErrors);
    }

    // Holds the page's first read of the order settings: the server answers at once, but the page receives the answer
    // only when the test calls window.__firstRead.release(). applied turns true once the page has handled it.
    private const string HoldFirstOrderSettingsRead = """
        window.__firstRead = { arrived: false, applied: false, release: null };
        const fetchBeforeHold = window.fetch;
        let firstReadHeld = false;
        window.fetch = (url, options) => {
          const isRead = String((url && url.url) || url).endsWith('/orders/order-settings') && !(options && options.method && options.method !== 'GET');
          if (!isRead || firstReadHeld) return fetchBeforeHold(url, options);
          firstReadHeld = true;
          const answer = fetchBeforeHold(url, options).then(resp => { window.__firstRead.arrived = true; return resp; });
          return new Promise((resolve, reject) => {
            window.__firstRead.release = () => answer.then(resp => {
              const json = resp.json.bind(resp);
              // The page applies the answer right after json() resolves; the timer runs only after that.
              resp.json = () => json().then(data => { setTimeout(() => { window.__firstRead.applied = true; }, 0); return data; });
              resolve(resp);
            }, reject);
          });
        };
        """;

    [Fact]
    public async Task TheFirstRead_AnsweringAfterAutoApproveIsSaved_DoesNotTurnTheSwitchBack()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 980, "light", ct, holdFirstRead: true);

        // The first read has its answer, Auto Approve off, but the page does not have it yet.
        Assert.True(await browser.WaitForAsync("window.__firstRead.arrived && !window.__firstRead.applied", Wait, ct),
            $"The page did not read its order settings. {host.ServerErrors}");

        await ClickAsync(browser, "#autoApproveToggle", ct);
        Assert.True(await browser.WaitForAsync("document.querySelector('#autoApproveToggle').closest('[data-settings-row]').querySelector('[data-settings-feedback]').dataset.state === 'saved'", Wait, ct),
            $"The row did not report the save. {host.ServerErrors}");

        // The older answer reaches the page only now.
        await browser.EvaluateAsync<bool>("(() => { window.__firstRead.release(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync("window.__firstRead.applied", Wait, ct), "The page did not receive the held read.");

        var state = await browser.EvaluateAsync<JsonElement>("""
            (async () => {
              const saved = await fetch('/orders/order-settings').then(r => r.json());
              const sw = document.getElementById('autoApproveToggle');
              const visible = [...sw.parentElement.querySelectorAll('.wasla-settings-switch__state')].filter(e => getComputedStyle(e).display !== 'none').map(e => e.textContent);
              return { saved: saved.autoApproveNewOrders, checked: sw.checked, visible, posts: window.__posts };
            })()
            """, ct);
        Assert.True(state.GetProperty("saved").GetBoolean());
        Assert.True(state.GetProperty("checked").GetBoolean(), "The older read turned the switch back off.");
        Assert.Equal($"[\"{Resource("tr-TR", "Settings.Active")}\"]", state.GetProperty("visible").GetRawText());
        Assert.Equal("[\"/orders/order-settings\"]", state.GetProperty("posts").GetRawText());
        Assert.Null(host.ServerErrors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangingAutoApprove_WhileTheFirstReadIsHeld_KeepsTheSavedReceiptPreferences(bool receiptOnAccepted)
    {
        var ct = TestContext.Current.CancellationToken;
        // Saved on Receipt and printer settings: receipts on demand (or when an order is approved), two copies. Order settings
        // has no control for either.
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) =>
        {
            var settings = db.Set<TenantOperationalSettings>().Single();
            settings.AutoApproveNewOrders = false;
            settings.AutoPrintReceiptOnAutoApprove = receiptOnAccepted;
            settings.ReceiptPrintCopyCount = 2;
        });
        Assert.Equal((false, receiptOnAccepted, 2), await SavedOrderSettingsAsync(host, ct));
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 980, "light", ct, holdFirstRead: true);
        Assert.True(await browser.WaitForAsync("window.__firstRead.arrived && !window.__firstRead.applied", Wait, ct),
            $"The page did not read its order settings. {host.ServerErrors}");

        await ClickAsync(browser, "#autoApproveToggle", ct);
        Assert.True(await browser.WaitForAsync("document.querySelector('#autoApproveToggle').closest('[data-settings-row]').querySelector('[data-settings-feedback]').dataset.state === 'saved'", Wait, ct),
            $"The row did not report the save. {host.ServerErrors}");

        // Auto Approve is saved; the receipt timing and the copy count are what they were.
        Assert.Equal((true, receiptOnAccepted, 2), await SavedOrderSettingsAsync(host, ct));

        await browser.EvaluateAsync<bool>("(() => { window.__firstRead.release(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync("window.__firstRead.applied", Wait, ct), "The page did not receive the held read.");
        var shown = await browser.EvaluateAsync<JsonElement>("""
            (() => ({ checked: document.getElementById('autoApproveToggle').checked, receipt: document.getElementById('autoReceiptCurrent').textContent }))()
            """, ct);
        Assert.True(shown.GetProperty("checked").GetBoolean());
        Assert.Equal(string.Format(Resource("tr-TR", "Settings.AutomaticReceipt.Current"), Resource("tr-TR", receiptOnAccepted ? "Settings.ReceiptCreation.OnAccepted" : "Settings.ReceiptCreation.Manual")), shown.GetProperty("receipt").GetString());
        Assert.Equal((true, receiptOnAccepted, 2), await SavedOrderSettingsAsync(host, ct));
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task ChangingTheCopyCountOnReceiptSettings_WhileTheFirstReadIsHeld_KeepsAutoApproveAndTheTiming()
    {
        var ct = TestContext.Current.CancellationToken;
        // The same script on Receipt and printer settings, which has no Auto Approve switch.
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) =>
        {
            var settings = db.Set<TenantOperationalSettings>().Single();
            settings.AutoApproveNewOrders = true;
            settings.AutoPrintReceiptOnAutoApprove = true;
            settings.ReceiptPrintCopyCount = 1;
        });
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 980, "light", ct, holdFirstRead: true, path: "/settings/receipt-printer");
        Assert.True(await browser.WaitForAsync("window.__firstRead.arrived && !window.__firstRead.applied", Wait, ct),
            $"The page did not read its order settings. {host.ServerErrors}");

        await browser.EvaluateAsync<bool>("""
            (() => {
              const select = document.getElementById('receiptPrintCopyCountSelect');
              select.value = '2';
              select.dispatchEvent(new Event('change', { bubbles: true }));
              return true;
            })()
            """, ct);
        Assert.True(await browser.WaitForAsync("window.__posts.length === 1 && !document.getElementById('receiptPrintCopyCountSelect').disabled", Wait, ct),
            $"The copy count was not saved. {host.ServerErrors}");
        Assert.Equal((true, true, 2), await SavedOrderSettingsAsync(host, ct));

        await browser.EvaluateAsync<bool>("(() => { window.__firstRead.release(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync("window.__firstRead.applied", Wait, ct), "The page did not receive the held read.");
        Assert.Equal("2", await browser.EvaluateAsync<string>("document.getElementById('receiptPrintCopyCountSelect').value", ct));
        Assert.Equal((true, true, 2), await SavedOrderSettingsAsync(host, ct));
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task ASaveThatFails_WhileTheFirstReadIsHeld_ShowsWhatIsSaved()
    {
        var ct = TestContext.Current.CancellationToken;
        // Auto Approve is on; the page's defaults say off, so a screen left on the defaults would show the wrong state.
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) => db.Set<TenantOperationalSettings>().Single().AutoApproveNewOrders = true);
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 980, "light", ct, holdFirstRead: true);
        Assert.True(await browser.WaitForAsync("window.__firstRead.arrived && !window.__firstRead.applied", Wait, ct),
            $"The page did not read its order settings. {host.ServerErrors}");

        // The save is refused before it reaches the server.
        await browser.EvaluateAsync<bool>("""
            (() => {
              const fetchBeforeRefusal = window.fetch;
              window.__reads = 0;
              window.fetch = (url, options) => {
                if (options && options.method === 'POST') return Promise.resolve(new Response('{}', { status: 500, headers: { 'Content-Type': 'application/json' } }));
                if (String((url && url.url) || url).endsWith('/orders/order-settings')) window.__reads++;
                return fetchBeforeRefusal(url, options);
              };
              return true;
            })()
            """, ct);
        await ClickAsync(browser, "#autoApproveToggle", ct);
        Assert.True(await browser.WaitForAsync("document.querySelector('#autoApproveToggle').closest('[data-settings-row]').querySelector('[data-settings-feedback]').dataset.state === 'failed'", Wait, ct),
            "The row did not report the failed save.");

        // The page reads again and shows the saved state; the held read, released last, changes nothing.
        Assert.True(await browser.WaitForAsync("window.__reads === 1 && document.getElementById('autoApproveToggle').checked", Wait, ct),
            "The page did not show the saved state after the failed save.");
        await browser.EvaluateAsync<bool>("(() => { window.__firstRead.release(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync("window.__firstRead.applied", Wait, ct), "The page did not receive the held read.");
        Assert.True(await browser.EvaluateAsync<bool>("document.getElementById('autoApproveToggle').checked", ct));
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task TheManagerStates_SyncOffAndSetup_ShowTheNoticeAndTheNotes_WithoutTheReceiptLink()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(tenantInSetup: true, seed: (db, _) =>
        {
            var settings = db.Set<TenantOperationalSettings>().Single();
            settings.OrderSyncEnabled = false;
            settings.AutoApproveNewOrders = true;
        });
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 1120, "light", ct, signInAs: "manager");

        var state = await browser.EvaluateAsync<JsonElement>("""
            (() => ({
              notice: !document.getElementById('orderSyncOffNotice').hidden,
              approvePending: !document.getElementById('autoApprovePendingSetup').hidden,
              receiptPending: !document.getElementById('receiptAutomationPendingSetup').hidden,
              link: !!document.querySelector('a[href="/settings/receipt-printer"]'),
              sync: document.getElementById('orderSyncToggle').checked,
              approve: document.getElementById('autoApproveToggle').checked
            }))()
            """, ct);
        Assert.True(state.GetProperty("notice").GetBoolean());
        Assert.True(state.GetProperty("approvePending").GetBoolean());
        Assert.True(state.GetProperty("receiptPending").GetBoolean());
        Assert.False(state.GetProperty("link").GetBoolean());
        Assert.False(state.GetProperty("sync").GetBoolean());
        Assert.True(state.GetProperty("approve").GetBoolean());
        await SaveScreenshotAsync(browser, "tr-light-1440-manager-states", ct);
        Assert.Null(host.ServerErrors);
    }

    [Theory]
    [InlineData("ar-SA", "dark", 390)]
    [InlineData("tr-TR", "dark", 1440)]
    [InlineData("ar-SA", "light", 1440)]
    public async Task EveryLanguageAndTheme_KeepsTheColumn_MirrorsRightToLeft_AndStacksOnPhones(string culture, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        await using var browser = await OpenAsync(host, culture, width, width < 992 ? 1800 : 980, theme, ct);

        var result = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const rows = [...document.querySelectorAll('.wasla-settings-row')].map(row => {
                const text = row.querySelector('.wasla-settings-row__text').getBoundingClientRect();
                const control = row.querySelector('.wasla-settings-row__control');
                const c = control ? control.getBoundingClientRect() : null;
                return c ? { below: c.top >= text.bottom - 1, besideEnd: c.top < text.bottom && (document.dir === 'rtl' ? c.right <= text.left + 1 : c.left >= text.right - 1) } : null;
              }).filter(Boolean);
              const panel = getComputedStyle(document.querySelector('.wasla-settings-panel')).backgroundColor;
              const arrow = document.querySelector('.wasla-settings-link__arrow');
              const link = document.querySelector('.wasla-settings-link');
              return {
                dir: document.documentElement.getAttribute('dir') || 'ltr',
                overflow: document.documentElement.scrollWidth > document.documentElement.clientWidth,
                rows, panel,
                arrow: arrow ? getComputedStyle(arrow).transform : null,
                linkColor: link ? getComputedStyle(link).color : null,
                text: getComputedStyle(document.querySelector('.wasla-settings-row__title')).color,
                summaryShown: !document.getElementById('notificationSettingsSummary').hidden
              };
            })()
            """, ct);

        Assert.Equal(culture == "ar-SA" ? "rtl" : "ltr", result.GetProperty("dir").GetString());
        Assert.False(result.GetProperty("overflow").GetBoolean());
        Assert.True(result.GetProperty("summaryShown").GetBoolean());
        foreach (var row in result.GetProperty("rows").EnumerateArray())
            Assert.True(width < 576 ? row.GetProperty("below").GetBoolean() : row.GetProperty("besideEnd").GetBoolean(), row.GetRawText());
        Assert.Equal(culture == "ar-SA" ? "matrix(-1, 0, 0, 1, 0, 0)" : "none", result.GetProperty("arrow").GetString());
        // The receipt link reads as the row's text, not as the dark theme's orange link colour.
        Assert.Equal(result.GetProperty("text").GetString(), result.GetProperty("linkColor").GetString());
        // The night palette's card surface, or the light one.
        Assert.Equal(theme == "dark" ? "rgb(35, 32, 28)" : "rgb(255, 254, 250)", result.GetProperty("panel").GetString());

        // Every switch is named by its row's title.
        var names = (await browser.AccessibleNodesAsync("input[role=switch]", ct)).Select(n => n.Name).ToArray();
        Assert.Equal(
            new[] { Resource(culture, "Settings.OrderSynchronization.Title"), Resource(culture, "Settings.AutoApproval.Title"), Resource(culture, "Orders.ActionPreference.Label") },
            names);

        await SaveScreenshotAsync(browser, $"{culture}-{theme}-{width}", ct);
        Assert.Null(host.ServerErrors);
    }

    private static async Task<HeadlessChromium> OpenAsync(
        TenantVisualWebHost host, string culture, int width, int height, string theme, CancellationToken ct, string? signInAs = null,
        bool holdFirstRead = false, string path = "/settings/orders")
    {
        var browser = await host.BrowserAsync(culture, width, height, mobile: width < 992, ct, signInAs);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser Order settings checks.");
        browser = await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, ct);
            await started.NavigateAsync(new Uri(host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('{TenantThemeKey}', '{theme}'); return true; }})()", ct);
            await started.AddScriptBeforePageScriptsAsync(Recorder, ct);
            if (holdFirstRead)
                await started.AddScriptBeforePageScriptsAsync(HoldFirstOrderSettingsRead, ct);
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
            var loaded = path == "/settings/orders"
                ? "document.readyState === 'complete' && !!window.bootstrap && !!window.WaslaConfirm && !document.getElementById('notificationSettingsSummary').hidden"
                : "document.readyState === 'complete' && !!window.bootstrap";
            Assert.True(await browser.WaitForAsync(loaded, Wait, ct), $"{path} did not finish loading. {host.ServerErrors}");
            return browser;
        }
        catch
        {
            await browser.DisposeAsync();
            throw;
        }
    }

    /// <summary>Auto Approve, automatic receipts and the copy count as the tenant database holds them.</summary>
    private static async Task<(bool AutoApprove, bool AutoReceipt, int Copies)> SavedOrderSettingsAsync(TenantVisualWebHost host, CancellationToken ct)
    {
        await using var db = await host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        var settings = await db.Set<TenantOperationalSettings>().AsNoTracking().SingleAsync(ct);
        return (settings.AutoApproveNewOrders, settings.AutoPrintReceiptOnAutoApprove, settings.ReceiptPrintCopyCount);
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

    /// <summary>Waits until the confirmation dialog is open and can be answered (it ignores answers for 250 ms).</summary>
    private static async Task<JsonElement> DialogAsync(HeadlessChromium browser, CancellationToken ct)
    {
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#waslaConfirmDialog.show') && document.getElementById('waslaConfirmDialog').contains(document.activeElement)", Wait, ct),
            "The confirmation dialog did not open.");
        await Task.Delay(300, ct);
        return await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const d = document.getElementById('waslaConfirmDialog');
              const part = n => d.querySelector('[data-wasla-confirm-' + n + ']');
              return { title: part('title').textContent, body: part('body').textContent, hint: part('hint').textContent,
                accept: part('accept').textContent, acceptClass: part('accept').className,
                switchOn: document.getElementById('orderSyncToggle').checked, posts: window.__posts.length };
            })()
            """, ct);
    }

    private static Task<JsonElement> StateAsync(HeadlessChromium browser, CancellationToken ct) =>
        browser.EvaluateAsync<JsonElement>("""
            (async () => {
              const sw = document.getElementById('orderSyncToggle');
              const row = sw.closest('[data-settings-row]');
              const saved = await fetch('/orders/sync-settings', { cache: 'no-store' }).then(r => r.json());
              return {
                posts: window.__posts.length, postList: window.__posts, dialogs: window.__dialogs,
                switchOn: sw.checked, savedSync: saved.orderSyncEnabled,
                noticeHidden: document.getElementById('orderSyncOffNotice').hidden,
                syncFeedback: row.querySelector('[data-settings-feedback]').textContent,
                syncState: [...row.querySelectorAll('.wasla-settings-switch__state')].find(e => getComputedStyle(e).display !== 'none').textContent,
                focus: document.activeElement ? document.activeElement.id : null
              };
            })()
            """, ct);

    /// <summary>Saves the viewport as a PNG when WASLA_TEST_SCREENSHOTS names a folder; otherwise does nothing.</summary>
    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"order-settings-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }

    private static string Resource(string culture, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .Where(element => element.Attribute("name")?.Value == key)
            .Select(element => element.Element("value")?.Value)
            .SingleOrDefault() ?? $"[missing {key} in {culture}]";
}
