using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Localization;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The Platform Connections list and edit page through the real tenant application (<see cref="TenantSessionWebHost"/>)
/// (WAS-321, WAS-323): each connection's state derived on the server and shown in words, the time in the page culture
/// instead of a raw UTC string, Connect only for a platform Wasla supports and the tenant has not connected, no switch or
/// failure count on the list, and on the edit page the localized Trendyol GO labels without the header name.
/// </summary>
public sealed class PlatformConnectionListWebTests : IAsyncLifetime
{
    private static readonly DateTime SyncedUtc = new(2026, 12, 18, 9, 5, 0, DateTimeKind.Utc); // 12:05 in Türkiye

    private TenantSessionWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantSessionWebHost.StartAsync();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public async Task AReadyConnection_ShowsItsStateAndLocalSyncTime_AndOnlyTheOtherPlatformCanBeConnected(string culture)
    {
        var id = Seed(FoodPlatform.TrendyolYemek, "TY-STORE-1", c => c.LastSuccessfulSync = SyncedUtc);
        using var owner = await OwnerAsync(culture);

        var html = await HtmlAsync(owner, "/platform-connections");
        var row = Between(html, $"data-connection-id=\"{id}\"", "</li>");

        Assert.Contains("data-pc-state=\"Ready\"", html);
        // The platform's logo from the shared badge, decorative beside its written name.
        Assert.Contains("<span class=\"wasla-pc-logo\" aria-hidden=\"true\">", row);
        Assert.Contains("/images/platforms/uber-eats-trendyol-go-square.svg", row);
        Assert.Contains(Encoded(culture, "PlatformConnections.Status.Ready"), row);
        Assert.Contains(Encoded(culture, "Orders.PlatformTrendyolGo"), row);
        Assert.Contains("TY-STORE-1", row);
        Assert.Contains(Encoded(culture, "PlatformConnections.Time.LastSync"), row);
        // Local time in the page culture inside <time>, not the stored UTC value as "u".
        Assert.Contains("<time datetime=\"2026-12-18T09:05:00.0000000Z\"", row);
        Assert.Contains("12:05", row);
        Assert.DoesNotContain("2026-12-18 09:05:00Z", html);
        Assert.Contains($"href=\"/platform-connections/{id}/edit\"", row);
        Assert.Contains(Encoded(culture, "PlatformConnections.Edit"), row);

        // No switch and no failure counter on the list any more.
        Assert.DoesNotContain("pc-active-toggle", html);
        Assert.DoesNotContain("role=\"switch\"", html);
        Assert.DoesNotContain(Encoded(culture, "PlatformConnections.ErrorCount"), html);

        // Connect for the platform this tenant has not connected, never for the connected one. Yemeksepeti connects by its
        // link or code on its own page (WAS-328).
        Assert.Contains("href=\"/platform-connections/yemeksepeti\"", html);
        Assert.Contains("/images/platforms/yemeksepeti.svg", html);
        Assert.DoesNotContain("create?platform=TrendyolYemek", html);
        // Platforms Wasla has no code for are never offered.
        foreach (var absent in new[] { "Tıkla Gelsin", "Tikla Gelsin", "Migros" })
        {
            Assert.DoesNotContain(absent, html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(System.Text.Encodings.Web.HtmlEncoder.Default.Encode(absent), html, StringComparison.OrdinalIgnoreCase);
        }
        // The enum identifier is never shown as text.
        Assert.DoesNotMatch(new Regex(">\\s*TrendyolYemek\\s*<"), html);
    }

    [Fact]
    public async Task FailingPausedAndNewConnections_SayWhatIsTrue_AndOnlyTheFailingOneAsksForAFix()
    {
        var failing = Seed(FoodPlatform.TrendyolYemek, "TY-STORE-1", c =>
        {
            c.LastSuccessfulSync = SyncedUtc;
            c.LastSyncAttempt = SyncedUtc.AddMinutes(10);
            c.ConsecutiveFailures = 3;
        });
        var paused = Seed(FoodPlatform.Yemeksepeti, "YS-STORE-1", c => c.IsActive = false);
        using var owner = await OwnerAsync("tr-TR");

        var html = await HtmlAsync(owner, "/platform-connections");

        var failingRow = Between(html, $"data-connection-id=\"{failing}\"", "</li>");
        Assert.Contains("data-pc-state=\"Error\"", failingRow);
        Assert.Contains(Encoded("tr-TR", "PlatformConnections.Status.Error"), failingRow);
        Assert.Contains(Encoded("tr-TR", "PlatformConnections.Sentence.Error"), failingRow);
        Assert.Contains(Encoded("tr-TR", "PlatformConnections.NextStep.Error"), failingRow);
        Assert.Contains(Encoded("tr-TR", "PlatformConnections.Time.LastAttempt"), failingRow);
        Assert.Contains("12:15", failingRow);
        Assert.Contains("wasla-settings-primary", failingRow);
        Assert.Contains(Encoded("tr-TR", "PlatformConnections.FixDetails"), failingRow);
        Assert.DoesNotContain(">3<", failingRow);

        var pausedRow = Between(html, $"data-connection-id=\"{paused}\"", "</li>");
        Assert.Contains("data-pc-state=\"Paused\"", pausedRow);
        Assert.Contains("data-tone=\"neutral\"", pausedRow);
        Assert.Contains(Encoded("tr-TR", "PlatformConnections.Status.Paused"), pausedRow);
        Assert.Contains(Encoded("tr-TR", "PlatformConnections.Edit"), pausedRow);
        Assert.DoesNotContain("wasla-settings-primary", pausedRow);

        // Both platforms are connected: nothing is offered.
        Assert.DoesNotContain("/platform-connections/create", html);
    }

    [Fact]
    public async Task ANewConnection_AwaitsItsFirstSync_WithNoTime()
    {
        var id = Seed(FoodPlatform.TrendyolYemek, "TY-STORE-1");
        using var owner = await OwnerAsync("en-US");

        var row = Between(await HtmlAsync(owner, "/platform-connections"), $"data-connection-id=\"{id}\"", "</li>");

        Assert.Contains("data-pc-state=\"AwaitingFirstSync\"", row);
        Assert.Contains(Encoded("en-US", "PlatformConnections.Status.AwaitingFirstSync"), row);
        Assert.DoesNotContain("<time", row);
    }

    [Fact]
    public async Task WithNoConnection_EverySupportedPlatformCanBeConnected_AndConnectPreselectsIt()
    {
        using var owner = await OwnerAsync("tr-TR");

        var html = await HtmlAsync(owner, "/platform-connections");

        Assert.Contains(Encoded("tr-TR", "PlatformConnections.ConnectableEmptyHint"), html);
        Assert.Contains("href=\"/platform-connections/create?platform=TrendyolYemek\"", html);
        Assert.Contains("href=\"/platform-connections/yemeksepeti\"", html);
        Assert.Contains("data-tour=\"platform-list\"", html);
        Assert.Contains("data-tour=\"platform-connect\"", html);

        var create = await HtmlAsync(owner, "/platform-connections/create?platform=TrendyolYemek");
        Assert.Matches(new Regex("<option[^>]*selected=\"selected\"[^>]*value=\"TrendyolYemek\"|<option[^>]*value=\"TrendyolYemek\"[^>]*selected=\"selected\""), create);
        Assert.Contains(">Trendyol Go by Uber Eats</option>", create);
        // The form never offers Yemeksepeti (WAS-328): it points to the link-or-code page instead.
        Assert.DoesNotContain("value=\"Yemeksepeti\"", create);
        Assert.Contains("href=\"/platform-connections/yemeksepeti\"", create);

        var yemeksepeti = await owner.GetAsync("/platform-connections/create?platform=Yemeksepeti");
        Assert.Equal(HttpStatusCode.Redirect, yemeksepeti.StatusCode);
        Assert.Equal("/platform-connections/yemeksepeti", yemeksepeti.Headers.Location?.OriginalString);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public async Task TheTrendyolEditPage_UsesLocalizedLabels_AsksOnlyForTheStoreAndApiDetails_AndHasTheSwitchAndRemove(string culture)
    {
        var id = Seed(FoodPlatform.TrendyolYemek, "TY-STORE-1", c =>
        {
            c.LastSuccessfulSync = SyncedUtc;
            c.ExecutorEmail = "ops@alpha.test";
            c.SupplierId = "123456";
        });
        using var owner = await OwnerAsync(culture);

        var html = await HtmlAsync(owner, $"/platform-connections/{id}/edit");

        Assert.Contains(Encoded(culture, "PlatformConnections.SupplierId"), html);
        // The restaurant enters the store and API details only: Wasla names its own executor address to Trendyol.
        var fields = Regex.Matches(Between(html, "id=\"platformConnectionEditForm\"", "</form>"), "name=\"([^\"]+)\"")
            .Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "ApiKey", "ApiSecret", "Platform", "StoreId", "SupplierId", "__RequestVerificationToken" }, fields);
        Assert.DoesNotContain("x-executor-user", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Supplier Id", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Executor Email", html, StringComparison.OrdinalIgnoreCase);

        // Order intake has no switch (WAS-343): its group says that the platform's orders always arrive, and the row leads
        // to Store status, which every Orders restaurant has for Trendyol GO.
        var form = Between(html, "id=\"platformConnectionEditForm\"", "</form>");
        Assert.Contains(Encoded(culture, "Settings.OrderIntake.Title"), form);
        Assert.Contains(Encoded(culture, "Settings.OrderIntake.Description"), form);
        Assert.DoesNotContain("role=\"switch\"", html);
        Assert.Contains("data-order-intake-store-status", html);
        Assert.Contains("name=\"__RequestVerificationToken\"", form);
        Assert.Contains(Encoded(culture, "PlatformConnections.Status.Ready"), html);
        Assert.Contains($"data-connection-remove=\"{id}\"", html);
    }

