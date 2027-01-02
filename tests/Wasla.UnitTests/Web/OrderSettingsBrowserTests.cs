using System.Globalization;
using System.Text.Json;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Printing;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-301 Order settings in a real headless Chromium browser against <see cref="TenantVisualWebHost"/> (fake data, Mock
/// providers): the one-column layout of the Figma page (2750:344), the order intake row without a switch (WAS-343) and
/// its Store status link, each switch's result in its own row, the confirmation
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

    // Counts the application's POSTs.
    private const string Recorder = """
        window.__posts = [];
        const realFetch = window.fetch.bind(window);
        window.fetch = (url, options) => {
          if (options && options.method === 'POST') window.__posts.push(String((url && url.url) || url));
          return realFetch(url, options);
        };
        """;

    [Fact]
    public async Task TheOrderFlow_KeepsTheColumn_AndItsIntakeRowSaysHowToStopOrders_WithoutASwitch()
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
              const intake = document.querySelector('[data-order-intake-row]');
              const sw = r(document.getElementById('autoApproveToggle'));
              return { width: Math.round(r(page).width), titleLeft: Math.round(r(document.querySelector('h1')).left), pageLeft: Math.round(r(page).left),
                groups, switchSize: [Math.round(sw.width), Math.round(sw.height)],
                intakeFirst: intake === document.querySelector('.wasla-settings-group .wasla-settings-row'),
                intakeText: intake.querySelector('.wasla-settings-row__description').textContent,
                intakeControls: intake.querySelectorAll('input, button').length,
                intakeLinks: [...intake.querySelectorAll('a')].map(a => a.getAttribute('href')),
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
        // Order intake, Auto Approve, the preparation time (WAS-356), order numbers (WAS-358) and the automatic receipt.
        Assert.Equal(5, groups[0].GetProperty("rows").GetInt32());
        Assert.Equal(2, groups[1].GetProperty("rows").GetInt32());
        Assert.Equal("[40,24]", layout.GetProperty("switchSize").GetRawText());
        // Order intake is the first row of the order flow, with no switch; its one control is the link to Store status,
        // which every Orders restaurant has.
        Assert.True(layout.GetProperty("intakeFirst").GetBoolean());
        Assert.Equal(Resource("tr-TR", "Settings.OrderIntake.Description"), layout.GetProperty("intakeText").GetString());
        Assert.Equal(0, layout.GetProperty("intakeControls").GetInt32());
        Assert.Equal("[\"/platform-management\"]", layout.GetProperty("intakeLinks").GetRawText());
        Assert.False(layout.GetProperty("overflow").GetBoolean());
        Assert.Equal(0, await browser.EvaluateAsync<int>("window.__posts.length", ct));
        await SaveScreenshotAsync(browser, "tr-light-1440", ct);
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

    [Fact]
    public async Task TheOrderNumbering_IsSavedInItsRow_AndItsStartIsShown_UntilItIsTakenBack()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 980, "light", ct);
        const string row = "document.querySelector('[data-order-numbering]')";
        Assert.True(await browser.EvaluateAsync<bool>("document.getElementById('orderNumbering-KeepCounting').checked && document.getElementById('orderNumberingPending').hidden", ct));
        Assert.Equal(Resource("tr-TR", "Settings.OrderNumbering.ChangeNote"), await browser.EvaluateAsync<string>("document.getElementById('orderNumberingNote').textContent", ct));

        await ClickAsync(browser, "#orderNumbering-RestartDaily", ct);
        Assert.True(await browser.WaitForAsync($"{row}.querySelector('[data-settings-feedback]').dataset.state === 'saved' && !document.getElementById('orderNumberingPending').hidden", Wait, ct),
            $"The row did not report the save and its start. {host.ServerErrors}");
        Assert.Contains("05:00", await browser.EvaluateAsync<string>("document.getElementById('orderNumberingPending').textContent", ct), StringComparison.Ordinal);
        Assert.Equal(OrderNumberingMode.RestartDaily, await SavedNumberingAsync(host, ct));
        // Keyboard users stay where they were.
        Assert.Equal("orderNumbering-RestartDaily", await browser.EvaluateAsync<string>("document.activeElement.id", ct));

        await ClickAsync(browser, "#orderNumbering-KeepCounting", ct);
        Assert.True(await browser.WaitForAsync($"{row}.querySelector('[data-settings-feedback]').dataset.state === 'saved' && document.getElementById('orderNumberingPending').hidden", Wait, ct),
            $"Taking the change back still shows a start. {host.ServerErrors}");
        Assert.Equal(OrderNumberingMode.KeepCounting, await SavedNumberingAsync(host, ct));
        Assert.Equal(2, await browser.EvaluateAsync<int>("window.__posts.length", ct));
        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// The page was opened while Auto Approve was on; it was turned off elsewhere since. Choosing the numbering must not
    /// turn it on again, and the page then shows what is saved.
    /// </summary>
    [Fact]
    public async Task ChangingTheOrderNumbering_OnAPageWithOlderSettings_DoesNotPutThemBack()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) =>
        {
            var settings = db.Set<TenantOperationalSettings>().Single();
            settings.AutoApproveNewOrders = true;
            settings.AutoPrintReceiptOnAutoApprove = true;
            settings.ReceiptPrintCopyCount = 1;
        });
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 980, "light", ct);
        Assert.True(await browser.WaitForAsync("document.getElementById('autoApproveToggle').checked", Wait, ct), $"The page does not show Auto Approve on. {host.ServerErrors}");
        await using (var db = await host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct))
        {
            var settings = await db.Set<TenantOperationalSettings>().SingleAsync(ct);
            settings.AutoApproveNewOrders = false;
            settings.AutoPrintReceiptOnAutoApprove = false;
            settings.ReceiptPrintCopyCount = 3;
            await db.SaveChangesAsync(ct);
        }

        await ClickAsync(browser, "#orderNumbering-RestartDaily", ct);
        Assert.True(await browser.WaitForAsync("document.querySelector('[data-order-numbering] [data-settings-feedback]').dataset.state === 'saved'", Wait, ct),
            $"The row did not report the save. {host.ServerErrors}");

        Assert.Equal(OrderNumberingMode.RestartDaily, await SavedNumberingAsync(host, ct));
        Assert.Equal((false, false, 3), await SavedOrderSettingsAsync(host, ct));
        Assert.False(await browser.EvaluateAsync<bool>("document.getElementById('autoApproveToggle').checked", ct));
        Assert.Equal("[\"/orders/order-settings/numbering\"]", await browser.EvaluateAsync<string>("JSON.stringify(window.__posts)", ct));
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

    /// <summary>
    /// While the saved settings are not known yet, a change that was not saved leaves every control as it was before the
    /// press, an empty one included. Without internet the settings are read when the connection is back.
    /// </summary>
    [Theory]
    [InlineData("/settings/orders", false)]
    [InlineData("/settings/orders", true)]
    [InlineData("/settings/receipt-printer", false)]
    [InlineData("/settings/receipt-printer", true)]
    public async Task AChangeThatIsNotSaved_WhileTheFirstReadIsHeld_PutsTheControlBack(string path, bool refused)
    {
        var ct = TestContext.Current.CancellationToken;
        const string Controls = "JSON.stringify([...document.querySelectorAll('#autoApproveToggle, #receiptPrintCopyCountSelect, [name=\"receiptCreationTiming\"], [name=\"orderNumbering\"]')].map(e => e.id + '=' + (e.tagName === 'SELECT' ? e.value : e.checked)))";
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) =>
        {
            var settings = db.Set<TenantOperationalSettings>().Single();
            settings.AutoApproveNewOrders = false;
            settings.AutoPrintReceiptOnAutoApprove = false;
            settings.ReceiptPrintCopyCount = 2;
        });
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 980, "light", ct, holdFirstRead: true, path: path);
        Assert.True(await browser.WaitForAsync("window.__firstRead.arrived && !window.__firstRead.applied", Wait, ct),
            $"The page did not read its order settings. {host.ServerErrors}");

        if (refused)
        {
            // The server turns the save down, and the settings cannot be read afterwards either.
            await browser.EvaluateAsync<bool>("""
                (() => {
                  const fetchBeforeRefusal = window.fetch;
                  window.__failedReads = 0;
                  window.fetch = (url, options) => {
                    if (!String((url && url.url) || url).includes('/orders/order-settings')) return fetchBeforeRefusal(url, options);
                    if (options && options.method === 'POST') return Promise.resolve(new Response('{}', { status: 400, headers: { 'Content-Type': 'application/json' } }));
                    window.__failedReads++;
                    return Promise.reject(new TypeError('Failed to fetch'));
                  };
                  return true;
                })()
                """, ct);
        }
        else
        {
            await browser.SetOfflineAsync(true, ct);
        }

        var receipts = path == "/settings/receipt-printer";
        var before = await browser.EvaluateAsync<string>(Controls, ct);
        string[] changes = receipts
            ? ["document.getElementById('receiptTimingManual').click()", "(s => { s.value = '3'; s.dispatchEvent(new Event('change', { bubbles: true })); })(document.getElementById('receiptPrintCopyCountSelect'))"]
            : ["document.getElementById('autoApproveToggle').click()", "document.querySelector('[name=\"orderNumbering\"]:not(:checked)').click()"];
        for (var i = 0; i < changes.Length; i++)
        {
            var pressed = await browser.EvaluateAsync<string>($"(() => {{ {changes[i]}; return {Controls}; }})()", ct);
            Assert.NotEqual(before, pressed);
            var told = refused ? $"window.__failedReads === {i + 1}" : "!!document.querySelector('[data-request-notice=\"offline\"]')";
            Assert.True(await browser.WaitForAsync(
                $"{told} && !document.querySelector('#autoApproveToggle[aria-busy], #receiptPrintCopyCountSelect:disabled')", Wait, ct),
                "The page did not finish the change.");
            Assert.Equal(before, await browser.EvaluateAsync<string>(Controls, ct));
        }

        if (refused) return;

        // Changed elsewhere meanwhile, so only a new read can show it.
        await ChangeElsewhereAsync(host, s => { s.AutoApproveNewOrders = true; s.ReceiptPrintCopyCount = 3; }, ct);
        await browser.SetOfflineAsync(false, ct);
        Assert.True(await browser.WaitForAsync(receipts
                ? "document.getElementById('receiptTimingManual').checked && document.getElementById('receiptPrintCopyCountSelect').value === '3'"
                : "document.getElementById('autoApproveToggle').checked", Wait, ct),
            "The page did not read the settings when the connection was back.");
        Assert.Equal("[]", await browser.EvaluateAsync<string>("JSON.stringify(window.__posts)", ct));
        Assert.Null(host.ServerErrors);
    }

    // Settings requests that go wrong on the way. window.__fault.post: "lost" (the server saves, its answer never arrives)
    // or "unsent" (the server never hears of it); window.__fault.get: true makes every settings read fail. window.__sent
    // holds each POST's body.
    private const string FaultyNetwork = """
        window.__fault = { post: null, get: window.__faultyReads === true };
        window.__sent = [];
        window.__failedReads = 0;
        const fetchBeforeFaults = window.fetch;
        window.fetch = async (url, options) => {
          const path = String((url && url.url) || url);
          if (!/order-settings|template-settings|order-action-preference/.test(path)) return fetchBeforeFaults(url, options);
          if (options && options.method === 'POST') {
            window.__sent.push(String(options.body));
            if (window.__fault.post === 'unsent') throw new TypeError('Failed to fetch');
            const answer = await fetchBeforeFaults(url, options);
            if (window.__fault.post === 'lost') throw new TypeError('Failed to fetch');
            return answer;
          }
          if (window.__fault.get) {
            window.__failedReads++;
            throw new TypeError('Failed to fetch');
          }
          return fetchBeforeFaults(url, options);
        };
        """;

    /// <summary>
    /// A save whose answer is lost is reported by what the server has, not from memory; when that cannot be read either,
    /// the row says that it is not known.
    /// </summary>
    [Fact]
    public async Task ASaveWithoutAnAnswer_SaysWhatIsSaved_OrThatItIsNotKnown()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) => db.Set<TenantOperationalSettings>().Single().AutoApproveNewOrders = false);
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 980, "light", ct, extraScript: FaultyNetwork);

        // The server saved it.
        await SetFaultAsync(browser, "post: 'lost', get: false", ct);
        await ClickAsync(browser, "#autoApproveToggle", ct);
        await WaitForAutoApproveRowAsync(browser, "saved", ct);
        Assert.True(await browser.EvaluateAsync<bool>("document.getElementById('autoApproveToggle').checked", ct));
        Assert.True((await SavedOrderSettingsAsync(host, ct)).AutoApprove);

        // The server never heard of it: the switch goes back to what is saved.
        await SetFaultAsync(browser, "post: 'unsent', get: false", ct);
        await ClickAsync(browser, "#autoApproveToggle", ct);
        await WaitForAutoApproveRowAsync(browser, "failed", ct);
        Assert.True(await browser.EvaluateAsync<bool>("document.getElementById('autoApproveToggle').checked", ct));

        // Saved, but the page can find out nothing.
        await SetFaultAsync(browser, "post: 'lost', get: true", ct);
        await ClickAsync(browser, "#autoApproveToggle", ct);
        await WaitForAutoApproveRowAsync(browser, "unknown", ct);
        Assert.Equal(
            Resource("tr-TR", "Settings.SaveUnknown"),
            await browser.EvaluateAsync<string>("document.querySelector('#autoApproveToggle').closest('[data-settings-row]').querySelector('[data-settings-feedback]').textContent", ct));
        Assert.False((await SavedOrderSettingsAsync(host, ct)).AutoApprove);
        await SaveScreenshotAsync(browser, "save-not-known", ct);

        // The network is back: the next change is sent and reported as usual.
        await SetFaultAsync(browser, "post: null, get: false", ct);
        await ClickAsync(browser, "#autoApproveToggle", ct);
        await WaitForAutoApproveRowAsync(browser, "saved", ct);
        Assert.True((await SavedOrderSettingsAsync(host, ct)).AutoApprove);
        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// The page was opened before the receipt preferences were changed elsewhere. Turning automatic approval on sends that
    /// alone, and the page then shows the receipt choice as it is saved now.
    /// </summary>
    [Fact]
    public async Task TurningOnAutoApprove_OnAPageWithOlderSettings_DoesNotPutThemBack()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) =>
        {
            var settings = db.Set<TenantOperationalSettings>().Single();
            settings.AutoApproveNewOrders = false;
            settings.AutoPrintReceiptOnAutoApprove = true;
            settings.ReceiptPrintCopyCount = 1;
        });
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 980, "light", ct, extraScript: FaultyNetwork);
        await ChangeElsewhereAsync(host, settings =>
        {
            settings.AutoPrintReceiptOnAutoApprove = false;
            settings.ReceiptPrintCopyCount = 3;
        }, ct);

        await ClickAsync(browser, "#autoApproveToggle", ct);
        await WaitForAutoApproveRowAsync(browser, "saved", ct);

        Assert.Equal((true, false, 3), await SavedOrderSettingsAsync(host, ct));
        Assert.Equal("[\"autoApproveNewOrders=true\"]", await browser.EvaluateAsync<string>("JSON.stringify(window.__sent)", ct));
        Assert.Equal(
            string.Format(Resource("tr-TR", "Settings.AutomaticReceipt.Current"), Resource("tr-TR", "Settings.ReceiptCreation.Manual")),
            await browser.EvaluateAsync<string>("document.getElementById('autoReceiptCurrent').textContent", ct));
        Assert.Null(host.ServerErrors);
    }

    private const string HiddenPhoneTemplate = "{\"showCustomerPhone\":false,\"showDiscountRow\":false,\"receiptLanguage\":\"en\",\"receiptHeaderText\":\"Saved header\",\"receiptFooterText\":\"Saved footer\"}";

    /// <summary>
    /// Until the saved receipt settings are on the page nothing can be saved, and a load that failed says so and can be
    /// tried again: this page's defaults would print a hidden phone number again.
    /// </summary>
    [Fact]
    public async Task ReceiptSettings_ThatCouldNotBeLoaded_CannotBeSaved_AndCanBeLoadedAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) =>
        {
            var settings = db.Set<TenantOperationalSettings>().Single();
            settings.ReceiptTemplateSettingsJson = HiddenPhoneTemplate;
            settings.AutoPrintReceiptOnAutoApprove = false;
            settings.ReceiptPrintCopyCount = 2;
        });
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 980, "light", ct, path: "/settings/receipt-printer",
            extraScript: "window.__faultyReads = true;" + FaultyNetwork);

        // The template and the order settings: neither could be read. Save must not send this page's defaults.
        Assert.True(await browser.WaitForAsync("window.__failedReads === 2", Wait, ct), "The page did not try to read its settings.");
        await browser.EvaluateAsync<bool>("(() => { document.getElementById('saveReceiptTemplateBtn').click(); return true; })()", ct);
        Assert.False(await browser.WaitForAsync("window.__sent.length > 0", TimeSpan.FromSeconds(1), ct),
            "Settings that were never loaded were saved.");
        Assert.Equal(HiddenPhoneTemplate, await SavedTemplateAsync(host, ct));

        Assert.True(await browser.WaitForAsync("(e => !!e && getComputedStyle(e).display !== 'none')(document.getElementById('settingsLoadFailed'))", Wait, ct),
            "The page did not say that the settings could not be loaded.");
        Assert.Contains(Resource("tr-TR", "Settings.LoadFailed"),
            await browser.EvaluateAsync<string>("document.getElementById('settingsLoadFailed').textContent", ct), StringComparison.Ordinal);
        var closed = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              return {
                disabled: document.getElementById('saveReceiptTemplateBtn').disabled,
                shown: Array.from(document.querySelectorAll('[data-receipt-template-part]')).filter(p => getComputedStyle(p).display !== 'none').length,
                timing: document.querySelectorAll('input[name="receiptCreationTiming"]:checked').length,
                copies: document.getElementById('receiptPrintCopyCountSelect').value
              };
            })()
            """, ct);
        Assert.True(closed.GetProperty("disabled").GetBoolean());
        Assert.Equal((0, 0, ""), (closed.GetProperty("shown").GetInt32(), closed.GetProperty("timing").GetInt32(), closed.GetProperty("copies").GetString()));

        await SaveScreenshotAsync(browser, "receipt-settings-not-loaded", ct);

        // Tried again: closed while the read is under way, then the saved settings.
        await SetFaultAsync(browser, "post: null, get: false", ct);
        var hold = host.HoldNextRequest("GET", "/settings/receipt-printer/template-settings");
        await ClickAsync(browser, "#settingsLoadRetryBtn", ct);
        await hold.Reached.WaitAsync(Wait, ct);
        Assert.True(await browser.EvaluateAsync<bool>("document.getElementById('saveReceiptTemplateBtn').disabled && document.querySelector('.wasla-receipt-editor-layout').inert", ct),
            "The receipt settings could be changed before they were loaded.");
        hold.Release();
        await WaitForReceiptSettingsAsync(browser, ct);
        var shown = await ReceiptControlsAsync(browser, ct);
        Assert.False(shown.GetProperty("phone").GetBoolean());
        Assert.False(shown.GetProperty("discount").GetBoolean());
        Assert.Equal(("en", "Saved header", "Saved footer"), (shown.GetProperty("language").GetString(), shown.GetProperty("header").GetString(), shown.GetProperty("footer").GetString()));
        Assert.True(await browser.WaitForAsync("document.getElementById('receiptTimingManual').checked && document.getElementById('receiptPrintCopyCountSelect').value === '2'", Wait, ct),
            "The receipt timing and the copy count were not loaded again.");

        Assert.Equal("[]", await browser.EvaluateAsync<string>("JSON.stringify(window.__sent)", ct));
        Assert.Equal(HiddenPhoneTemplate, await SavedTemplateAsync(host, ct));
        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// The page was opened before the language, the phone and the discount were changed elsewhere: a save sends the changed
    /// switch alone, and the page then shows the others as they are saved. What is typed while a save runs stays.
    /// </summary>
    [Fact]
    public async Task ReceiptSettings_OnAPageWithOlderSettings_SendOnlyTheChange_AndKeepWhatIsTypedMeanwhile()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) =>
            db.Set<TenantOperationalSettings>().Single().ReceiptTemplateSettingsJson = "{\"receiptLanguage\":\"tr\"}");
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 980, "light", ct, path: "/settings/receipt-printer", extraScript: FaultyNetwork);
        await WaitForReceiptSettingsAsync(browser, ct);
        await ChangeElsewhereAsync(host, settings => settings.ReceiptTemplateSettingsJson = HiddenPhoneTemplate, ct);

        var hold = host.HoldNextRequest("POST", "/settings/receipt-printer/template-settings");
        await browser.EvaluateAsync<bool>("""
            (() => {
              const notes = document.querySelector('[data-setting="showProductNotes"]');
              notes.checked = false;
              notes.dispatchEvent(new Event('change', { bubbles: true }));
              document.getElementById('saveReceiptTemplateBtn').click();
              return true;
            })()
            """, ct);
        await hold.Reached.WaitAsync(Wait, ct);
        await TypeFooterAsync(browser, "Typed while saving ", ct);
        hold.Release();
        await WaitForToastAsync(browser, "Settings.SavedSuccessfully", ct);

        Assert.Equal("[\"{\\\"showProductNotes\\\":false}\"]", await browser.EvaluateAsync<string>("JSON.stringify(window.__sent)", ct));
        using (var saved = JsonDocument.Parse((await SavedTemplateAsync(host, ct))!))
        {
            Assert.False(saved.RootElement.GetProperty("showProductNotes").GetBoolean());
            Assert.False(saved.RootElement.GetProperty("showCustomerPhone").GetBoolean());
            Assert.False(saved.RootElement.GetProperty("showDiscountRow").GetBoolean());
            Assert.Equal("en", saved.RootElement.GetProperty("receiptLanguage").GetString());
            Assert.Equal("Saved footer", saved.RootElement.GetProperty("receiptFooterText").GetString());
        }

        var shown = await ReceiptControlsAsync(browser, ct);
        Assert.False(shown.GetProperty("phone").GetBoolean());
        Assert.False(shown.GetProperty("discount").GetBoolean());
        Assert.Equal(("en", "Saved header", "Typed while saving "), (shown.GetProperty("language").GetString(), shown.GetProperty("header").GetString(), shown.GetProperty("footer").GetString()));
        Assert.Null(host.ServerErrors);
    }

    /// <summary>Receipt settings, too, answer a lost save by what is saved, in the page's language, and keep unsaved changes.</summary>
    [Fact]
    public async Task ReceiptSettings_SavedWithoutAnAnswer_SayWhatIsSaved_OrThatItIsNotKnown_AndKeepTheChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) =>
            db.Set<TenantOperationalSettings>().Single().ReceiptTemplateSettingsJson = HiddenPhoneTemplate);
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 980, "light", ct, path: "/settings/receipt-printer", extraScript: FaultyNetwork);
        await WaitForReceiptSettingsAsync(browser, ct);

        await SetFaultAsync(browser, "post: 'unsent', get: false", ct);
        await TypeFooterAsync(browser, "First line\n\nSecond line", ct);
        await ClickAsync(browser, "#saveReceiptTemplateBtn", ct);
        await WaitForToastAsync(browser, "Settings.SaveFailed", ct);
        Assert.Equal("First line\n\nSecond line", (await ReceiptControlsAsync(browser, ct)).GetProperty("footer").GetString());

        await SetFaultAsync(browser, "post: 'lost', get: true", ct);
        await ClickAsync(browser, "#saveReceiptTemplateBtn", ct);
        await WaitForToastAsync(browser, "Settings.SaveUnknown", ct);

        // Saved again, and this time the page can read what the server made of the text.
        await SetFaultAsync(browser, "post: 'lost', get: false", ct);
        await ClickAsync(browser, "#saveReceiptTemplateBtn", ct);
        await WaitForToastAsync(browser, "Settings.SavedSuccessfully", ct);
        Assert.Equal("First line\nSecond line", (await ReceiptControlsAsync(browser, ct)).GetProperty("footer").GetString());
        using var saved = JsonDocument.Parse((await SavedTemplateAsync(host, ct))!);
        Assert.Equal("First line\nSecond line", saved.RootElement.GetProperty("receiptFooterText").GetString());
        Assert.False(saved.RootElement.GetProperty("showCustomerPhone").GetBoolean());
        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// The employee's "ask first" choice gets the same true answer as the order settings: saved although its answer was
    /// lost, not saved, or not known.
    /// </summary>
    [Fact]
    public async Task TheAskFirstChoice_SavedWithoutAnAnswer_SaysWhatIsSaved_OrThatItIsNotKnown()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 1200, "light", ct, extraScript: FaultyNetwork);

        // On at first; the server stores "off" and the answer is lost.
        Assert.Equal("true||", await PressAsync("post: 'lost', get: false", "off-saved"));
        // The server never hears of it: still off.
        Assert.Equal($"false||{Resource("tr-TR", "Orders.ActionPreference.SaveFailed")}", await PressAsync("post: 'unsent', get: false", "failed"));
        // Stored, but nothing can be read.
        Assert.Equal($"false||{Resource("tr-TR", "Settings.SaveUnknown")}", await PressAsync("post: 'lost', get: true", "unknown"));
        Assert.Null(host.ServerErrors);

        // Returns "the switch before|(nothing)|the error shown" once the save has ended.
        async Task<string> PressAsync(string fault, string step)
        {
            await SetFaultAsync(browser, fault, ct);
            var before = await browser.EvaluateAsync<bool>("document.getElementById('orderActionPreferenceSwitch').checked", ct);
            await ClickAsync(browser, "#orderActionPreferenceSwitch", ct);
            Assert.True(await browser.WaitForAsync(
                "(g => g.getAttribute('aria-busy') === 'false' && (!g.querySelector('[data-order-action-preference-status]').hidden || !g.querySelector('[data-order-action-preference-error]').hidden))(document.querySelector('[data-order-action-preference]'))",
                Wait, ct), $"{step}: the save did not end. {host.ServerErrors}");
            var error = await browser.EvaluateAsync<string>(
                "(e => e.hidden ? '' : e.querySelector('span').textContent)(document.querySelector('[data-order-action-preference-error]'))", ct);
            return $"{(before ? "true" : "false")}||{error}";
        }
    }

    /// <summary>
    /// Without internet nothing is sent and one plain message says so; the switch goes back, typed receipt texts stay, and
    /// the message goes when the connection is back.
    /// </summary>
    [Theory]
    [InlineData("/settings/orders")]
    [InlineData("/settings/receipt-printer")]
    public async Task WithoutInternet_NothingIsSent_AndThePageSaysSo(string path)
    {
        var ct = TestContext.Current.CancellationToken;
        const string Notice = "document.querySelector('[data-request-notice=\"offline\"]')";
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) => db.Set<TenantOperationalSettings>().Single().AutoApproveNewOrders = false);
        await using var browser = await OpenAsync(host, "tr-TR", 1440, 980, "light", ct, holdFirstRead: true, path: path, extraScript: FaultyNetwork);
        // Only once the page knows its settings; before that see AChangeThatIsNotSaved_WhileTheFirstReadIsHeld.
        Assert.True(await browser.WaitForAsync("window.__firstRead.arrived", Wait, ct), $"The page did not read its order settings. {host.ServerErrors}");
        await browser.EvaluateAsync<bool>("(() => { window.__firstRead.release(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync("window.__firstRead.applied", Wait, ct), "The page did not receive its order settings.");
        var receipts = path == "/settings/receipt-printer";
        if (receipts)
        {
            await WaitForReceiptSettingsAsync(browser, ct);
            await TypeFooterAsync(browser, "Typed without internet", ct);
        }

        await browser.SetOfflineAsync(true, ct);
        await ClickAsync(browser, receipts ? "#saveReceiptTemplateBtn" : "#autoApproveToggle", ct);
        Assert.True(await browser.WaitForAsync($"!!{Notice}", Wait, ct), "The page did not say that there is no internet.");
        Assert.Equal(Resource("tr-TR", "Requests.Offline"), await browser.EvaluateAsync<string>(Notice + ".textContent", ct));
        await SaveScreenshotAsync(browser, receipts ? "receipt-offline" : "offline", ct);
        Assert.Equal("[]", await browser.EvaluateAsync<string>("JSON.stringify(window.__sent)", ct));
        if (receipts)
            Assert.Equal("Typed without internet", (await ReceiptControlsAsync(browser, ct)).GetProperty("footer").GetString());
        else
            Assert.Equal("false|", await browser.EvaluateAsync<string>("(t => t.checked + '|' + t.closest('[data-settings-row]').querySelector('[data-settings-feedback]').textContent)(document.getElementById('autoApproveToggle'))", ct));

        await browser.SetOfflineAsync(false, ct);
        Assert.True(await browser.WaitForAsync($"!{Notice}", Wait, ct), "The message stayed after the connection came back.");
    }

    private static Task SetFaultAsync(HeadlessChromium browser, string fault, CancellationToken ct) =>
        browser.EvaluateAsync<bool>($"(() => {{ window.__fault = {{ {fault} }}; return true; }})()", ct);

    private static async Task WaitForAutoApproveRowAsync(HeadlessChromium browser, string state, CancellationToken ct) =>
        Assert.True(await browser.WaitForAsync(
            $"(row => row.querySelector('[data-settings-feedback]').dataset.state === '{state}' && !row.querySelector('[aria-busy]'))(document.querySelector('#autoApproveToggle').closest('[data-settings-row]'))",
            Wait, ct), $"The row did not report '{state}'.");

    private static async Task WaitForReceiptSettingsAsync(HeadlessChromium browser, CancellationToken ct) =>
        Assert.True(await browser.WaitForAsync(
            "!document.getElementById('saveReceiptTemplateBtn').disabled && !!document.querySelector('#receiptPreviewPanel > *') && !document.querySelector('.wasla-receipt-editor-layout').inert",
            Wait, ct), "The receipt settings did not load.");

    /// <summary>Waits for the save's toast; the browser's own error text must never be in one.</summary>
    private static async Task WaitForToastAsync(HeadlessChromium browser, string key, CancellationToken ct)
    {
        const string Toasts = "Array.from(document.querySelectorAll('.wasla-toast:not(.is-leaving) .wasla-toast__message')).map(t => t.textContent.trim())";
        var found = await browser.WaitForAsync($"{Toasts}.includes({JsonSerializer.Serialize(Resource("tr-TR", key))})", Wait, ct);
        Assert.True(found, $"The page did not say {key}, but: {await browser.EvaluateAsync<string>($"JSON.stringify({Toasts})", ct)}");
    }

    private static Task TypeFooterAsync(HeadlessChromium browser, string text, CancellationToken ct) =>
        browser.EvaluateAsync<bool>($$"""
            (() => {
              const footer = document.getElementById('receiptFooterText');
              footer.value = {{JsonSerializer.Serialize(text)}};
              footer.dispatchEvent(new Event('input', { bubbles: true }));
              return true;
            })()
            """, ct);

    private static Task<JsonElement> ReceiptControlsAsync(HeadlessChromium browser, CancellationToken ct) =>
        browser.EvaluateAsync<JsonElement>("""
            (() => ({
              phone: document.querySelector('[data-setting="showCustomerPhone"]').checked,
              discount: document.querySelector('[data-setting="showDiscount"]').checked,
              language: document.getElementById('receiptLanguageSelect').value,
              header: document.getElementById('receiptHeaderText').value,
              footer: document.getElementById('receiptFooterText').value
            }))()
            """, ct);

    /// <summary>Another person changes the settings after the page was opened.</summary>
    private static async Task ChangeElsewhereAsync(TenantVisualWebHost host, Action<TenantOperationalSettings> change, CancellationToken ct)
    {
        await using var db = await host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        change(await db.Set<TenantOperationalSettings>().SingleAsync(ct));
        await db.SaveChangesAsync(ct);
    }

    private static async Task<string?> SavedTemplateAsync(TenantVisualWebHost host, CancellationToken ct)
    {
        await using var db = await host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        return (await db.Set<TenantOperationalSettings>().AsNoTracking().SingleAsync(ct)).ReceiptTemplateSettingsJson;
    }

    [Theory]
    [InlineData("ar-SA", "dark", 390)]
    [InlineData("tr-TR", "dark", 1440)]
    [InlineData("ar-SA", "light", 1440)]
    public async Task EveryLanguageAndTheme_KeepsTheColumn_MirrorsRightToLeft_AndStacksOnPhones(string culture, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        // Every Orders restaurant has Store status, so the order intake row has its link (WAS-343): it mirrors like the
        // receipt link.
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
              const arrow = document.querySelector('[data-order-intake-row] .wasla-settings-link__arrow');
              const link = document.querySelector('[data-order-intake-store-status]');
              return {
                intakeText: document.querySelector('[data-order-intake-row] .wasla-settings-row__description').textContent,
                intakeLink: link ? link.textContent.trim() : null,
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
        Assert.Equal(Resource(culture, "Settings.OrderIntake.Description"), result.GetProperty("intakeText").GetString());
        Assert.Equal(Resource(culture, "Layout.PlatformManagement"), result.GetProperty("intakeLink").GetString());
        // The link reads as the row's text, not as the dark theme's orange link colour.
        Assert.Equal(result.GetProperty("text").GetString(), result.GetProperty("linkColor").GetString());
        // The night palette's card surface, or the light one.
        Assert.Equal(theme == "dark" ? "rgb(35, 32, 28)" : "rgb(255, 254, 250)", result.GetProperty("panel").GetString());

        // Every switch is named by its row's title.
        var names = (await browser.AccessibleNodesAsync("input[role=switch]", ct)).Select(n => n.Name).ToArray();
        Assert.Equal(
            new[] { Resource(culture, "Settings.AutoApproval.Title"), Resource(culture, "Orders.ActionPreference.Label") },
            names);

        await SaveScreenshotAsync(browser, $"{culture}-{theme}-{width}", ct);
        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// The preview is the receipt Print Bridge draws (WAS-332): the Wasla logo in the middle at the top, taken away by its
    /// switch (WAS-80), the order number larger than anything else, and the platform's name without a label under it
    /// (WAS-327), in Latin letters on an Arabic receipt too. The receipt's own typeface is loaded and nothing leaves the paper.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", "tr", 1440)]
    [InlineData("ar-SA", "ar", 1440)]
    [InlineData("ru-RU", "ru", 390)]
    public async Task TheReceiptPreview_LooksLikeTheReceiptPrintBridgeDraws(string culture, string language, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        await using var browser = await OpenAsync(host, culture, width, 980, "light", ct, path: "/settings/receipt-printer");
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#receiptPreviewPanel .wasla-receipt-preview-platform')", Wait, ct),
            $"The preview did not render its platform line. {host.ServerErrors}");
        await browser.EvaluateAsync<bool>($$"""
            (async () => {
              const select = document.getElementById('receiptLanguageSelect');
              select.value = {{JsonSerializer.Serialize(language)}};
              select.dispatchEvent(new Event('change', { bubbles: true }));
              await document.fonts.ready;
              await document.querySelector('.wasla-receipt-preview-logo').decode();
              return true;
            })()
            """, ct);

        const string Read = """
            (() => {
              const paper = document.querySelector('#receiptPreviewPanel .wasla-receipt-preview-paper');
              const box = paper.getBoundingClientRect();
              const logo = paper.querySelector('.wasla-receipt-preview-logo');
              const mark = logo && logo.getBoundingClientRect();
              const number = paper.querySelector('.wasla-receipt-preview-number > bdi');
              const platform = paper.querySelector('.wasla-receipt-preview-platform');
              const start = el => { const r = el.getBoundingClientRect(); return paper.dir === 'rtl' ? box.right - r.right : r.left - box.left; };
              const size = el => parseFloat(getComputedStyle(el).fontSize);
              return {
                rtl: paper.dir === 'rtl',
                logo: logo ? { offset: Math.abs((mark.left + mark.right) / 2 - (box.left + box.right) / 2), width: mark.width / box.width, first: mark.top < number.getBoundingClientRect().top, filter: getComputedStyle(logo).filter } : null,
                number: number.textContent,
                numberIsLargest: [...paper.querySelectorAll('*')].every(el => size(el) <= size(number)),
                platform: platform.textContent,
                platformLabels: platform.querySelectorAll('.wasla-receipt-preview-label').length,
                platformBelow: platform.getBoundingClientRect().top >= number.getBoundingClientRect().bottom - 1,
                startsTogether: Math.abs(start(platform) - start(platform.closest('.wasla-receipt-preview-line'))) < 1,
                typeface: [...document.fonts].filter(f => f.status === 'loaded' && f.family.includes('IBM Plex Sans')).length,
                total: paper.querySelector('.wasla-receipt-preview-line--total > span:last-child').textContent,
                liraInTypeface: [...document.fonts].some(f => f.status === 'loaded' && f.family.includes('IBM Plex Sans') && f.unicodeRange.includes('U+20BA')),
                inside: [...paper.querySelectorAll('*')].every(el => { const r = el.getBoundingClientRect(); return r.left >= box.left - 1 && r.right <= box.right + 1; })
              };
            })()
            """;
        var shown = await browser.EvaluateAsync<JsonElement>(Read, ct);

        Assert.Equal(language == "ar", shown.GetProperty("rtl").GetBoolean());
        var logo = shown.GetProperty("logo");
        Assert.True(logo.GetProperty("offset").GetDouble() < 1, $"The logo is {logo.GetProperty("offset").GetDouble()} px off the centre.");
        // 90 of the paper's 640 dots.
        Assert.InRange(logo.GetProperty("width").GetDouble(), 0.13, 0.15);
        Assert.True(logo.GetProperty("first").GetBoolean());
        Assert.Equal("brightness(0)", logo.GetProperty("filter").GetString());
        Assert.Equal("47", shown.GetProperty("number").GetString());
        Assert.True(shown.GetProperty("numberIsLargest").GetBoolean());
        Assert.Equal("Trendyol Go by Uber Eats", shown.GetProperty("platform").GetString());
        Assert.Equal(0, shown.GetProperty("platformLabels").GetInt32());
        Assert.True(shown.GetProperty("platformBelow").GetBoolean() && shown.GetProperty("startsTogether").GetBoolean());
        Assert.True(shown.GetProperty("typeface").GetInt32() > 0, "The receipt's typeface was not loaded.");
        Assert.Equal(ReceiptAmounts.InLira(language, 137), shown.GetProperty("total").GetString());
        Assert.True(shown.GetProperty("liraInTypeface").GetBoolean(), "The lira sign comes from another typeface.");
        Assert.True(shown.GetProperty("inside").GetBoolean(), "A line leaves the paper.");
        await browser.EvaluateAsync<bool>("(() => { document.getElementById('receiptPreviewPanel').scrollIntoView({ block: 'start', behavior: 'instant' }); return true; })()", ct);
        await SaveScreenshotAsync(browser, $"receipt-preview-{culture}-{width}", ct);

        await browser.EvaluateAsync<bool>("(() => { document.getElementById('tplShowWaslaLogo').click(); return true; })()", ct);
        Assert.Equal(JsonValueKind.Null, (await browser.EvaluateAsync<JsonElement>(Read, ct)).GetProperty("logo").ValueKind);
        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// The text size: a named choice whose sentences say that larger text uses more paper and that plain text does not
    /// change. The preview follows it at once, on both of its papers and without leaving them, the logo keeps its size,
    /// and what was saved is there when the page is opened again.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", "tr", 1440)]
    [InlineData("ar-SA", "ar", 1440)]
    [InlineData("ru-RU", "ru", 390)]
    public async Task TheReceiptsTextSize_IsChosenAndSaved_AndThePreviewFollows(string culture, string language, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        await using var browser = await OpenAsync(host, culture, width, 980, "light", ct, path: "/settings/receipt-printer");
        const string Rendered = "!!document.querySelector('#receiptPreviewPanel .wasla-receipt-preview-paper')";
        Assert.True(await browser.WaitForAsync(Rendered, Wait, ct), $"The preview did not render. {host.ServerErrors}");
        await ChooseAsync("receiptLanguageSelect", language);

        const string Read = """
            (() => {
              const papers = [...document.querySelectorAll('#receiptPreviewPanel .wasla-receipt-preview-paper, #receiptPreOrderPreview .wasla-receipt-preview-paper')];
              const content = papers[0].firstElementChild;
              const inside = paper => { const box = paper.getBoundingClientRect(); return [...paper.querySelectorAll('*')].every(el => { const r = el.getBoundingClientRect(); return r.left >= box.left - 1 && r.right <= box.right + 1; }); };
              return {
                size: document.getElementById('receiptTextSizeSelect').value,
                sizes: [...document.getElementById('receiptTextSizeSelect').options].map(o => o.textContent.trim()),
                letters: parseFloat(getComputedStyle(content).fontSize),
                time: parseFloat(getComputedStyle(papers[1].querySelector('.wasla-receipt-preview-frame-time')).fontSize),
                height: content.getBoundingClientRect().height,
                logo: papers[0].querySelector('.wasla-receipt-preview-logo').getBoundingClientRect().width,
                inside: papers.every(inside),
                pageFits: document.documentElement.scrollWidth <= document.documentElement.clientWidth,
                help: [...document.querySelectorAll('#receiptTextSizeHelp, #receiptTextSizePlainNote')].map(p => p.textContent.trim())
              };
            })()
            """;
        var normal = await browser.EvaluateAsync<JsonElement>(Read, ct);
        Assert.Equal("normal", normal.GetProperty("size").GetString());
        Assert.Equal(
            new[] { "ExtraSmall", "Small", "Normal", "Large", "ExtraLarge" }.Select(size => Resource(culture, "Settings.ReceiptTextSize." + size)),
            normal.GetProperty("sizes").EnumerateArray().Select(size => size.GetString()));
        Assert.Equal(
            new[] { Resource(culture, "Settings.ReceiptTextSize.Description"), Resource(culture, "Settings.ReceiptTextSize.PlainTextNote") },
            normal.GetProperty("help").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(
            Resource(culture, "Settings.ReceiptTextSize.Title"),
            Assert.Single(await browser.AccessibleNodesAsync("#receiptTextSizeSelect", ct)).Name);

        var before = 0.0;
        foreach (var size in ReceiptTextSizes.All)
        {
            await ChooseAsync("receiptTextSizeSelect", size);
            var shown = await browser.EvaluateAsync<JsonElement>(Read, ct);
            var factor = (double)ReceiptTextSizes.Percent(size, isNarrowPaper: false) / ReceiptTextSizes.Percent(ReceiptTextSizes.Normal, isNarrowPaper: false);
            Assert.Equal(Number(normal, "letters") * factor, Number(shown, "letters"), 1);
            Assert.Equal(Number(normal, "time") * factor, Number(shown, "time"), 1);
            Assert.Equal(Number(normal, "logo"), Number(shown, "logo"), 1);
            Assert.True(shown.GetProperty("inside").GetBoolean(), $"A line leaves the paper in {size}.");
            Assert.True(shown.GetProperty("pageFits").GetBoolean(), $"The page scrolls sideways in {size}.");
            Assert.True(Number(shown, "height") > before, $"{size} is not longer than the size before it.");
            before = Number(shown, "height");
        }

        await ChooseAsync("receiptTextSizeSelect", ReceiptTextSizes.ExtraSmall);
        await browser.EvaluateAsync<bool>("(() => { document.getElementById('receiptTextSizeSelect').closest('section').scrollIntoView({ block: 'start', behavior: 'instant' }); return true; })()", ct);
        await SaveScreenshotAsync(browser, $"receipt-text-{culture}-{width}", ct);

        await browser.EvaluateAsync<bool>("(() => { document.getElementById('saveReceiptTemplateBtn').click(); return true; })()", ct);
        Assert.True(await browser.WaitForAsync($"document.body.textContent.includes({JsonSerializer.Serialize(Resource(culture, "Settings.SavedSuccessfully"))})", Wait, ct), "Not saved.");
        await browser.NavigateAsync(new Uri(host.BaseAddress, "/settings/receipt-printer"), ct);
        Assert.True(await browser.WaitForAsync(Rendered, Wait, ct), "The preview did not render again.");
        var again = await browser.EvaluateAsync<JsonElement>(Read, ct);
        Assert.Equal("extraSmall", again.GetProperty("size").GetString());
        Assert.Null(host.ServerErrors);

        Task ChooseAsync(string id, string value) => browser.EvaluateAsync<bool>($$"""
            (() => {
              const select = document.getElementById({{JsonSerializer.Serialize(id)}});
              select.value = {{JsonSerializer.Serialize(value)}};
              select.dispatchEvent(new Event('change', { bubbles: true }));
              return true;
            })()
            """, ct);

        static double Number(JsonElement read, string name) => read.GetProperty(name).GetDouble();
    }

    /// <summary>
    /// Beside the editor, the preview stays in the window while the editor scrolls, and its last line can be reached where
    /// the window is lower than the preview. It ends with the editor, above the next section. On a phone it is a part of
    /// the page under the editor, as tall as it is.
    /// </summary>
    [Theory]
    [InlineData("en-US", 1366, 768)]
    [InlineData("ar-SA", 1920, 1000)]
    [InlineData("ru-RU", 390, 844)]
    public async Task TheReceiptPreview_StaysBesideTheEditor_WhileThePageScrolls_AndEndsWithIt(string culture, int width, int height)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        await using var browser = await OpenAsync(host, culture, width, height, "dark", ct, path: "/settings/receipt-printer");
        Assert.True(await browser.WaitForAsync(
            "!!document.querySelector('#receiptPreOrderPreview .wasla-receipt-preview-paper') && !document.querySelector('.wasla-receipt-editor-layout').inert", Wait, ct),
            $"The preview did not render. {host.ServerErrors}");

        var shown = await browser.EvaluateAsync<JsonElement>("""
            (async () => {
              // Every group of the editor open, so that the editor is much taller than the preview.
              document.querySelectorAll('.wasla-receipt-editor-card .accordion-collapse').forEach(group => group.classList.add('show'));
              const row = document.querySelector('.wasla-receipt-editor-layout');
              const editor = row.querySelector('.wasla-receipt-editor-card');
              const card = row.querySelector('.wasla-receipt-preview-card');
              const box = el => el.getBoundingClientRect();
              const scrollTo = async top => {
                window.scrollTo({ top, behavior: 'instant' });
                await new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)));
              };
              const read = () => ({ top: box(card).top, bottom: box(card).bottom, editorTop: box(editor).top, editorBottom: box(editor).bottom, next: box(row.nextElementSibling).top });

              await scrollTo(window.scrollY + box(row).top + 500);
              const middle = read();
              const besideEnd = document.documentElement.dir === 'rtl' ? box(card).right <= box(editor).left : box(card).left >= box(editor).right;
              const hidden = card.scrollHeight - card.clientHeight;
              card.scrollTop = card.scrollHeight;
              const lastPaperBottom = box(document.querySelector('#receiptPreOrderPreview .wasla-receipt-preview-paper')).bottom;
              card.scrollTop = 0;
              await scrollTo(window.scrollY + box(row).bottom - window.innerHeight / 2);
              return { window: window.innerHeight, middle, besideEnd, hidden, lastPaperBottom, end: read(), pageFits: document.documentElement.scrollWidth <= document.documentElement.clientWidth };
            })()
            """, ct);

        var middle = shown.GetProperty("middle");
        var end = shown.GetProperty("end");
        Assert.True(Number(middle, "editorTop") < 0, shown.GetRawText());
        Assert.True(shown.GetProperty("pageFits").GetBoolean(), "The page scrolls sideways.");
        if (width < 992)
        {
            Assert.True(Number(middle, "top") >= Number(middle, "editorBottom"), shown.GetRawText());
            Assert.Equal(0, Number(shown, "hidden"));
        }
        else
        {
            Assert.True(shown.GetProperty("besideEnd").GetBoolean(), shown.GetRawText());
            Assert.True(Number(middle, "top") >= 0 && Number(middle, "bottom") <= Number(shown, "window"), shown.GetRawText());
            Assert.True(Number(shown, "lastPaperBottom") <= Number(middle, "bottom"), shown.GetRawText());
            Assert.Equal(Number(end, "editorBottom"), Number(end, "bottom"), tolerance: 1.0);
        }

        Assert.True(Number(end, "bottom") <= Number(end, "next"), shown.GetRawText());
        await SaveScreenshotAsync(browser, $"receipt-preview-scrolled-{culture}-{width}", ct);
        Assert.Null(host.ServerErrors);

        static double Number(JsonElement read, string name) => read.GetProperty(name).GetDouble();
    }

    /// <summary>
    /// The preview shows the order note above the products, the address directions under the address and the call code under
    /// the number to call, as Print Bridge prints them, and the page's own switches hide them: the phone switch the call code,
    /// the address switch the directions, the notes switch the order note with the products' notes.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", "tr", "Kod", "arama kodunu", "Sipariş notu:", "Sipariş ve ürün notları")]
    [InlineData("en-US", "en", "Code", "call code", "Order note:", "Order and product notes")]
    [InlineData("ar-SA", "ar", "الرمز", "رمز الاتصال", "ملاحظة الطلب:", "ملاحظات الطلب والمنتج")]
    [InlineData("ru-RU", "ru", "Код", "код для звонка", "Примечание к заказу:", "Примечания к заказу и продукту")]
    public async Task TheReceiptPreview_ShowsTheCallCodeTheDirectionsAndTheOrderNote_UnderTheirSwitches(
        string culture, string language, string codeLabel, string phoneHint, string noteLabel, string switchLabel)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        await using var browser = await OpenAsync(host, culture, 1440, 980, "light", ct, path: "/settings/receipt-printer");
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#receiptPreviewPanel .wasla-receipt-preview-paper')", Wait, ct),
            $"The preview did not render. {host.ServerErrors}");
        await browser.EvaluateAsync<bool>($$"""
            (() => {
              const select = document.getElementById('receiptLanguageSelect');
              select.value = {{JsonSerializer.Serialize(language)}};
              select.dispatchEvent(new Event('change', { bubbles: true }));
              return true;
            })()
            """, ct);

        const string Read = """
            (() => {
              const sample = window.waslaReceiptTemplateOptions.sample;
              const paper = document.querySelector('#receiptPreviewPanel .wasla-receipt-preview-paper');
              const text = paper.textContent;
              const edge = paper.getBoundingClientRect();
              const noteLabel = paper.querySelector('.wasla-receipt-preview-order-note')?.previousElementSibling;
              return {
                phone: text.indexOf(sample.customerPhone),
                code: text.indexOf(sample.customerCallCode),
                phoneHint: document.getElementById('tplShowCustomerPhone').closest('li').querySelector('.wasla-receipt-field-row__hint').textContent,
                address: text.indexOf(sample.address),
                labels: [...paper.querySelectorAll('.wasla-receipt-preview-label')].map(l => l.textContent),
                directions: text.indexOf(sample.addressDirections),
                noteLabel: noteLabel ? noteLabel.textContent : '',
                note: text.indexOf(sample.orderNote),
                item: text.indexOf(sample.itemName),
                itemNote: text.indexOf(sample.itemNote),
                inside: [...paper.querySelectorAll('*')].every(el => { const r = el.getBoundingClientRect(); return r.left >= edge.left - 1 && r.right <= edge.right + 1; }),
                switchLabel: document.getElementById('tplShowProductNotes').closest('li').querySelector('.wasla-receipt-field-row__label').textContent
              };
            })()
            """;

        var shown = await browser.EvaluateAsync<JsonElement>(Read, ct);
        var labels = shown.GetProperty("labels").EnumerateArray().Select(l => l.GetString()).ToArray();
        Assert.Contains(codeLabel, labels);
        Assert.Contains(phoneHint, shown.GetProperty("phoneHint").GetString(), StringComparison.Ordinal);
        Assert.Equal(noteLabel, shown.GetProperty("noteLabel").GetString());
        Assert.Equal(switchLabel, shown.GetProperty("switchLabel").GetString());
        Assert.True(shown.GetProperty("inside").GetBoolean(), "A line leaves the paper.");
        int[] order = [.. new[] { "note", "item", "itemNote", "address", "directions", "phone", "code" }.Select(name => shown.GetProperty(name).GetInt32())];
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.Order(), order);
        await SaveScreenshotAsync(browser, $"receipt-preview-customer-texts-{culture}", ct);

        await ToggleAsync("tplShowCustomerPhone");
        var noPhone = await browser.EvaluateAsync<JsonElement>(Read, ct);
        Assert.Equal((-1, -1), (noPhone.GetProperty("phone").GetInt32(), noPhone.GetProperty("code").GetInt32()));
        Assert.True(noPhone.GetProperty("directions").GetInt32() >= 0);

        await ToggleAsync("tplShowDeliveryAddress");
        var noAddress = await browser.EvaluateAsync<JsonElement>(Read, ct);
        Assert.Equal((-1, -1), (noAddress.GetProperty("address").GetInt32(), noAddress.GetProperty("directions").GetInt32()));
        Assert.True(noAddress.GetProperty("note").GetInt32() >= 0);

        await ToggleAsync("tplShowProductNotes");
        var noNotes = await browser.EvaluateAsync<JsonElement>(Read, ct);
        Assert.Equal((-1, -1), (noNotes.GetProperty("note").GetInt32(), noNotes.GetProperty("itemNote").GetInt32()));
        Assert.Null(host.ServerErrors);

        Task ToggleAsync(string id) =>
            browser.EvaluateAsync<bool>($"(() => {{ document.getElementById('{id}').click(); return true; }})()", ct);
    }

    /// <summary>
    /// The preview shows the discount and the VAT rows above the total and the door code under the address, under the discount,
    /// the subtotal and the address switch. The pre-order frame has a paper of its own below, in the receipt's language, and stays with every switch off.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", "tr", "Kapı kodu / zil", "KDV", "ÖN SİPARİŞ", "Beklenen teslimat", "kapı kodunu", "KDV satırını")]
    [InlineData("en-US", "en", "Door code / bell", "VAT", "PRE-ORDER", "Expected delivery", "door code", "VAT line")]
    [InlineData("ar-SA", "ar", "رمز الباب / الجرس", "ضريبة القيمة المضافة", "طلب مسبق", "التسليم المتوقع", "رمز الباب", "سطر ضريبة")]
    [InlineData("ru-RU", "ru", "Домофон / звонок", "НДС", "ПРЕДЗАКАЗ", "Ожидаемая доставка", "код домофона", "строку НДС")]
    public async Task TheReceiptPreview_ShowsTheDoorCodeAndTheVatUnderTheirSwitches_AndThePreOrderBlockAlways(
        string culture, string language, string doorCodeLabel, string vatLabel, string preOrder, string whatHappens, string addressHint, string subtotalHint)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        await using var browser = await OpenAsync(host, culture, 1440, 980, "light", ct, path: "/settings/receipt-printer");
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#receiptPreviewPanel .wasla-receipt-preview-paper')", Wait, ct),
            $"The preview did not render. {host.ServerErrors}");
        await browser.EvaluateAsync<bool>($$"""
            (() => {
              const select = document.getElementById('receiptLanguageSelect');
              select.value = {{JsonSerializer.Serialize(language)}};
              select.dispatchEvent(new Event('change', { bubbles: true }));
              return true;
            })()
            """, ct);

        const string Read = """
            (() => {
              const sample = window.waslaReceiptTemplateOptions.sample;
              const paper = document.querySelector('#receiptPreviewPanel .wasla-receipt-preview-paper');
              const text = paper.textContent;
              const amounts = sample.amounts[paper.lang];
              const block = document.getElementById('receiptPreOrderPreview');
              const box = block.getBoundingClientRect();
              const hint = id => document.getElementById(id).closest('li').querySelector('.wasla-receipt-field-row__hint').textContent;
              return {
                labels: [...paper.querySelectorAll('.wasla-receipt-preview-label')].map(l => l.textContent),
                address: text.indexOf(sample.address),
                doorCode: text.indexOf(sample.customerDoorCode),
                directions: text.indexOf(sample.addressDirections),
                discount: text.indexOf(amounts.discount),
                discountSwitch: document.getElementById('tplShowDiscount').checked,
                vat: text.indexOf(amounts.vat),
                total: text.indexOf(amounts.total),
                addressHint: hint('tplShowDeliveryAddress'),
                subtotalHint: hint('tplShowSubtotal'),
                block: block.textContent,
                blockHint: document.getElementById(block.getAttribute('aria-labelledby')).textContent.trim(),
                blockFits: box.height > 0 && block.scrollWidth <= block.clientWidth && block.scrollHeight <= block.clientHeight
              };
            })()
            """;

        var shown = await browser.EvaluateAsync<JsonElement>(Read, ct);
        var labels = shown.GetProperty("labels").EnumerateArray().Select(l => l.GetString()).ToArray();
        Assert.Contains(doorCodeLabel, labels);
        Assert.Contains(vatLabel, labels);
        Assert.Contains(ReceiptLabelLocalizer.GetLabel(language, ReceiptLabelLocalizer.Discount), labels);
        Assert.True(shown.GetProperty("discountSwitch").GetBoolean(), "The discount line is not on by itself.");
        int[] order = [.. new[] { "discount", "vat", "total", "address", "directions", "doorCode" }.Select(name => shown.GetProperty(name).GetInt32())];
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.Order(), order);
        Assert.Contains(addressHint, shown.GetProperty("addressHint").GetString(), StringComparison.Ordinal);
        Assert.Contains(subtotalHint, shown.GetProperty("subtotalHint").GetString(), StringComparison.Ordinal);
        var block = shown.GetProperty("block").GetString()!;
        Assert.Equal($"{preOrder}20:30{whatHappens}", block);
        Assert.NotEmpty(shown.GetProperty("blockHint").GetString()!);
        Assert.True(shown.GetProperty("blockFits").GetBoolean(), "The pre-order block is cut or scrolls.");
        await browser.EvaluateAsync<bool>("(() => { document.getElementById('receiptPreOrderPreview').scrollIntoView({ block: 'end', behavior: 'instant' }); return true; })()", ct);
        await SaveScreenshotAsync(browser, $"receipt-preview-pre-order-{culture}", ct);

        await browser.EvaluateAsync<bool>("""
            (() => {
              document.querySelectorAll('.wasla-receipt-template-toggle').forEach(toggle => { if (toggle.checked) toggle.click(); });
              return true;
            })()
            """, ct);
        var off = await browser.EvaluateAsync<JsonElement>(Read, ct);
        Assert.Equal((-1, -1, -1), (off.GetProperty("doorCode").GetInt32(), off.GetProperty("discount").GetInt32(), off.GetProperty("vat").GetInt32()));
        Assert.True(off.GetProperty("total").GetInt32() >= 0);
        Assert.Equal(block, off.GetProperty("block").GetString());
        Assert.Null(host.ServerErrors);
    }

    private static async Task<HeadlessChromium> OpenAsync(
        TenantVisualWebHost host, string culture, int width, int height, string theme, CancellationToken ct, string? signInAs = null,
        bool holdFirstRead = false, string path = "/settings/orders", string? extraScript = null)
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
            if (extraScript is not null)
                await started.AddScriptBeforePageScriptsAsync(extraScript, ct);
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

    private static async Task<OrderNumberingMode> SavedNumberingAsync(TenantVisualWebHost host, CancellationToken ct)
    {
        await using var db = await host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        return (await db.Set<TenantOperationalSettings>().AsNoTracking().SingleAsync(ct)).OrderNumbering;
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
