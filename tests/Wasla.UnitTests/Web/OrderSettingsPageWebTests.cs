using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Wasla.Domain.Entities.TenantDb;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-301 Order settings through the populated tenant application (<see cref="TenantVisualWebHost"/>: real controllers,
/// views, role policies and Infrastructure services on fake SQLite data). The first paint already shows the saved
/// order-flow settings: the switches, the notice while Order Sync is off and the "not yet, still in setup" notes; the
/// receipt row reports the saved choice and only the Owner, who may open Receipt and printer settings, gets the link.
/// </summary>
public sealed class OrderSettingsPageWebTests
{
    [Fact]
    public async Task TheOwner_SeesTheSavedSettings_AndTheLinkToReceiptSettings()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        var html = await PageAsync(host, null, ct);

        // Seeded: sync on, Auto Approve off, receipts when an order is approved, the tenant Live.
        Assert.True(Checked(html, "orderSyncToggle"));
        Assert.False(Checked(html, "autoApproveToggle"));
        Assert.True(Hidden(html, "orderSyncOffNotice"));
        Assert.True(Hidden(html, "autoApprovePendingSetup"));
        Assert.True(Hidden(html, "receiptAutomationPendingSetup"));
        Assert.Contains(string.Format(Resource("tr-TR", "Settings.AutomaticReceipt.Current"), Resource("tr-TR", "Settings.ReceiptCreation.OnAccepted")),
            WebUtility.HtmlDecode(html), StringComparison.Ordinal);

        Assert.Matches("<a class=\"wasla-btn wasla-settings-link\" href=\"/settings/receipt-printer\">", html);
        Assert.DoesNotContain(Resource("tr-TR", "Settings.AutomaticReceipt.OwnerOnly"), WebUtility.HtmlDecode(html), StringComparison.Ordinal);

        // Turning sync off asks first; the scope of each group is named.
        Assert.Matches("id=\"orderSyncToggle\"[^>]*data-confirm-off", html);
        var text = WebUtility.HtmlDecode(html);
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
        Assert.True(Checked(html, "orderSyncToggle"));
        Assert.Contains("data-order-action-preference", html, StringComparison.Ordinal);
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task SyncOff_AndATenantInSetup_ArePaintedBeforeAnyScriptRuns()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(tenantInSetup: true, seed: (db, _) =>
        {
            var settings = db.Set<TenantOperationalSettings>().Single();
            settings.OrderSyncEnabled = false;
            settings.AutoApproveNewOrders = true;
            settings.AutoPrintReceiptOnAutoApprove = false;
        });
        var html = await PageAsync(host, null, ct);

        Assert.False(Checked(html, "orderSyncToggle"));
        Assert.False(Hidden(html, "orderSyncOffNotice"));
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
        Assert.DoesNotContain("orderSyncToggle", await response.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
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