    [Theory]
    [InlineData("tr-TR", "Platform bağlantıları")]
    [InlineData("en-US", "Platform connections")]
    [InlineData("ar-SA", "اتصالات المنصات")]
    [InlineData("ru-RU", "Подключения к платформам")]
    public async Task ThePageTitle_IsInSentenceCase_OnTheListAndTheEditPagesBackLink(string culture, string title)
    {
        var id = Seed(FoodPlatform.TrendyolYemek, "TY-STORE-1");
        using var owner = await OwnerAsync(culture);
        var encoded = System.Text.Encodings.Web.HtmlEncoder.Default.Encode(title);

        Assert.Contains($">{encoded}</h1>", await HtmlAsync(owner, "/platform-connections"));
        Assert.Contains($"<span>{encoded}</span>", await HtmlAsync(owner, $"/platform-connections/{id}/edit"));
        Assert.Contains($"<span>{encoded}</span>", await HtmlAsync(owner, "/platform-connections/create"));
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public async Task TheHelpPagesPlatformSteps_UseTheFormsFieldNames_AndTheListsConnectButton(string culture)
    {
        using var owner = await OwnerAsync(culture);

        var html = await HtmlAsync(owner, "/help");
        var platforms = Between(html, "id=\"help-trendyol\"", "id=\"help-platform-manage\"");

        foreach (var retired in new[] { "Supplier Id", "Executor email", "Executor Email", "x-executor-user" })
            Assert.DoesNotContain(retired, platforms, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Encoded(culture, "PlatformConnections.Connect"), platforms);
        // Each platform's action leads where its first step says: the Platform connections list.
        var trendyol = Between(html, "id=\"help-trendyol\"", "</article>");
        var yemeksepeti = Between(html, "id=\"help-yemeksepeti\"", "</article>");
        foreach (var topic in new[] { trendyol, yemeksepeti })
        {
            Assert.Contains("href=\"/platform-connections\"", topic);
            Assert.Contains(Encoded(culture, "Help.Action.OpenPlatformConnections"), topic);
            Assert.DoesNotContain("/platform-connections/create", topic);
        }
        Assert.DoesNotContain(Encoded(culture, "PlatformConnections.Create") + "&quot;", platforms);
        // The steps name the fields as the form labels them.
        var text = WebUtility.HtmlDecode(platforms);
        Assert.Contains(WebUtility.HtmlDecode(Encoded(culture, "PlatformConnections.SupplierId")), text, StringComparison.CurrentCultureIgnoreCase);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public async Task TheHelpPagesManageSection_ExplainsTheStates_EditAndRemove_AsTheScreensNameThem(string culture)
    {
        using var owner = await OwnerAsync(culture);

        var section = Between(await HtmlAsync(owner, "/help"), "id=\"help-platform-manage\"", "</article>");

        foreach (var key in new[]
                 {
                     "PlatformConnections.Status.Ready", "PlatformConnections.Status.Error", "PlatformConnections.Status.Paused",
                     "PlatformConnections.Status.AwaitingFirstSync", "PlatformConnections.FixDetails", "PlatformConnections.Edit",
                     "PlatformConnections.Status.AwaitingApproval", "PlatformConnections.Status.AwaitingFirstOrder",
                     "PlatformConnections.Remove"
                 })
            Assert.Contains(Encoded(culture, key), section);
        // The old table's column is gone, and every placeholder is filled.
        Assert.DoesNotContain(Encoded(culture, "PlatformConnections.LastSuccessfulSync"), section);
        Assert.DoesNotContain("UTC", section);
        Assert.DoesNotMatch(new Regex("\\{[0-9]\\}"), section);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public async Task TheSidebar_NamesThePageAsItsTitleDoes(string culture)
    {
        using var owner = await OwnerAsync(culture);

        Assert.Contains($"<span class=\"nav-text\">{Encoded(culture, "PlatformConnections.Title")}</span>", await HtmlAsync(owner, "/platform-connections"));
    }

    private async Task<TenantSessionClient> OwnerAsync(string culture)
    {
        _host.SeedUser(_host.AlphaId, "owner@alpha.test", Wasla.Domain.Enums.UserRole.Owner);
        var client = _host.Client(TenantSessionWebHost.AlphaHost);
        client.Cookies[CookieRequestCultureProvider.DefaultCookieName] =
            Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)));
        await client.LoginAsync("owner@alpha.test");
        return client;
    }

