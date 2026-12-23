using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Wasla.Domain.Entities.TenantDb;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-301 Order settings through the populated tenant application (<see cref="TenantVisualWebHost"/>: real controllers,
/// views, role policies and Infrastructure services on fake SQLite data). The first paint already shows the saved
/// order-flow settings: the switches and the "not yet, still in setup" notes; the receipt row reports the saved choice
/// and only the Owner, who may open Receipt and printer settings, gets the link. Order intake is not a setting (WAS-343):
/// its row says that a connected platform always delivers its orders, and leads to Store status only where the user may
/// open it.
/// </summary>
public sealed class OrderSettingsPageWebTests
{
    [Fact]
    public async Task TheOwner_SeesTheSavedSettings_AndTheLinkToReceiptSettings()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        var html = await PageAsync(host, null, ct);

        // Seeded: Auto Approve off, receipts when an order is approved, the tenant Live.
        Assert.False(Checked(html, "autoApproveToggle"));
        Assert.True(Hidden(html, "autoApprovePendingSetup"));
        Assert.True(Hidden(html, "receiptAutomationPendingSetup"));
        Assert.Contains(string.Format(Resource("tr-TR", "Settings.AutomaticReceipt.Current"), Resource("tr-TR", "Settings.ReceiptCreation.OnAccepted")),
            WebUtility.HtmlDecode(html), StringComparison.Ordinal);

        Assert.Matches("<a class=\"wasla-btn wasla-settings-link\" href=\"/settings/receipt-printer\">", html);
        Assert.DoesNotContain(Resource("tr-TR", "Settings.AutomaticReceipt.OwnerOnly"), WebUtility.HtmlDecode(html), StringComparison.Ordinal);

        // Order intake has no switch: the row says how to stop orders. The Store status gate is closed here, so no link.
        var text = WebUtility.HtmlDecode(html);
        Assert.Contains("data-order-intake-row", html, StringComparison.Ordinal);
        Assert.Contains(Resource("tr-TR", "Settings.OrderIntake.Description"), text, StringComparison.Ordinal);
        Assert.DoesNotContain("data-order-intake-store-status", html, StringComparison.Ordinal);
        Assert.DoesNotContain("sync-settings", html, StringComparison.Ordinal);
        // The scope of each group is named.
        Assert.Contains(Resource("tr-TR", "Settings.Scope.Restaurant"), text, StringComparison.Ordinal);
        Assert.Contains(Resource("tr-TR", "Settings.Scope.OnlyYou"), text, StringComparison.Ordinal);
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task TheManager_ReadsWhoChangesReceiptSettings_InsteadOfALink()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        var html = await PageAsync(host, "manager", ct);

        Assert.DoesNotContain("/settings/receipt-printer", html, StringComparison.Ordinal);
        Assert.Contains(Resource("tr-TR", "Settings.AutomaticReceipt.OwnerOnly"), WebUtility.HtmlDecode(html), StringComparison.Ordinal);
        // The same order flow and the same personal row as the Owner's.
        Assert.Contains("data-order-intake-row", html, StringComparison.Ordinal);
        Assert.Contains("data-order-action-preference", html, StringComparison.Ordinal);
        Assert.Null(host.ServerErrors);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("manager")]
    public async Task WhereStoreStatusIsOpen_TheOrderIntakeRowLeadsToIt(string? signInAs)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(configuration: new Dictionary<string, string?>
        {
            ["Wasla:PlatformManagement:Enabled"] = "true",
            ["Wasla:PlatformManagement:TenantIds:0"] = TenantVisualWebHost.TenantId.ToString()
        });
        var html = await PageAsync(host, signInAs, ct);

        var row = Regex.Match(html, "<div class=\"wasla-settings-row\" data-order-intake-row>[\\s\\S]*?</a>").Value;
        Assert.Contains("href=\"/platform-management\"", row, StringComparison.Ordinal);
        Assert.Contains(Resource("tr-TR", "Layout.PlatformManagement"), WebUtility.HtmlDecode(row), StringComparison.Ordinal);
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task ATenantInSetup_IsPaintedBeforeAnyScriptRuns()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(tenantInSetup: true, seed: (db, _) =>
        {
            var settings = db.Set<TenantOperationalSettings>().Single();
            settings.AutoApproveNewOrders = true;
            settings.AutoPrintReceiptOnAutoApprove = false;
        });
        var html = await PageAsync(host, null, ct);

        Assert.True(Checked(html, "autoApproveToggle"));
        // Saved on, not running until setup ends: the note explains and the switch stays a normal control.
        Assert.False(Hidden(html, "autoApprovePendingSetup"));
        // Receipts only on demand: nothing automatic to wait for.
        Assert.True(Hidden(html, "receiptAutomationPendingSetup"));
        Assert.Contains(string.Format(Resource("tr-TR", "Settings.AutomaticReceipt.Current"), Resource("tr-TR", "Settings.ReceiptCreation.Manual")),
            WebUtility.HtmlDecode(html), StringComparison.Ordinal);
        Assert.DoesNotMatch("id=\"autoApproveToggle\"[^>]*disabled", html);
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task OtherRoles_DoNotGetThePage()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        using var client = Client(host);
        (await client.GetAsync(TenantVisualWebHost.SignInPath + "?as=kitchen", ct)).EnsureSuccessStatusCode();

        using var response = await client.GetAsync("/settings/orders", ct);

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("data-order-intake-row", await response.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
    }

    private static HttpClient Client(TenantVisualWebHost host) =>
        new(new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true, AllowAutoRedirect = false })
        {
            BaseAddress = host.BaseAddress
        };

    private static async Task<string> PageAsync(TenantVisualWebHost host, string? signInAs, CancellationToken ct)
    {
        using var client = Client(host);
        (await client.GetAsync(signInAs is null ? TenantVisualWebHost.SignInPath : $"{TenantVisualWebHost.SignInPath}?as={signInAs}", ct)).EnsureSuccessStatusCode();
        using var response = await client.GetAsync("/settings/orders", ct);
        var html = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"HTTP {(int)response.StatusCode}; {host.ServerErrors}");
        return html;
    }

    private static string Tag(string html, string id)
    {
        var match = Regex.Match(html, $"<[a-z]+ [^>]*id=\"{id}\"[^>]*>");
        Assert.True(match.Success, $"#{id} is missing");
        return match.Value;
    }

    private static bool Checked(string html, string id) => Regex.IsMatch(Tag(html, id), "\\schecked=\"checked\"");

    private static bool Hidden(string html, string id) => Regex.IsMatch(Tag(html, id), "\\shidden=\"hidden\"");

    private static string Resource(string culture, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .Where(element => element.Attribute("name")?.Value == key)
            .Select(element => element.Element("value")?.Value)
            .SingleOrDefault() ?? $"[missing {key} in {culture}]";
}
