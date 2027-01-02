using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-344 in a real headless Chromium browser against <see cref="TenantVisualWebHost"/> in Real mode, whose restaurant has
/// an active Yemeksepeti setup. The Live Screen badge follows the evidence that Yemeksepeti's orders arrive: Wasla's check
/// of its own webhook address and the orders it took. Nothing is requested: the test records the checks itself. Skips only
/// when no Chromium browser is installed or Bootstrap cannot be loaded from its CDN.
/// </summary>
[Trait("Category", "Browser")]
public sealed class LiveScreenYemeksepetiBadgeBrowserTests
{
    private const string State = """
        (() => {
          const box = (el) => { const r = el.getBoundingClientRect(); return { left: r.left, right: r.right, top: r.top, bottom: r.bottom, width: r.width, height: r.height }; };
          const badge = document.getElementById('ordersLiveDisplaySyncStatus');
          const words = badge.querySelector('[data-sync-status-text]');
          const name = document.querySelector('.wasla-live-display-header__title');
          const lastSync = document.getElementById('ordersLiveDisplayLastSyncItem');
          const range = document.createRange();
          range.selectNodeContents(words);
          return {
            state: badge.getAttribute('data-sync-state'),
            text: words.textContent,
            role: badge.getAttribute('role'),
            lines: new Set([...range.getClientRects()].filter(r => r.width > 0).map(r => Math.round(r.top))).size,
            badge: box(badge),
            name: box(name),
            nameCut: name.scrollWidth > name.clientWidth,
            lastSyncShown: !lastSync.hidden,
            viewport: document.documentElement.clientWidth,
            dir: document.documentElement.getAttribute('dir'),
            theme: document.documentElement.getAttribute('data-bs-theme'),
            overflow: document.documentElement.scrollWidth > document.documentElement.clientWidth
          };
        })()
        """;

    /// <summary>
    /// The four situations in one open page, with the badge's words recorded as they change: each change is written once,
    /// so the polite status region announces it once, and polls without a change write nothing.
    /// </summary>
    [Fact]
    public async Task TheBadge_FollowsTheFourSituations_AndIsWrittenOnlyWhenItsWordsChange()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(withTrendyolGo: false, ct);
        var check = host.Services.GetRequiredService<YemeksepetiWebhookCheckState>();
        check.Record(answered: true, DateTime.UtcNow);
        await using var browser = await OpenAsync(host, "tr-TR", 1280, dark: false, ct);

        // All fine: live, with the time of the last order.
        var lastOrder = await LastOrderAsync(host, ct);
        var live = await WaitForTextAsync(browser, host, Expected("tr-TR", "Orders.LiveDisplay.LiveStatusWithLastOrder", TurkishTime(lastOrder)), ct);
        Assert.Equal("live", live.GetProperty("state").GetString());
        Assert.Equal("status", live.GetProperty("role").GetString());
        Assert.False(live.GetProperty("lastSyncShown").GetBoolean(), "Wasla fetches nothing for this restaurant, so there is no last sync to show");
        await SaveScreenshotAsync(browser, "1-canli", ct);
        await browser.EvaluateAsync<bool>("""
            (() => {
              window.badgeTexts = [];
              const words = document.querySelector('#ordersLiveDisplaySyncStatus [data-sync-status-text]');
              new MutationObserver(() => window.badgeTexts.push(words.textContent)).observe(words, { childList: true, characterData: true, subtree: true });
              return true;
            })()
            """, ct);

        // One failed check, and polls: nothing changes.
        check.Record(answered: false, DateTime.UtcNow);
        await RefreshAsync(browser, ct);
        await RefreshAsync(browser, ct);
        Assert.Equal(live.GetProperty("text").GetString(), (await browser.EvaluateAsync<JsonElement>(State, ct)).GetProperty("text").GetString());

        // Wasla's address does not answer: an issue.
        var issueText = Expected("tr-TR", "Orders.LiveDisplay.SyncStatus.IssueWithPlatforms", Resource("tr-TR", "Orders.PlatformYemeksepeti"));
        check.Record(answered: false, DateTime.UtcNow);
        await RefreshAsync(browser, ct);
        var issue = await WaitForTextAsync(browser, host, issueText, ct);
        Assert.Equal("issue", issue.GetProperty("state").GetString());
        await SaveScreenshotAsync(browser, "3-adres-calismiyor", ct);