    private Guid Seed(FoodPlatform platform, string storeId, Action<PlatformConnection>? change = null)
    {
        var connection = new PlatformConnection
        {
            Platform = platform,
            StoreId = storeId,
            EncryptedApiKey = "stored-key",
            EncryptedApiSecret = "stored-secret",
            EncryptionKeyVersion = 1,
            IsActive = true,
            CreatedAt = DateTime.UtcNow.AddDays(-3),
            UpdatedAt = DateTime.UtcNow.AddDays(-3)
        };
        change?.Invoke(connection);
        _host.Tenants.Seed(_host.AlphaId, db => db.PlatformConnections.Add(connection));
        return connection.Id;
    }

    private static async Task<string> HtmlAsync(TenantSessionClient client, string path)
    {
        var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    private static string Between(string html, string start, string end)
    {
        var from = html.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"{start} is not on the page.");
        var to = html.IndexOf(end, from, StringComparison.Ordinal);
        Assert.True(to > from, $"{end} does not follow {start}.");
        return html[from..to];
    }

    /// <summary>A resource value as Razor writes it into the page (HTML-encoded).</summary>
    private static string Encoded(string culture, string key) =>
        System.Text.Encodings.Web.HtmlEncoder.Default.Encode(
            XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
                .Root!
                .Elements("data")
                .Where(element => element.Attribute("name")?.Value == key)
                .Select(element => element.Element("value")?.Value)
                .SingleOrDefault() ?? $"[missing {key} in {culture}]");
}
