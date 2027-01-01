using System.Text.Json;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-340 in a real headless Chromium browser against <see cref="TenantVisualWebHost"/>, whose Kitchen printer device
/// was seen 20 seconds ago. Its tenant has a failed receipt (YS-10944, Preparing); this test adds a receipt that has waited
/// five minutes for Print Bridge (YS-48190, Ready) and one taken for printing four minutes ago and never reported
/// (YS-48211, New). The Live Screen header must say so in the page's language, beside the connection state, readable right
/// to left; the three orders' cards must carry their marker and the others none; the Owner's warning links to the Print
/// Bridge devices and Kitchen's does not; and the warning and markers must go once the receipts print. Skips only when no
/// Chromium browser is installed or Bootstrap cannot be loaded from its CDN.
/// </summary>
[Trait("Category", "Browser")]
public sealed class LiveScreenPrintStatusBrowserTests
{
    private const string State = """
        (() => {
          const region = document.getElementById('ordersLiveDisplayPrintStatus');
          const chip = region ? region.querySelector('[data-print-status-chip]') : null;
          const rect = chip ? chip.getBoundingClientRect() : null;
          const marker = (code) => {
            const card = [...document.querySelectorAll('#ordersLiveScreenHost [data-order-id]')]
              .find(c => (c.textContent || '').includes(code));
            const badge = card ? card.querySelector('[data-receipt-badge]') : null;
            if (!card) return { card: false };
            if (!badge) return { card: true, problem: null };
            const text = badge.querySelector('.wasla-receipt-badge__text');
            return {
              card: true,
              problem: badge.getAttribute('data-receipt-badge'),
              text: text ? text.textContent : null,
              title: badge.getAttribute('title'),
              visible: badge.getBoundingClientRect().width > 0
            };
          };
          return {
            state: region ? region.getAttribute('data-print-state') : null,
            role: region ? region.getAttribute('role') : null,
            text: chip ? chip.textContent.replace(/\s+/g, ' ').trim() : null,
            visible: !!chip && !chip.hidden && !!rect && rect.width > 0 && rect.height > 0,
            tag: chip ? chip.tagName : null,
            href: chip ? chip.getAttribute('href') : null,
            iconHidden: chip ? [...chip.querySelectorAll('i')].every(i => i.getAttribute('aria-hidden') === 'true') : null,
            besideSync: !!region && !!region.previousElementSibling && region.previousElementSibling.id === 'ordersLiveDisplaySyncStatus',
            failed: marker('YS-10944'),
            stuck: marker('YS-48211'),
            waiting: marker('YS-48190'),
            clean: marker('TY-77310'),
            dir: document.documentElement.getAttribute('dir'),
            overflow: document.documentElement.scrollWidth > document.documentElement.clientWidth,
            // "1" as the page writes counts in its culture (Arabic-Indic digits in ar-SA).
            one: new Intl.NumberFormat(WaslaOrders.opts.displayCulture || document.documentElement.lang || 'tr-TR').format(1)
          };
        })()
        """;

    [Theory]
    [InlineData("en-US", "ltr", 1280)]
    [InlineData("tr-TR", "ltr", 1280)]
    [InlineData("ru-RU", "ltr", 1280)]
    [InlineData("ar-SA", "rtl", 390)]
    public async Task ReceiptsThatAreNotPrinting_AreNamedInTheHeader_AndMarkedOnTheirCards(string culture, string direction, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: Seed);
        await using var browser = await OpenAsync(host, culture, width, signInAs: null, ct);

        var state = await StateAsync(browser, host, ct);

        var one = state.GetProperty("one").GetString()!;
        if (culture == "ar-SA")
            Assert.NotEqual("1", one);
        var expected = string.Join(" · ",
            Resource(culture, "Orders.LiveDisplay.PrintStatus.Failed").Replace("{0}", one, StringComparison.Ordinal),
            Resource(culture, "Orders.LiveDisplay.PrintStatus.Stuck").Replace("{0}", one, StringComparison.Ordinal),
            Resource(culture, "Orders.LiveDisplay.PrintStatus.Waiting").Replace("{0}", one, StringComparison.Ordinal));
        Assert.Equal(expected, state.GetProperty("text").GetString());
        Assert.True(state.GetProperty("visible").GetBoolean(), "the warning is shown");
        Assert.Equal("status", state.GetProperty("role").GetString());
        Assert.True(state.GetProperty("iconHidden").GetBoolean(), "the icon is decorative; the words carry the state");
        Assert.True(state.GetProperty("besideSync").GetBoolean(), "the warning sits beside the connection state");
        // The Owner's warning opens the Print Bridge devices.
        Assert.Equal("A", state.GetProperty("tag").GetString());
        Assert.Equal("/print-bridge/devices", state.GetProperty("href").GetString());