        // It answers again, and the last order was hours ago: live, not an issue. The orders move while the badge shows the
        // issue, which names no time: the page also polls by itself, and would write the earlier time in between.
        await MoveOrdersBackAsync(host, TimeSpan.FromHours(3), ct);
        check.Record(answered: true, DateTime.UtcNow);
        await RefreshAsync(browser, ct);
        var quietText = Expected("tr-TR", "Orders.LiveDisplay.LiveStatusWithLastOrder", TurkishTime(await LastOrderAsync(host, ct)));
        var quiet = await WaitForTextAsync(browser, host, quietText, ct);
        Assert.Equal("live", quiet.GetProperty("state").GetString());
        await SaveScreenshotAsync(browser, "2-sakin-saat", ct);

        // An order that arrived could not be stored: an issue until the next one is.
        await SetOrderFailureAsync(host, DateTime.UtcNow, ct);
        await RefreshAsync(browser, ct);
        Assert.Equal("issue", (await WaitForTextAsync(browser, host, issueText, ct)).GetProperty("state").GetString());
        await SaveScreenshotAsync(browser, "4-siparis-kaydedilemedi", ct);
        await SetOrderFailureAsync(host, null, ct);
        await RefreshAsync(browser, ct);
        await WaitForTextAsync(browser, host, quietText, ct);

