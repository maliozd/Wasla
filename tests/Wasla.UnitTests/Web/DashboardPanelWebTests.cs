using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Reports;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The Panel over HTTP with the real page, services and role policies, on the evening of its drawing
/// (<see cref="DashboardPanelSeed"/>): the figures, who gets which button and link, a part that cannot be read, and a number
/// of statements that does not grow with the orders.
/// </summary>
public sealed class DashboardPanelWebTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string> Texts =
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", "SharedResource.tr-TR.resx"))
            .Root!.Elements("data").ToDictionary(e => e.Attribute("name")!.Value, e => e.Element("value")!.Value);

    [Fact]
    public async Task TheEveningOfTheDrawing_ShowsItsFigures()
    {
        await using var host = await DashboardPanelSeed.StartAsync(PanelScene.Working);

        var page = await PageAsync(host, "owner");

        Assert.Contains("30 Aralık Çarşamba, 19:42", page, StringComparison.Ordinal);
        Assert.Equal(["Trendyol Go açık", "Yemeksepeti bağlı", "Yazıcı bağlı"], Items(Part(page, "data-dash-health", "</ul>")));

        var work = Text(Part(page, "data-dash-work", "</section>"));
        Assert.Contains("2 sipariş onay bekliyor en eskisi 6 dakikadır 2 fiş basılmadı Fişlere bak Canlı Ekran'da onayla", work, StringComparison.Ordinal);

        var day = Text(Part(page, "data-dash-day", "<div class=\"wasla-dash-chart\""));
        Assert.Contains("₺26.752,00 %12", day, StringComparison.Ordinal);
        Assert.Contains("Geçen çarşamba bu saatte ₺23.880,00", day, StringComparison.Ordinal);
        Assert.Contains("Sipariş 64 geçen hafta 57 Ortalama sepet ₺418,00 geçen hafta ₺419 İptal 4 iptal oranı %6", day, StringComparison.Ordinal);
        // An order value is not revenue (docs/orders/reporting.md).
        Assert.DoesNotContain("ciro", page, StringComparison.OrdinalIgnoreCase);

        // Screen readers get the hours as a table; the last one is still to come today.
        var hours = Text(Part(page, "<table class=\"visually-hidden\">", "</table>"));
        Assert.Contains("13:00-14:00 12 10", hours, StringComparison.Ordinal);
        Assert.Contains("19:00-20:00 11 12", hours, StringComparison.Ordinal);
        Assert.Contains("23:00-24:00 — 2", hours, StringComparison.Ordinal);

        Assert.Equal(
            "Şu an mutfakta 19:42 12 sipariş Onay bekliyor en eskisi 6 dk 2 Hazırlanıyor en eskisi 19 dk 6 Hazır en eskisi 5 dk 3 Yolda 1 Bugün teslim edildi 48 İptal edildi 4 Canlı Ekran'ı aç",
            Text(Part(page, "data-dash-kitchen", "</section>")));
        Assert.Contains("36 sipariş ₺15.104,00", Text(Part(page, "data-dash-platform=\"TrendyolYemek\"", "</li>")), StringComparison.Ordinal);
        Assert.Contains("28 sipariş ₺11.648,00", Text(Part(page, "data-dash-platform=\"Yemeksepeti\"", "</li>")), StringComparison.Ordinal);
        Assert.EndsWith("Tavuk Döner Dürüm 38 Adana Dürüm 24 Mercimek Çorbası 19 Ayran 17", Text(Part(page, "data-dash-products", "</section>")), StringComparison.Ordinal);
        Assert.Equal(7, Regex.Matches(Part(page, "data-dash-recent", "</section>"), "href=\"/orders/details/").Count);
        Assert.Null(host.ServerErrors);
    }

    /// <summary>The button is the Live Screen for everyone; its words and the links beside it follow the role policies.</summary>
    [Theory]
    [InlineData("owner", "Dashboard.Work.Approve", true)]
    [InlineData("manager", "Dashboard.Work.Approve", false)]
    [InlineData("viewer", "Dashboard.Work.See", false)]
    public async Task EachRole_GetsTheButtonAndLinksItMayUse(string role, string button, bool opensOwnersPages)
    {
        // Trendyol Go only, past its start steps, with one order to approve whose receipt did not print.
        await using var host = await DashboardPanelSeed.StartAsync(PanelScene.NewWithPlatform, db =>
        {
            db.TenantOperationalSettings.Single().SetupGuidanceCompletedAtUtc = DashboardPanelSeed.Now.AddDays(-20);
            var order = DashboardPanelSeed.Order(1, FoodPlatform.TrendyolYemek, DashboardPanelSeed.Now.AddMinutes(-6), OrderStatus.New, "Örnek Müşteri", 100m);
            db.Orders.Add(order);
            db.PrintJobs.Add(new PrintJob { OrderId = order.Id, Type = PrintJobType.Receipt, Status = PrintJobStatus.Pending, PayloadJson = "{}", CreatedAt = DashboardPanelSeed.Now.AddMinutes(-5) });
        });

        var page = await PageAsync(host, role);

        var primary = Assert.Single(Regex.Matches(page, "<a class=\"btn btn-primary[^>]*href=\"([^\"]+)\"[^>]*>(.*?)</a>", RegexOptions.Singleline));
        Assert.Equal(("/orders/live-display", Texts[button]), (primary.Groups[1].Value, Text(primary.Groups[2].Value)));
        Assert.Equal(opensOwnersPages, Part(page, "data-dash-work", "</section>").Contains("href=\"/print-bridge/devices", StringComparison.Ordinal));
        Assert.Equal(opensOwnersPages, Part(page, "data-dash-platforms", "</section>").Contains("href=\"/platform-connections/yemeksepeti\"", StringComparison.Ordinal));
        Assert.Contains(Texts["Dashboard.Platforms.NotConnected"], page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStoppedPrinter_IsNamedWithItsLastConnection()
    {
        await using var host = await DashboardPanelSeed.StartAsync(PanelScene.PrinterGone);

        var page = await PageAsync(host, "owner");

        Assert.Contains("wasla-dash-work is-bad", page, StringComparison.Ordinal);
        Assert.Contains("Yazıcı bağlı değil KASA-PC, son bağlantı 19:31. 2 fiş basılmadı. Cihazları aç 2 sipariş onay bekliyor Canlı Ekran'da onayla",
            Text(Part(page, "data-dash-work", "</section>")), StringComparison.Ordinal);
    }

    /// <summary>
    /// The Live Screen's reading keeps the devices for some seconds. The Panel does not repeat a kept "not connected" beside
    /// a contact of this minute, whether the computer was away, had never connected or did not exist yet (WAS-400).
    /// </summary>
    [Theory]
    [InlineData("away")]
    [InlineData("never connected")]
    [InlineData("no device")]
    public async Task APrinterThatHasJustConnected_IsConnectedOnTheNextPage(string before)
    {
        await using var host = await DashboardPanelSeed.StartAsync(PanelScene.PrinterGone);
        await using var scope = host.Services.CreateAsyncScope();
        var central = scope.ServiceProvider.GetRequiredService<CentralDbContext>();
        if (before == "never connected")
            await central.PrintBridgeDevices.ExecuteUpdateAsync(set => set.SetProperty(d => d.LastSeenAt, (DateTime?)null), Ct);
        if (before == "no device")
            await central.PrintBridgeDevices.ExecuteDeleteAsync(Ct);
        Assert.Contains("Yazıcı bağlı değil", Items(Part(await PageAsync(host, "owner"), "data-dash-health", "</ul>")));

        var seen = DashboardPanelSeed.Now.AddSeconds(-2);
        if (before == "no device")
        {
            central.PrintBridgeDevices.Add(new PrintBridgeDevice { TenantId = TenantVisualWebHost.TenantId, Name = DashboardPanelSeed.PrinterName, TokenHash = "fake-hash", IsActive = true, LastSeenAt = seen });
            await central.SaveChangesAsync(Ct);
        }
        else
        {
            await central.PrintBridgeDevices.ExecuteUpdateAsync(set => set.SetProperty(d => d.LastSeenAt, seen), Ct);
        }

        var page = await PageAsync(host, "owner");
        Assert.Contains("Yazıcı bağlı", Items(Part(page, "data-dash-health", "</ul>")));
        Assert.DoesNotContain("Yazıcı bağlı değil", page, StringComparison.Ordinal);
    }

    /// <summary>An order that was accepted before Wasla stored the time leaves its stage without a wait: it may be the oldest.</summary>
    [Fact]
    public async Task AStageWithAnOrderWithoutItsTime_ShowsNoWait_AndAPreOrderIsNoWait()
    {
        await using var unknown = await DashboardPanelSeed.StartAsync(PanelScene.Working, db => db.Orders.Local.First(o => o.InternalStatus == OrderStatus.Preparing).AcceptedAt = null);
        var preparing = Text(Part(await PageAsync(unknown, "owner"), "data-dash-stage=\"preparing\"", "</li>"));
        Assert.EndsWith("Hazırlanıyor 6", preparing, StringComparison.Ordinal);

        await using var preOrder = await DashboardPanelSeed.StartAsync(PanelScene.Working, db =>
        {
            var early = db.Orders.Local.First(o => o.InternalStatus == OrderStatus.Preparing);
            early.IsPreOrder = true;
            early.AcceptedAt = DashboardPanelSeed.Now.AddHours(-6);
        });
        Assert.Matches("Hazırlanıyor en eskisi 1[89] dk 6$", Text(Part(await PageAsync(preOrder, "owner"), "data-dash-stage=\"preparing\"", "</li>")));
    }

    /// <summary>The platform's last reading says open or closed only while it is recent; its connection's own trouble comes first.</summary>
    [Fact]
    public async Task ThePlatformsLabel_FollowsItsLastReading_AndItsConnection()
    {
        await using var host = await DashboardPanelSeed.StartAsync(PanelScene.Working);

        await ChangeAsync(host, db => db.PlatformBranchStatusPeriods.ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, PlatformTargetStatus.Closed), Ct));
        Assert.Contains("Trendyol Go kapalı", await PageAsync(host, "owner"), StringComparison.Ordinal);

        await ChangeAsync(host, db => db.PlatformBranchStatusPeriods.ExecuteUpdateAsync(s => s.SetProperty(p => p.Until, DashboardPanelSeed.Now.AddMinutes(-20)), Ct));
        Assert.Contains("Trendyol Go bağlı", await PageAsync(host, "owner"), StringComparison.Ordinal);

        await ChangeAsync(host, db => db.PlatformConnections.Where(c => c.Platform == FoodPlatform.TrendyolYemek).ExecuteUpdateAsync(s => s.SetProperty(c => c.ConsecutiveFailures, 4), Ct));
        Assert.Contains("Trendyol Go: bağlantı sorunu", await PageAsync(host, "owner"), StringComparison.Ordinal);

        await ChangeAsync(host, db => db.PlatformConnections.Where(c => c.Platform == FoodPlatform.TrendyolYemek)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ConsecutiveFailures, 0).SetProperty(c => c.LastSuccessfulSync, (DateTime?)null), Ct));
        Assert.Contains("Trendyol Go: ilk eşitleme bekleniyor", await PageAsync(host, "owner"), StringComparison.Ordinal);
    }

    /// <summary>One part that cannot be read is missing by itself: the page opens, says so there, and claims nothing about it.</summary>
    [Theory]
    [InlineData(typeof(IOrderHoursReportService), "data-dash-day", "data-dash-platforms")]
    [InlineData(typeof(IProductReportService), "data-dash-products")]
    [InlineData(typeof(IPlatformConnectionService))]
    [InlineData(typeof(ILiveScreenPrintStatusReader))]
    [InlineData(typeof(IPrintBridgeDeviceManagementService))]
    public async Task APartThatCannotBeRead_LeavesTheOthersStanding(Type service, params string[] missing)
    {
        await using var host = await DashboardPanelSeed.StartAsync(PanelScene.Working, configureServices: services =>
        {
            services.RemoveAll(service);
            services.AddScoped(service, _ => Unreadable.Create(service));
        });

        var page = await PageAsync(host, "owner");

        foreach (var part in new[] { "data-dash-day", "data-dash-kitchen", "data-dash-recent", "data-dash-platforms", "data-dash-products" })
            Assert.Equal(missing.Contains(part), Part(page, part, "</section>").Contains(Texts["Dashboard.PartUnavailable"], StringComparison.Ordinal));
        Assert.Contains("2 sipariş onay bekliyor", page, StringComparison.Ordinal);
        Assert.DoesNotContain(Texts["Dashboard.Platforms.NotConnected"], page, StringComparison.Ordinal);
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task ManyOrders_AskTheDatabaseNoMoreOftenThanAFew()
    {
        await using var few = await DashboardPanelSeed.StartAsync(PanelScene.Working);
        await using var many = await DashboardPanelSeed.StartAsync(PanelScene.Working, db =>
        {
            for (var i = 0; i < 300; i++)
                db.Orders.Add(DashboardPanelSeed.Order(5000 + i, FoodPlatform.Yemeksepeti, DashboardPanelSeed.Now.AddMinutes(-30 - i), OrderStatus.Preparing, "Örnek Müşteri", 100m));
        });

        Assert.Equal(await StatementsAsync(few), await StatementsAsync(many));

        static async Task<int> StatementsAsync(TenantVisualWebHost host)
        {
            var counter = new SqlCommandCounter();
            host.InterceptTenantDatabase(counter);
            using var client = await SignInAsync(host, "owner");
            counter.Reset();
            (await client.GetAsync("/dashboard", Ct)).EnsureSuccessStatusCode();
            return counter.Count;
        }
    }

    /// <summary>A refund request waits for an answer, so the page never says that nothing waits.</summary>
    [Fact]
    public async Task AWaitingRefund_StandsUnderTheStrip_WhichThenPromisesLess()
    {
        await using var calm = await DashboardPanelSeed.StartAsync(PanelScene.Calm);
        var quiet = await PageAsync(calm, "owner");
        Assert.Contains(Texts["Dashboard.Work.None"], quiet, StringComparison.Ordinal);
        Assert.DoesNotContain("btn-primary", quiet, StringComparison.Ordinal);

        await using var refund = await DashboardPanelSeed.StartAsync(PanelScene.Calm, db =>
            Refunds.OrderRefundScreenSeed.AddWithoutOrderAsync(db, DashboardPanelSeed.Now.AddMinutes(-18), Ct).GetAwaiter().GetResult());
        var page = await PageAsync(refund, "owner");
        Assert.Contains("data-refund-strip", page, StringComparison.Ordinal);
        Assert.DoesNotContain(Texts["Dashboard.Work.None"], page, StringComparison.Ordinal);
        Assert.Contains($"{Texts["Dashboard.Work.NoApproval"]} {Texts["Dashboard.Work.NoUnprinted"]}", Text(Part(page, "data-dash-work", "</section>")), StringComparison.Ordinal);
    }

    private static async Task ChangeAsync(TenantVisualWebHost host, Func<TenantDbContext, Task> change)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct);
        await change(db);
    }

    private static async Task<HttpClient> SignInAsync(TenantVisualWebHost host, string role)
    {
        var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false }) { BaseAddress = host.BaseAddress };
        (await client.GetAsync($"{TenantVisualWebHost.SignInPath}?as={role}", Ct)).EnsureSuccessStatusCode();
        return client;
    }

    private static async Task<string> PageAsync(TenantVisualWebHost host, string role)
    {
        using var client = await SignInAsync(host, role);
        using var response = await client.GetAsync("/dashboard", Ct);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {host.ServerErrors}");
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
    }

    private static string Part(string page, string start, string end)
    {
        var from = page.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"The page has no {start}.");
        from = start.StartsWith('<') ? from : page.IndexOf('>', from) + 1;
        return page[from..page.IndexOf(end, from, StringComparison.Ordinal)];
    }

    /// <summary>The visible words with single spaces. A text for screen readers only is left out, except a whole hidden table.</summary>
    private static string Text(string html)
    {
        var shown = html.StartsWith("<table", StringComparison.Ordinal) ? html : Regex.Replace(html, "<span class=\"visually-hidden\">.*?</span>", " ", RegexOptions.Singleline);
        return Regex.Replace(Regex.Replace(shown, "<[^>]+>", " "), @"\s+", " ").Trim();
    }

    private static List<string> Items(string list) => Regex.Matches(list, "<li[^>]*>(.*?)</li>", RegexOptions.Singleline).Select(m => Text(m.Groups[1].Value)).ToList();

    /// <summary>Any service whose every call fails, as when its database cannot be reached.</summary>
    public class Unreadable : System.Reflection.DispatchProxy
    {
        public static object Create(Type service) =>
            typeof(System.Reflection.DispatchProxy).GetMethod(nameof(Create), 2, Type.EmptyTypes)!.MakeGenericMethod(service, typeof(Unreadable)).Invoke(null, null)!;

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) => throw new InvalidOperationException("database unavailable");
    }
}
