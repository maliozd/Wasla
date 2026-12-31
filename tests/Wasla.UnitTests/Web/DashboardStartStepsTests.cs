using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;
using Wasla.Web.Security;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The Panel's two start steps (WAS-47) over HTTP, with the real page, services and role policies: one step at a time with
/// one button, for a role that may do it, and gone for good for the whole business.
/// </summary>
public sealed class DashboardStartStepsTests
{
    private static readonly string[] Cultures = ["tr-TR", "en-US", "ar-SA", "ru-RU"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ANewBusiness_IsAskedForItsPlatform_ThenForItsPrinter()
    {
        await using var host = await StartAsync(platform: null, deviceSeen: null);
        using var owner = await SignInAsync(host);

        var first = Steps(await DashboardAsync(owner));
        Assert.Contains("data-start-step=\"ConnectPlatform\"", first, StringComparison.Ordinal);
        Assert.Contains("href=\"/platform-connections\"", first, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(first, "<a "));

        await TenantAsync(host, db => { db.PlatformConnections.Add(LinkConnection()); return db.SaveChangesAsync(Ct); });

        // A Yemeksepeti connection made by link holds no credentials, and it is done all the same.
        var second = Steps(await DashboardAsync(owner));
        Assert.Contains("data-start-step=\"ConnectPrinter\"", second, StringComparison.Ordinal);
        Assert.Contains("href=\"/print-bridge/setup\"", second, StringComparison.Ordinal);
        Assert.Null(host.ServerErrors);
    }

    /// <summary>The printer was set up first and the platform is left for later: the second step has its tick, like the first (WAS-400).</summary>
    [Fact]
    public async Task APrinterSetUpBeforeThePlatform_HasItsTick_AndSaysWhatItsLabelSays()
    {
        await using var host = await StartAsync(platform: null, deviceSeen: DateTime.UtcNow);
        using var owner = await SignInAsync(host);

        var connected = Steps(await DashboardAsync(owner));
        Assert.Contains("data-start-step=\"ConnectPlatform\"", connected, StringComparison.Ordinal);
        Assert.Equal(["1 Platformunuzu bağlayın Trendyol Go veya Yemeksepeti ile başlayın. Platform bağla", "Tamamlandı: Yazıcı bağlı"], StepTexts(connected));
        Assert.Contains("wasla-dash-step is-done", connected, StringComparison.Ordinal);

        // The computer was switched off since: no tick beside a label that says "not connected", and no step to do again.
        await CentralAsync(host, db => db.PrintBridgeDevices.ExecuteUpdateAsync(set => set.SetProperty(d => d.LastSeenAt, DateTime.UtcNow.AddHours(-3)), Ct));
        host.Services.GetRequiredService<IMemoryCache>().Remove(LiveScreenPrintStatusReader.DeviceCacheKey(TenantVisualWebHost.TenantId));
        var off = Steps(await DashboardAsync(owner));
        Assert.Equal("2 Yazıcı bağlı değil", StepTexts(off)[1]);
        Assert.DoesNotContain("is-done", off, StringComparison.Ordinal);
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task WithBothStepsDone_TheyAreGoneForGood_WithThePrinterComputerOff_AndAfterADisconnection()
    {
        await using var host = await StartAsync(LinkConnection(), deviceSeen: DateTime.UtcNow.AddDays(-3));
        using var owner = await SignInAsync(host);

        Assert.DoesNotContain("data-start-step", await DashboardAsync(owner), StringComparison.Ordinal);

        await RemoveDevicesAsync(host);
        await TenantAsync(host, db => db.PlatformConnections.ExecuteDeleteAsync(Ct));
        Assert.DoesNotContain("data-start-step", await DashboardAsync(owner), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClosingTheSteps_EndsThemForEveryOwnerOfTheBusiness()
    {
        await using var host = await StartAsync(platform: null, deviceSeen: null);
        using var owner = await SignInAsync(host);
        using var other = await SignInAsync(host, "new");
        Assert.Contains("data-start-step", await DashboardAsync(other), StringComparison.Ordinal);
        var steps = Steps(await DashboardAsync(owner));
        var token = Regex.Match(steps, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;

        using var closed = await owner.PostAsync("/dashboard/complete-setup",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }), Ct);

        Assert.True(closed.IsSuccessStatusCode || closed.StatusCode == HttpStatusCode.Redirect, closed.StatusCode.ToString());
        Assert.DoesNotContain("data-start-step", await DashboardAsync(owner), StringComparison.Ordinal);
        Assert.DoesNotContain("data-start-step", await DashboardAsync(other), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("manager")]
    [InlineData("viewer")]
    public async Task ARoleThatMayNotConnect_SeesNoSteps_AndEndsNothing(string role)
    {
        await using var host = await StartAsync(platform: null, deviceSeen: null);
        using var user = await SignInAsync(host, role);

        Assert.DoesNotContain("data-start-step", await DashboardAsync(user), StringComparison.Ordinal);

        using var owner = await SignInAsync(host);
        Assert.Contains("data-start-step", await DashboardAsync(owner), StringComparison.Ordinal);
    }

    [Fact]
    public void SignupWelcome_LandsOnDashboardInsteadOfStaticOnboardingCards()
    {
        var auth = Read("src", "Wasla.Web", "Areas", "Tenant", "Controllers", "AuthController.cs");
        var welcomeStart = auth.IndexOf("public async Task<IActionResult> Welcome(", StringComparison.Ordinal);
        Assert.True(welcomeStart >= 0, "No Welcome action.");
        var welcome = auth[welcomeStart..auth.IndexOf("[AllowAnonymous]", welcomeStart, StringComparison.Ordinal)];

        // The welcome link sends the new user to their authorized landing page (WAS-113). The signup user is an Owner,
        // whose landing page is the Dashboard with the start steps, never the static onboarding cards. The HTTP
        // behaviour is covered by TenantPostLoginRedirectTests.WelcomeLink_LandsOnTheCurrentRolesLandingPage.
        Assert.Contains("_landingPages.GetLandingPageAsync(principal, HttpContext)", welcome, StringComparison.Ordinal);
        Assert.Equal("/dashboard", TenantLandingPageResolver.LandingPages[0]);
        Assert.DoesNotContain("/onboarding", welcome, StringComparison.Ordinal);
    }

    [Fact]
    public void TheirTexts_AreInEveryCulture()
    {
        foreach (var culture in Cultures)
        {
            var texts = XDocument.Load(RepositoryFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx")).Root!
                .Elements("data").ToDictionary(e => e.Attribute("name")!.Value, e => e.Element("value")?.Value);
            foreach (var key in new[] { "Setup.Platform.Action", "Setup.Printing.Action", "Setup.Close", "Setup.GuidanceCompleteFailed" }
                         .Concat(new[] { "Label", "PlatformTitle", "PlatformNote", "PlatformDone", "PlatformsDone", "FirstOrder", "PrinterTitle", "PrinterLater", "PrinterNote", "Done" }.Select(k => "Dashboard.Start." + k)))
                Assert.False(string.IsNullOrWhiteSpace(texts.GetValueOrDefault(key)), $"{key} is missing for {culture}.");
        }
    }

    private static PlatformConnection LinkConnection() => new()
    {
        Platform = FoodPlatform.Yemeksepeti, StoreId = "wasla-visual", EncryptedApiKey = string.Empty, EncryptedApiSecret = string.Empty, IsActive = true
    };

    /// <summary>A business whose Owners are past the guided setup, with the given connection and one device last seen then.</summary>
    private static async Task<TenantVisualWebHost> StartAsync(PlatformConnection? platform, DateTime? deviceSeen)
    {
        var host = await TenantVisualWebHost.StartAsync(tenantInSetup: true);
        await TenantAsync(host, async db =>
        {
            await db.TenantOperationalSettings.ExecuteUpdateAsync(set => set.SetProperty(s => s.OperationalMode, TenantOperationalMode.Live), Ct);
            await db.UserGuidedSetupStates.ExecuteUpdateAsync(set => set.SetProperty(s => s.Status, GuidedSetupStatus.Skipped), Ct);
            await db.PlatformConnections.ExecuteDeleteAsync(Ct);
            if (platform is not null)
                db.PlatformConnections.Add(platform);
            await db.SaveChangesAsync(Ct);
        });
        if (deviceSeen is null)
            await RemoveDevicesAsync(host);
        else
            await CentralAsync(host, db => db.PrintBridgeDevices.ExecuteUpdateAsync(set => set.SetProperty(d => d.LastSeenAt, deviceSeen), Ct));
        return host;
    }

    private static Task RemoveDevicesAsync(TenantVisualWebHost host) =>
        CentralAsync(host, db => db.PrintBridgeDevices.ExecuteDeleteAsync(Ct));

    private static async Task CentralAsync(TenantVisualWebHost host, Func<CentralDbContext, Task> change)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await change(scope.ServiceProvider.GetRequiredService<CentralDbContext>());
    }

    private static async Task TenantAsync(TenantVisualWebHost host, Func<TenantDbContext, Task> change)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct);
        await change(db);
    }

    private static async Task<HttpClient> SignInAsync(TenantVisualWebHost host, string? role = null)
    {
        var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = host.BaseAddress };
        (await client.GetAsync(TenantVisualWebHost.SignInPath + (role is null ? "" : "?as=" + role), Ct)).EnsureSuccessStatusCode();
        return client;
    }

    private static async Task<string> DashboardAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/dashboard", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    private static string Steps(string html)
    {
        var start = html.IndexOf("<section class=\"wasla-dash-card wasla-dash-start\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Panel has no start steps.");
        return html[start..html.IndexOf("</section>", start, StringComparison.Ordinal)];
    }

    private static string[] StepTexts(string steps) =>
        Regex.Matches(steps, "<li .*?</li>", RegexOptions.Singleline)
            .Select(step => Regex.Replace(Regex.Replace(WebUtility.HtmlDecode(step.Value), "<[^>]+>", " "), @"\s+", " ").Trim())
            .ToArray();

    private static string Read(params string[] segments) => File.ReadAllText(RepositoryFile(segments));

    private static string RepositoryFile(params string[] segments) => Admin.TenantOperationsRulesTests.RepoFile(segments);
}
