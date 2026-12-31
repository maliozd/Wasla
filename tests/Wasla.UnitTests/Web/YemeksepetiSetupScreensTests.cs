using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-398: a new restaurant with Yemeksepeti only, over HTTP in Real mode, where its orders are pushed. The Panel and the Live
/// Screen say about its setup what Platform connections says; Mock mode judges the Worker's pass instead and never showed
/// the difference.
/// </summary>
public sealed class YemeksepetiSetupScreensTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ThePanelAndTheLiveScreen_SayWhatPlatformConnectionsSays()
    {
        await using var host = await StartAsync();
        using var owner = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = host.BaseAddress };
        (await owner.GetAsync(TenantVisualWebHost.SignInPath, Ct)).EnsureSuccessStatusCode();

        (YemeksepetiLinkStatus? Setup, string Connections, string Label, string FirstStep, string LiveScreen)[] expected =
        [
            (YemeksepetiLinkStatus.Requested, "Onay bekliyor", "is-off: Yemeksepeti: kurulum sürüyor", "Yemeksepeti Kurulum sürüyor. Sizden bir işlem beklenmiyor.", "SettingUp"),
            (YemeksepetiLinkStatus.SentToProvider, "Onay bekliyor", "is-off: Yemeksepeti: kurulum sürüyor", "Yemeksepeti Kurulum sürüyor. Sizden bir işlem beklenmiyor.", "SettingUp"),
            (YemeksepetiLinkStatus.Problem, "Hata", "is-bad: Yemeksepeti: bağlantı sorunu", "Yemeksepeti: bağlantı sorunu", "Issue"),
            (YemeksepetiLinkStatus.AwaitingFirstOrder, "Sipariş bekleniyor", "is-good: Yemeksepeti bağlı", "Tamamlandı: Yemeksepeti bağlandı İlk sipariş bekleniyor.", "Live"),
            (YemeksepetiLinkStatus.Connected, "Hazır", "is-good: Yemeksepeti bağlı", "Tamamlandı: Yemeksepeti bağlandı İlk sipariş bekleniyor.", "Live"),
            // Made before the setup flow and not adopted: the receiver refuses its orders, so both screens warn as before.
            (null, "Sipariş bekleniyor", "is-bad: Yemeksepeti: bağlantı sorunu", "Yemeksepeti: bağlantı sorunu", "Issue")
        ];
        foreach (var (setup, connections, label, firstStep, liveScreen) in expected)
        {
            await SetSetupAsync(host, setup);

            Assert.Contains(connections, Text(await PageAsync(owner, "/platform-connections")), StringComparison.Ordinal);

            var panel = await PageAsync(owner, "/dashboard");
            var health = Regex.Match(panel, "data-dash-health.*?</ul>", RegexOptions.Singleline).Value;
            Assert.Equal(label, Regex.Match(health, "<li class=\"(is-[a-z]+)\">(Yemeksepeti[^<]*)</li>") is { Success: true } li ? $"{li.Groups[1].Value}: {li.Groups[2].Value}" : health);
            var step = Regex.Match(panel, "data-start-step=\"ConnectPrinter\".*?<li[^>]*>(.*?)</li>", RegexOptions.Singleline).Groups[1].Value;
            Assert.Equal(firstStep, Regex.Replace(Text(step), "^1 ", ""));

            using var live = JsonDocument.Parse(await owner.GetStringAsync("/orders/live-data", Ct));
            Assert.Equal(liveScreen, live.RootElement.GetProperty("sync").GetProperty("state").GetString());
        }

        // With a working Trendyol Go the Live Screen stays live while Yemeksepeti is still being set up.
        await SetSetupAsync(host, YemeksepetiLinkStatus.Requested);
        await using (var db = await TenantDbAsync(host))
        {
            db.PlatformConnections.Add(new PlatformConnection
            {
                Platform = FoodPlatform.TrendyolYemek, StoreId = "store", EncryptedApiKey = "fake-key", EncryptedApiSecret = "fake-secret", IsActive = true,
                LastSyncAttempt = DateTime.UtcNow, LastSuccessfulSync = DateTime.UtcNow
            });
            await db.SaveChangesAsync(Ct);
        }
        using var both = JsonDocument.Parse(await owner.GetStringAsync("/orders/live-data", Ct));
        Assert.Equal("Live", both.RootElement.GetProperty("sync").GetProperty("state").GetString());
        Assert.Null(host.ServerErrors);
    }

    /// <summary>A new business with one Yemeksepeti connection, no order and no printer; Wasla's own address answers.</summary>
    private static async Task<TenantVisualWebHost> StartAsync()
    {
        var host = await TenantVisualWebHost.StartAsync(
            configuration: new Dictionary<string, string?> { ["Platforms:ProviderMode"] = "Real" },
            seed: (db, _) =>
            {
                db.PrintJobs.RemoveRange(db.PrintJobs);
                db.Orders.RemoveRange(db.Orders);
                db.PlatformConnections.Remove(db.PlatformConnections.Single(c => c.Platform == FoodPlatform.TrendyolYemek));
                db.TenantOperationalSettings.Single().SetupGuidanceCompletedAtUtc = null;
            });
        host.Services.GetRequiredService<YemeksepetiWebhookCheckState>().Record(answered: true, DateTime.UtcNow);
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<CentralDbContext>().PrintBridgeDevices.ExecuteDeleteAsync(Ct);
        return host;
    }

    private static async Task SetSetupAsync(TenantVisualWebHost host, YemeksepetiLinkStatus? status)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var central = scope.ServiceProvider.GetRequiredService<CentralDbContext>();
        await central.YemeksepetiRestaurantLinks.ExecuteDeleteAsync(Ct);
        if (status is not { } setup)
            return;

        await using var db = await TenantDbAsync(host);
        central.YemeksepetiRestaurantLinks.Add(new YemeksepetiRestaurantLink
        {
            Id = Guid.NewGuid(),
            TenantId = TenantVisualWebHost.TenantId,
            RemoteId = (await db.PlatformConnections.SingleAsync(c => c.Platform == FoodPlatform.Yemeksepeti, Ct)).StoreId,
            RestaurantReference = "https://www.yemeksepeti.com/restaurant/test/visual-test",
            Status = setup,
            Problem = setup == YemeksepetiLinkStatus.Problem ? YemeksepetiLinkProblem.RestaurantNotFound : null,
            RequestedAtUtc = DateTime.UtcNow.AddHours(-2),
            UpdatedAtUtc = DateTime.UtcNow.AddHours(-2)
        });
        await central.SaveChangesAsync(Ct);
    }

    private static Task<TenantDbContext> TenantDbAsync(TenantVisualWebHost host) =>
        host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct);

    private static async Task<string> PageAsync(HttpClient client, string path) => WebUtility.HtmlDecode(await client.GetStringAsync(path, Ct));

    private static string Text(string html) => Regex.Replace(Regex.Replace(html, "<[^>]+>", " "), @"\s+", " ").Trim().Replace(" :", ":", StringComparison.Ordinal);
}