        AssertMarker(state.GetProperty("failed"), "Failed", Resource(culture, "Orders.LiveScreen.ReceiptProblem.Failed"));
        AssertMarker(state.GetProperty("stuck"), "Stuck", Resource(culture, "Orders.LiveScreen.ReceiptProblem.Stuck"));
        AssertMarker(state.GetProperty("waiting"), "Waiting", Resource(culture, "Orders.LiveScreen.ReceiptProblem.Waiting"));
        Assert.True(state.GetProperty("clean").GetProperty("card").GetBoolean(), "the printed order's card is on the board");
        Assert.Equal(JsonValueKind.Null, state.GetProperty("clean").GetProperty("problem").ValueKind);

        Assert.Equal(direction, state.GetProperty("dir").GetString());
        Assert.False(state.GetProperty("overflow").GetBoolean(), $"{culture} {width}px: the page overflows horizontally");
        await SaveScreenshotAsync(browser, $"{culture}-{width}-board", ct);
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task Kitchen_SeesTheSameWarning_WithoutALinkToAPageItCannotOpen()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: Seed);
        await using var browser = await OpenAsync(host, "tr-TR", 1280, signInAs: "kitchen", ct);

        var state = await StateAsync(browser, host, ct);

        Assert.True(state.GetProperty("visible").GetBoolean());
        Assert.Equal("SPAN", state.GetProperty("tag").GetString());
        Assert.Equal(JsonValueKind.Null, state.GetProperty("href").ValueKind);
        Assert.StartsWith(Resource("tr-TR", "Orders.LiveDisplay.PrintStatus.Failed").Replace("{0}", "1", StringComparison.Ordinal),
            state.GetProperty("text").GetString(), StringComparison.Ordinal);
        AssertMarker(state.GetProperty("failed"), "Failed", Resource("tr-TR", "Orders.LiveScreen.ReceiptProblem.Failed"));
        await SaveScreenshotAsync(browser, "tr-TR-kitchen", ct);
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task TheListAndFocusViews_MarkTheSameOrders()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: Seed);
        await using var browser = await OpenAsync(host, "en-US", 1280, signInAs: null, ct);
        await StateAsync(browser, host, ct);

        // A List line says it in words, without an icon.
        await SetViewAsync(browser, "list", ".wasla-live-lines", ct);
        var words = await browser.EvaluateAsync<string[]>("[...document.querySelectorAll('#ordersLiveScreenHost [data-mark=\"receipt\"]')].filter(m => m.checkVisibility()).map(m => m.textContent).sort()", ct);
        Assert.Equal(new[] { "Failed", "Stuck", "Waiting" }.Select(p => Resource("en-US", $"Orders.LiveScreen.ReceiptProblem.{p}")).Order(StringComparer.Ordinal), words.Order(StringComparer.Ordinal));
        await SaveScreenshotAsync(browser, "en-US-1280-list", ct);

        // Focus lines hold only the platform, the code and the time: the marker is the icon, its words read aloud and in
        // the tooltip.
        await SetViewAsync(browser, "focus", ".wasla-live-focus", ct);
        var focus = await StateAsync(browser, host, ct);
        var stuck = focus.GetProperty("stuck");
        Assert.Equal("Stuck", stuck.GetProperty("problem").GetString());
        Assert.Equal(Resource("en-US", "Orders.LiveScreen.ReceiptProblem.Stuck"), stuck.GetProperty("title").GetString());
        Assert.Equal(Resource("en-US", "Orders.LiveScreen.ReceiptProblem.Stuck"), stuck.GetProperty("text").GetString());
        await SaveScreenshotAsync(browser, "en-US-1280-focus", ct);
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task TheWarningAndTheMarkersGo_OnceTheReceiptsPrint()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: Seed);
        await using var browser = await OpenAsync(host, "tr-TR", 1280, signInAs: null, ct);
        await StateAsync(browser, host, ct);

        // Print Bridge takes and prints the waiting and stuck receipts, and the failed order is printed again.
        await using (var db = await host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct))
        {
            var now = DateTime.UtcNow;
            await db.PrintJobs
                .Where(j => j.Status == PrintJobStatus.Pending || j.Status == PrintJobStatus.Printing)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.Status, PrintJobStatus.Printed)
                    .SetProperty(j => j.PrintedAt, now)
                    .SetProperty(j => j.StatusVersion, j => j.StatusVersion + 1)
                    .SetProperty(j => j.UpdatedAt, now), ct);
            var failed = await db.PrintJobs.SingleAsync(j => j.Status == PrintJobStatus.Failed, ct);
            db.PrintJobs.Add(new PrintJob
            {
                OrderId = failed.OrderId, Type = PrintJobType.Receipt, Status = PrintJobStatus.Printed, PayloadJson = "{}",
                AttemptCount = 1, PrintedAt = now, StatusVersion = failed.StatusVersion + 1
            });
            await db.SaveChangesAsync(ct);
        }

        await browser.EvaluateAsync<bool>("WaslaOrders.liveStore.requestRefresh().then(() => true)", ct);
        Assert.True(await browser.WaitForAsync(
            "document.getElementById('ordersLiveDisplayPrintStatus').getAttribute('data-print-state') === 'ok'", TimeSpan.FromSeconds(10), ct),
            $"the warning did not clear. {host.ServerErrors}");
        var state = await browser.EvaluateAsync<JsonElement>(State, ct);
        Assert.False(state.GetProperty("visible").GetBoolean());
        foreach (var name in new[] { "failed", "stuck", "waiting", "clean" })
            Assert.Equal(JsonValueKind.Null, state.GetProperty(name).GetProperty("problem").ValueKind);
        Assert.Null(host.ServerErrors);
    }

    private static void AssertMarker(JsonElement marker, string problem, string words)
    {
        Assert.True(marker.GetProperty("card").GetBoolean(), $"the {problem} order's card is on the board");
        Assert.Equal(problem, marker.GetProperty("problem").GetString());
        Assert.Equal(words, marker.GetProperty("text").GetString());
        Assert.True(marker.GetProperty("visible").GetBoolean(), $"the {problem} marker is shown");
    }

    /// <summary>A receipt that has waited five minutes for Print Bridge, and one taken four minutes ago and never reported.</summary>
    private static void Seed(TenantDbContext db, DateTime now)
    {
        var pending = db.PrintJobs.Single(j => j.Status == PrintJobStatus.Pending);
        pending.CreatedAt = now.AddMinutes(-5);
        pending.UpdatedAt = now.AddMinutes(-5);
        db.PrintJobs.Add(new PrintJob
        {
            OrderId = TenantVisualWebHost.DetailOrderId, Type = PrintJobType.Receipt, Status = PrintJobStatus.Printing,
            PayloadJson = "{}", AttemptCount = 1, CreatedAt = now.AddMinutes(-5), UpdatedAt = now.AddMinutes(-4),
            LockedAt = now.AddMinutes(-4), LockedBy = "print-bridge", LastAttemptAt = now.AddMinutes(-4), StatusVersion = 2
        });
    }

    private static async Task<HeadlessChromium> OpenAsync(TenantVisualWebHost host, string culture, int width, string? signInAs, CancellationToken ct)
    {
        var candidate = await host.BrowserAsync(culture, width, 860, mobile: width < 992, ct, signInAs);
        if (candidate is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser Live Screen checks.");
        return await candidate.SetUpAsync(started => LoadAsync(started, new Uri(host.BaseAddress, "/orders/live-display"), ct));
    }

    private static async Task<JsonElement> StateAsync(HeadlessChromium browser, TenantVisualWebHost host, CancellationToken ct)
    {
        Assert.True(await browser.WaitForAsync(
            "(document.getElementById('ordersLiveDisplayPrintStatus') || { getAttribute: () => null }).getAttribute('data-print-state') === 'problem'"
            + " && document.querySelectorAll('#ordersLiveScreenHost [data-receipt-badge]').length >= 2",
            TimeSpan.FromSeconds(15), ct),
            $"The Live Screen did not show the receipt warning. {host.ServerErrors}");
        return await browser.EvaluateAsync<JsonElement>(State, ct);
    }

    private static async Task SetViewAsync(HeadlessChromium browser, string view, string selector, CancellationToken ct)
    {
        await browser.EvaluateAsync<bool>($"(() => {{ WaslaOrders.liveView.setView('{view}', {{ animate: false, persist: false }}); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('#ordersLiveScreenHost {selector}')", TimeSpan.FromSeconds(10), ct),
            $"the {view} view did not render");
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

    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"live-screen-print-status-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }

    private static string Resource(string culture, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .Where(element => element.Attribute("name")?.Value == key)
            .Select(element => element.Element("value")?.Value)
            .SingleOrDefault() ?? $"[missing {key} in {culture}]";
}
