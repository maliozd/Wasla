using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Orders;
using Wasla.Web.Areas.Tenant.Controllers;
using Wasla.Web.Security;

namespace Wasla.UnitTests.Web;

/// <summary>Help and guides: its topics per role, its action links and its place in the sidebar.</summary>
public sealed class HelpPageTests
{
    private static readonly string[] Everybody =
        ["help-live-screen", "help-prepare", "help-courier-pickup", "help-delivered", "help-delivered-window", "help-order-history", "help-troubleshooting"];

    private static readonly string[] OrderActions = ["help-approve", "help-ready"];

    private static readonly string[] OwnerOnly =
    [
        "help-trendyol", "help-yemeksepeti", "help-platform-manage", "help-platform-orders", "help-platform-secrets", "help-platform-problems",
        "help-print-bridge", "help-print-bridge-devices", "help-printer", "help-test-print"
    ];

    /// <summary>
    /// WAS-291, over HTTP with the real policies: each role reads the topics of what it may open or do, the table of
    /// contents names exactly those, and no group is empty. Store status is offered only while that page is open to the
    /// tenant (<c>IPlatformManagementGate</c>).
    /// </summary>
    [Theory]
    [InlineData("owner", true)]
    [InlineData("owner", false)]
    [InlineData("manager", true)]
    [InlineData("manager", false)]
    [InlineData("kitchen", true)]
    [InlineData("kitchen", false)]
    [InlineData("cashier", true)]
    [InlineData("cashier", false)]
    [InlineData("viewer", true)]
    [InlineData("viewer", false)]
    public async Task EachRole_ReadsTheTopicsOfWhatItMayDo_AndTheContentsMatchThem(string role, bool storeStatusOpen)
    {
        var html = await HelpAsync(role, storeStatusOpen, "tr-TR");
        var texts = Texts("tr-TR");
        string[] expected = [.. Everybody, .. role == "viewer" ? [] : OrderActions, .. role == "owner" ? OwnerOnly : []];

        var topics = Ids(html, "<article id=\"(help-[a-z-]+)\"");
        var groups = Ids(html, "<section id=\"(help-[a-z-]+)\"");
        Assert.Equal(expected.Order(), topics.Order());
        Assert.Equal(role == "owner" ? ["help-platforms", "help-printing", "help-orders", "help-support"] : ["help-orders", "help-support"], groups);
        // In page order: every entry leads to a place on the page, and every place has its entry.
        Assert.Equal(Ids(html, "<(?:article|section) id=\"(help-[a-z-]+)\""), Ids(html, "<a href=\"#(help-[a-z-]+)\""));
        foreach (Match section in Regex.Matches(html, "<section id=\"help-[a-z-]+\".*?</section>", RegexOptions.Singleline))
            Assert.Contains("<article", section.Value, StringComparison.Ordinal);

        // The steps inside a shared topic follow the role too.
        var acts = role != "viewer";
        Assert.Equal(acts, html.Contains(Text(texts, "Help.CourierPickup.Own", "Orders.HandToCourier", "Layout.Orders", "Layout.LiveScreen"), StringComparison.Ordinal));
        Assert.Equal(acts, html.Contains(Text(texts, "Help.Prepare.Step", "Orders.MarkReady"), StringComparison.Ordinal));
        Assert.Equal(!acts, html.Contains(texts["Help.Delivered.ReadOnly"], StringComparison.Ordinal));
        Assert.Equal(role == "owner", html.Contains(texts["Help.Troubleshooting.NoPrint"], StringComparison.Ordinal));
        Assert.Equal(role != "owner", html.Contains(texts["Help.Troubleshooting.NoPrintOther"], StringComparison.Ordinal));

        // Links lead only to pages this role may open.
        var help = html[html.IndexOf("class=\"wasla-help\"", StringComparison.Ordinal)..];
        var links = Ids(help, "class=\"btn btn-sm btn-outline-primary\" href=\"([^\"]+)\"").Distinct().Order().ToArray();
        string[] shared = ["/orders", "/orders/live-display"];
        string[] owner = ["/platform-connections", "/print-bridge/devices", "/print-bridge/setup", "/settings/receipt-printer", .. storeStatusOpen ? ["/platform-management"] : Array.Empty<string>()];
        Assert.Equal((role == "owner" ? [.. shared, .. owner] : shared).Order(), links);
        Assert.Equal(role == "owner" && storeStatusOpen, html.Contains(Text(texts, "Help.PlatformOrders.StopStoreStatus", "Layout.PlatformManagement"), StringComparison.Ordinal));
        Assert.Equal(role == "owner" && !storeStatusOpen, html.Contains(texts["Help.PlatformOrders.Stop"], StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public async Task EveryLanguage_FillsEveryTextOfTheOwnersHelp(string culture)
    {
        var html = await HelpAsync("owner", storeStatusOpen: true, culture);

        var help = html[html.IndexOf("class=\"wasla-help\"", StringComparison.Ordinal)..];
        Assert.DoesNotMatch(@"\{\d\}", help);
        Assert.DoesNotMatch(@">\s*(Help|PlatformConnections|Orders|Layout)\.[A-Z]", help);
        Assert.Contains(LiveScreenVisibility.RecentDeliveredWindow.TotalMinutes.ToString("0"), help, StringComparison.Ordinal);
    }

    private static async Task<string> HelpAsync(string role, bool storeStatusOpen, string culture)
    {
        await using var host = await TenantVisualWebHost.StartAsync(configureServices: services =>
        {
            services.RemoveAll<IPlatformManagementGate>();
            services.AddSingleton<IPlatformManagementGate>(new FixedGate(storeStatusOpen));
        });
        using var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false }) { BaseAddress = host.BaseAddress };
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(culture);
        (await client.GetAsync($"{TenantVisualWebHost.SignInPath}?as={role}", TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
        var html = WebUtility.HtmlDecode(await client.GetStringAsync("/help", TestContext.Current.CancellationToken));
        Assert.Null(host.ServerErrors);
        return html;
    }

    private static string[] Ids(string html, string pattern) => Regex.Matches(html, pattern).Select(m => m.Groups[1].Value).ToArray();

    private static string Text(IReadOnlyDictionary<string, string> texts, string key, params string[] labels) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture, texts[key], labels.Select(object (l) => texts[l]).ToArray());

    private static Dictionary<string, string> Texts(string culture) =>
        XDocument.Load(Admin.TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!.Elements("data").ToDictionary(e => e.Attribute("name")!.Value, e => e.Element("value")!.Value);

    private sealed class FixedGate(bool open) : IPlatformManagementGate
    {
        public Task<IReadOnlyList<Guid>> ListTenantsAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<PlatformManagementTenantAccess> CheckTenantAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(open ? PlatformManagementTenantAccess.Allowed : PlatformManagementTenantAccess.NotOrdersTenant);

        public Task<PlatformManagementTenantAccess> CheckUseAsync(Guid tenantId, CancellationToken ct) => CheckTenantAsync(tenantId, ct);
    }

    [Fact]
    public void HelpNavigation_IsInTheSidebarFoot_ForEveryTenantRole()
    {
        var footer = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_TenantSidebarFooter.cshtml");
        var controller = typeof(HelpController).GetCustomAttribute<AuthorizeAttribute>()!;

        // Every tenant role has CanViewOrders, so every role sees Help in the sidebar's fixed foot.
        Assert.Matches(new Regex(@"@if \(Model\.CanViewOrders\)\s*\{\s*<ul class=""nav flex-column wasla-sidebar-nav-footer"">\s*<li class=""nav-item"">\s*<a class=""nav-link @\(helpActive \? ""active"" : """"\)""[^>]*asp-area=""Tenant"" asp-controller=""Help""", RegexOptions.Singleline), footer);
        Assert.Contains("@L[\"Help.Title\"]", footer, StringComparison.Ordinal);
        Assert.Equal(TenantPolicies.CanViewOrders, controller.Policy);
    }

    private static string Read(params string[] segments) => File.ReadAllText(Admin.TenantOperationsRulesTests.RepoFile(segments)).ReplaceLineEndings("\n");
}