        Assert.Equal([issueText, quietText, issueText, quietText], await browser.EvaluateAsync<string[]>("window.badgeTexts", ct));
        Assert.Null(host.ServerErrors);
    }

    /// <summary>The longer words stay on one line inside the header, beside the restaurant's name, in every language.</summary>
    [Theory]
    [InlineData("tr-TR", 390, false)]
    [InlineData("tr-TR", 390, true)]
    [InlineData("ru-RU", 390, false)]
    [InlineData("ar-SA", 390, false)]
    [InlineData("tr-TR", 768, false)]
    [InlineData("tr-TR", 1024, false)]
    [InlineData("ru-RU", 1024, true)]
    [InlineData("ar-SA", 1280, true)]
    [InlineData("en-US", 1280, false)]
    public async Task TheLastOrdersTime_FitsTheHeader(string culture, int width, bool dark)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(withTrendyolGo: true, ct);
        var check = host.Services.GetRequiredService<YemeksepetiWebhookCheckState>();
        check.Record(answered: true, DateTime.UtcNow);
        await using var browser = await OpenAsync(host, culture, width, dark, ct);
        var name = $"{culture}-{width}{(dark ? "-koyu" : "")}";

        // Today's order: the time alone. Two days ago, the longest words: the date too.
        foreach (var (age, label) in new[] { (TimeSpan.Zero, "canli"), (TimeSpan.FromDays(2), "canli-eski-tarih") })
        {
            await MoveOrdersBackAsync(host, age, ct);
            await RefreshAsync(browser, ct);
            var time = await browser.EvaluateAsync<string>(
                $"WaslaPlatformSyncStatus.formatSyncTime('{(await LastOrderAsync(host, ct)).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)}', new Date().toISOString(), '{culture}', 'Europe/Istanbul')", ct);
            var live = await WaitForTextAsync(browser, host, Expected(culture, "Orders.LiveDisplay.LiveStatusWithLastOrder", time), ct);
            await SaveScreenshotAsync(browser, $"{name}-{label}", ct);
            AssertFits(live, culture, width, dark);
            Assert.True(live.GetProperty("lastSyncShown").GetBoolean(), "Trendyol GO's last sync is still shown");
        }

        await SetOrderFailureAsync(host, DateTime.UtcNow, ct);
        await RefreshAsync(browser, ct);
        var issue = await WaitForTextAsync(browser, host,
            Expected(culture, "Orders.LiveDisplay.SyncStatus.IssueWithPlatforms", Resource(culture, "Orders.PlatformYemeksepeti")), ct);
        await SaveScreenshotAsync(browser, $"{name}-sorun", ct);
        AssertFits(issue, culture, width, dark);
        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// The header shows two times that change while people work, and their digits can differ in width (Arabic). It has one
    /// height at every time of the day, so the orders under it do not jump.
    /// </summary>
    [Theory]
    [InlineData("ar-SA", 360)]
    [InlineData("ar-SA", 390)]
    [InlineData("ar-SA", 412)]
    [InlineData("tr-TR", 390)]
    [InlineData("en-US", 390)]
    [InlineData("ru-RU", 390)]
    public async Task TheHeader_IsAsHighAtEveryTimeOfTheDay(string culture, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(withTrendyolGo: true, ct);
        await using var browser = await OpenAsync(host, culture, width, dark: false, ct);
        Assert.True(await browser.WaitForAsync("!!document.getElementById('ordersLiveDisplayLastSync')?.textContent && !document.querySelector('.wasla-live-display-last-sync[hidden]')", TimeSpan.FromSeconds(15), ct), "The last sync is not shown.");

        // The page's own formats, at fixed times: every second of a minute in every hour.
        var heights = await browser.EvaluateAsync<string[]>($$"""
            (() => {
              const updated = document.getElementById('ordersLiveDisplayLastUpdated'), sync = document.getElementById('ordersLiveDisplayLastSync');
              const header = document.querySelector('.wasla-live-display-header'), seen = new Map();
              for (let hour = 0; hour < 24; hour++)
                for (let second = 0; second < 60; second++) {
                  const at = new Date(2026, 11, 28, hour, 44, second);
                  updated.textContent = at.toLocaleTimeString('{{culture}}-u-nu-latn');
                  sync.textContent = new Intl.DateTimeFormat('{{culture}}-u-nu-latn', { hour: '2-digit', minute: '2-digit' }).format(at);
                  const height = Math.round(header.getBoundingClientRect().height);
                  if (!seen.has(height)) seen.set(height, `${height} px at ${updated.textContent}`);
                }
              return [...seen.values()];
            })()
            """, ct);
        Assert.True(heights.Length == 1, $"{culture} {width}px: the header changes its height with the time: {string.Join(", ", heights)}");
        Assert.Null(host.ServerErrors);
    }

    private static void AssertFits(JsonElement state, string culture, int width, bool dark)
    {
        var scenario = $"{culture} {width}px: {state}";
        Assert.Equal(culture == "ar-SA" ? "rtl" : "ltr", state.GetProperty("dir").GetString());
        Assert.Equal(dark ? "dark" : "light", state.GetProperty("theme").GetString());
        Assert.False(state.GetProperty("overflow").GetBoolean(), $"the page overflows horizontally; {scenario}");
        Assert.True(state.GetProperty("lines").GetInt32() == 1, $"the badge's words wrap; {scenario}");
        var badge = state.GetProperty("badge");
        Assert.True(badge.GetProperty("left").GetDouble() >= 0 && badge.GetProperty("right").GetDouble() <= state.GetProperty("viewport").GetDouble(),
            $"the badge is cut; {scenario}");
        // The header cuts a long name with an ellipsis rather than move the badge (Russian with a date at 1,024 px); the
        // name must stay readable.
        Assert.True(!state.GetProperty("nameCut").GetBoolean() || state.GetProperty("name").GetProperty("width").GetDouble() >= 120,
            $"the restaurant's name is cut too short; {scenario}");
    }

    private static async Task<TenantVisualWebHost> StartAsync(bool withTrendyolGo, CancellationToken ct)
    {
        var host = await TenantVisualWebHost.StartAsync(
            configuration: new Dictionary<string, string?> { ["Platforms:ProviderMode"] = "Real" },
            seed: (db, now) =>
            {
                // Receipts are another warning in the same header (LiveScreenPrintStatusBrowserTests).
                db.PrintJobs.RemoveRange(db.PrintJobs);
                var trendyolGo = db.PlatformConnections.Single(c => c.Platform == FoodPlatform.TrendyolYemek);
                if (withTrendyolGo)
                {
                    trendyolGo.LastSuccessfulSync = now;
                    trendyolGo.LastSyncAttempt = now;
                    trendyolGo.ConsecutiveFailures = 0;
                    trendyolGo.CircuitOpenUntil = null;
                    return;
                }

                db.Orders.RemoveRange(db.Orders.Where(o => o.Platform == FoodPlatform.TrendyolYemek));
                db.PlatformConnections.Remove(trendyolGo);
            });
        try
        {
            await using var scope = host.Services.CreateAsyncScope();
            var central = scope.ServiceProvider.GetRequiredService<CentralDbContext>();
            await using var tenant = await TenantDbAsync(host, ct);
            var now = DateTime.UtcNow;
            central.YemeksepetiRestaurantLinks.Add(new YemeksepetiRestaurantLink
            {
                Id = Guid.NewGuid(),
                TenantId = TenantVisualWebHost.TenantId,
                RemoteId = (await tenant.PlatformConnections.SingleAsync(c => c.Platform == FoodPlatform.Yemeksepeti, ct)).StoreId,
                RestaurantReference = "https://www.yemeksepeti.com/restaurant/test/visual-test",
                Status = YemeksepetiLinkStatus.Connected,
                RequestedAtUtc = now.AddDays(-20),
                UpdatedAtUtc = now.AddDays(-19)
            });
            await central.SaveChangesAsync(ct);
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    private static async Task<HeadlessChromium> OpenAsync(TenantVisualWebHost host, string culture, int width, bool dark, CancellationToken ct)
    {
        var candidate = await host.BrowserAsync(culture, width, width < 992 ? 780 : 720, mobile: width < 992, ct);
        if (candidate is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser Live Screen checks.");
        return await candidate.SetUpAsync(async started =>
        {
            // The panel opens light whatever the device prefers; dark is the user's own stored choice.
            await started.NavigateAsync(new Uri(host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.setItem('Wasla.tenant.theme', '{(dark ? "dark" : "light")}'); return true; }})()", ct);
            await LoadAsync(started, new Uri(host.BaseAddress, "/orders/live-display"), ct);
        });
    }

    private static async Task LoadAsync(HeadlessChromium browser, Uri url, CancellationToken ct)
    {
        // The layout loads Bootstrap from its CDN; one retry absorbs a slow CDN response.
        try
        {
            await browser.NavigateAsync(url, ct);
        }
        catch (TimeoutException)
        {
            await browser.NavigateAsync(url, ct);
        }

        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", TimeSpan.FromSeconds(15), ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
    }

    private static Task<bool> RefreshAsync(HeadlessChromium browser, CancellationToken ct) =>
        browser.EvaluateAsync<bool>("WaslaOrders.liveStore.requestRefresh().then(() => true)", ct);

    private static async Task<JsonElement> WaitForTextAsync(HeadlessChromium browser, TenantVisualWebHost host, string text, CancellationToken ct)
    {
        var shown = await browser.WaitForAsync(
            $"document.querySelector('#ordersLiveDisplaySyncStatus [data-sync-status-text]')?.textContent === {JsonSerializer.Serialize(text)}",
            TimeSpan.FromSeconds(15), ct);
        var state = await browser.EvaluateAsync<JsonElement>(State, ct);
        Assert.True(shown, $"The badge did not say \"{text}\" but \"{state.GetProperty("text").GetString()}\". {host.ServerErrors}");
        return state;
    }

    private static Task<TenantDbContext> TenantDbAsync(TenantVisualWebHost host, CancellationToken ct) =>
        host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);

    private static async Task<DateTime> LastOrderAsync(TenantVisualWebHost host, CancellationToken ct)
    {
        await using var db = await TenantDbAsync(host, ct);
        return DateTime.SpecifyKind(await db.Orders.MaxAsync(o => o.OrderedAt, ct), DateTimeKind.Utc);
    }

    private static async Task MoveOrdersBackAsync(TenantVisualWebHost host, TimeSpan by, CancellationToken ct)
    {
        await using var db = await TenantDbAsync(host, ct);
        foreach (var order in await db.Orders.ToListAsync(ct))
        {
            order.CreatedAtPlatform -= by;
            order.ReceivedAt -= by;
        }

        await db.SaveChangesAsync(ct);
    }

    private static async Task SetOrderFailureAsync(TenantVisualWebHost host, DateTime? at, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<CentralDbContext>().YemeksepetiRestaurantLinks
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.LastOrderFailureAtUtc, at), ct);
    }

    /// <summary>
    /// The restaurant's local time as the Turkish screen shows it: the time of day today, with the short date before that,
    /// whose day has no leading zero ("1.01.2027 23:10"). A run soon after Türkiye midnight sees yesterday's date.
    /// </summary>
    private static string TurkishTime(DateTime utc)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul");
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, zone);
        var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone).Date;
        return local.ToString(local.Date == today ? "HH:mm" : "d.MM.yyyy HH:mm", CultureInfo.InvariantCulture);
    }

    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"live-screen-yemeksepeti-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }

    private static string Expected(string culture, string key, string value) =>
        Resource(culture, key).Replace("{0}", value, StringComparison.Ordinal);

    private static string Resource(string culture, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .Where(element => element.Attribute("name")?.Value == key)
            .Select(element => element.Element("value")?.Value)
            .SingleOrDefault() ?? $"[missing {key} in {culture}]";
}
