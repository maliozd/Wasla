using System.Net;
using System.Text.RegularExpressions;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;
using static Wasla.UnitTests.PlatformManagement.PlatformCommandTestKit;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The grouped tenant sidebar as each role receives it, through the real tenant pipeline (<see cref="TenantSessionWebHost"/>:
/// tenant resolution, the session cookie, the role policies, <c>TenantNavigationAuthorizationService</c> and the
/// platform management rollout gate, the compiled layout). Groups: Operations, Platforms, Receipt printing and the
/// "Setup and settings" disclosure; Help in the fixed foot. A group without a link the user may open is not rendered,
/// the setup group is closed unless the current page is one of its links, the current link alone carries
/// <c>aria-current="page"</c>, and every signed-in user has exactly one Logout. The browser behaviour (collapsed rail,
/// drawer, keyboard, themes) is in <see cref="TenantAccessibleNamesBrowserTests"/> and <see cref="TenantDarkModeBrowserTests"/>.
/// </summary>
public sealed partial class TenantSidebarNavigationWebTests
{
    private static readonly Guid ConnectionId = Guid.Parse("5ade0000-0000-4000-8000-0000000000a1");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Operations = ["/dashboard", "/orders", "/orders/live-display", "/reports"];
    private static readonly string[] Platforms = ["/platform-management", "/platform-management/menu"];
    private static readonly string[] ReceiptPrinting = ["/print-bridge/devices", "/print-bridge/setup", "/settings/receipt-printer"];
    private static readonly string[] Setup = ["/platform-connections", "/branches", "/settings/users", "/settings/orders", "/settings/account"];

    public static TheoryData<UserRole, bool> RolesAndGate()
    {
        var data = new TheoryData<UserRole, bool>();
        foreach (var role in new[] { UserRole.Owner, UserRole.Manager, UserRole.Kitchen, UserRole.Cashier, UserRole.Viewer })
            foreach (var gateOpen in new[] { true, false })
                data.Add(role, gateOpen);
        return data;
    }

    [Theory]
    [MemberData(nameof(RolesAndGate))]
    public async Task EachRole_SeesItsLinksInTheirGroups_AndNoEmptyGroup(UserRole role, bool gateOpen)
    {
        await using var web = await StartAsync(gateOpen);
        using var user = await SignInAsync(web, role);

        var sidebar = Sidebar(await PageAsync(web, user, "/help"));

        var expected = new Dictionary<string, string[]>();
        var reportsRole = role is UserRole.Owner or UserRole.Manager or UserRole.Viewer;
        expected["operations"] = reportsRole ? Operations : ["/orders", "/orders/live-display"];
        if (gateOpen && role is UserRole.Owner or UserRole.Manager)
            expected["platforms"] = Platforms;
        // Every role reaches its own Account settings from the same "Setup and settings" link as the Owner (WAS-301).
        if (role == UserRole.Owner)
        {
            expected["receipt-printing"] = ReceiptPrinting;
            expected["setup"] = Setup;
        }
        else if (role == UserRole.Manager)
        {
            expected["setup"] = ["/settings/orders", "/settings/account"];
        }
        else
        {
            expected["setup"] = ["/settings/account"];
        }

        Assert.Equal(expected.Keys, sidebar.Groups.Keys);
        foreach (var (group, links) in expected)
            Assert.Equal(links, sidebar.Groups[group].Links);

        // Help and guides sits in the fixed foot for every role.
        Assert.Equal(["/help"], sidebar.FooterLinks);
        Assert.Equal("/help", Assert.Single(sidebar.CurrentLinks));

        // Exactly one Logout: last in "Setup and settings" when the user has that group, otherwise in the foot.
        Assert.Equal(1, LogoutForm().Matches(sidebar.Html).Count);
        if (expected.ContainsKey("setup"))
        {
            var setup = sidebar.Groups["setup"].Html;
            Assert.True(sidebar.Groups["setup"].HasLogout, "Logout is not in the setup group.");
            Assert.True(LogoutForm().Match(setup).Index > NavLink().Matches(setup)[^1].Index, "Logout is not the last item of the setup group.");
            // On a page outside the group it starts closed.
            Assert.Equal("false", sidebar.SetupExpanded);
            Assert.True(sidebar.SetupHidden, "The setup list is not hidden while the group is closed.");
        }
        else
        {
            Assert.Null(sidebar.SetupExpanded);
            Assert.Contains("class=\"wasla-sidebar-settings\"", sidebar.Footer, StringComparison.Ordinal);
            Assert.Matches(LogoutForm(), sidebar.Footer);
        }
    }

    public static TheoryData<UserRole, string, string> SetupPages() => new()
    {
        { UserRole.Owner, "/platform-connections", "/platform-connections" },
        { UserRole.Owner, "/platform-connections/create", "/platform-connections" },
        // A connection's details.
        { UserRole.Owner, $"/platform-connections/{ConnectionId}/edit", "/platform-connections" },
        { UserRole.Owner, "/branches", "/branches" },
        { UserRole.Owner, "/settings/users", "/settings/users" },
        { UserRole.Owner, "/settings/users/create", "/settings/users" },
        { UserRole.Owner, "/settings/orders", "/settings/orders" },
        { UserRole.Owner, "/settings/account", "/settings/account" },
        { UserRole.Manager, "/settings/orders", "/settings/orders" },
        { UserRole.Manager, "/settings/account", "/settings/account" },
        { UserRole.Kitchen, "/settings/account", "/settings/account" },
        { UserRole.Cashier, "/settings/account", "/settings/account" },
        { UserRole.Viewer, "/settings/account", "/settings/account" }
    };

    [Theory]
    [MemberData(nameof(SetupPages))]
    public async Task OpeningASetupPageDirectly_OpensTheGroup_AndMarksItsLinkCurrent(UserRole role, string page, string link)
    {
        await using var web = await StartAsync(gateOpen: true);
        using var user = await SignInAsync(web, role);

        var sidebar = Sidebar(await PageAsync(web, user, page));

        Assert.Equal("true", sidebar.SetupExpanded);
        Assert.False(sidebar.SetupHidden, $"{page}: the setup list is hidden while one of its pages is open.");
        Assert.Equal(link, Assert.Single(sidebar.CurrentLinks));
        Assert.Contains(link, sidebar.Groups["setup"].Links);
    }

    // With store and menu management's rollout gate closed, the owner still opens Platform connections and a connection's
    // details, marked current in "Setup and settings", while Store status and Menu and products are neither shown nor open.
    [Fact]
    public async Task PlatformConnections_StayOpenToTheOwner_WhileTheRolloutGateIsClosed()
    {
        await using var web = await StartAsync(gateOpen: false);
        using var owner = await SignInAsync(web, UserRole.Owner);

        foreach (var page in new[] { "/platform-connections", $"/platform-connections/{ConnectionId}/edit" })
        {
            var sidebar = Sidebar(await PageAsync(web, owner, page));
            Assert.Equal("/platform-connections", Assert.Single(sidebar.CurrentLinks));
            Assert.Equal("/platform-connections", sidebar.Groups["setup"].Links[0]);
            Assert.Equal("true", sidebar.SetupExpanded);
            Assert.False(sidebar.Groups.ContainsKey("platforms"), $"{page}: Store status is shown with the rollout gate closed.");
        }

        foreach (var page in Platforms)
        {
            var response = await owner.GetAsync(page);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    // Not /dashboard: its figures use a decimal Sum that this host's SQLite cannot run (Reports uses the same rule).
    public static TheoryData<string, string> OtherPages() => new()
    {
        { "/orders", "/orders" },
        { "/reports", "/reports" },
        { "/platform-management", "/platform-management" },
        // "Menu and products": its entry, and a connection's menu, which the branch card's "Open the product menu" opens.
        { "/platform-management/menu", "/platform-management/menu" },
        { "/platform-management/menu?refresh=true", "/platform-management/menu" },
        { $"/platform-management/connections/{ConnectionId}/menu", "/platform-management/menu" },
        { $"/platform-management/connections/{ConnectionId}/menu?refresh=true", "/platform-management/menu" },
        { "/print-bridge/devices", "/print-bridge/devices" },
        { "/print-bridge/setup", "/print-bridge/setup" },
        { "/settings/receipt-printer", "/settings/receipt-printer" }
    };

    [Theory]
    [MemberData(nameof(OtherPages))]
    public async Task APageOutsideTheSetupGroup_MarksItsOwnLinkCurrent_AndLeavesTheGroupClosed(string page, string link)
    {
        await using var web = await StartAsync(gateOpen: true);
        using var owner = await SignInAsync(web, UserRole.Owner);

        var sidebar = Sidebar(await PageAsync(web, owner, page));

        Assert.Equal(link, Assert.Single(sidebar.CurrentLinks));
        Assert.Equal("false", sidebar.SetupExpanded);
        Assert.True(sidebar.SetupHidden, $"{page}: the setup list is shown although none of its pages is open.");
    }

    [Fact]
    public async Task TheSetupToggle_IsADisclosureButton_ThatNamesTheListItControls()
    {
        await using var web = await StartAsync(gateOpen: true);
        using var owner = await SignInAsync(web, UserRole.Owner);

        var sidebar = Sidebar(await PageAsync(web, owner, "/orders"));
        var toggle = SetupToggle().Match(sidebar.Html);

        Assert.True(toggle.Success, "No setup toggle.");
        Assert.Contains("type=\"button\"", toggle.Value, StringComparison.Ordinal);
        Assert.Contains("aria-controls=\"tenantSetupNav\"", toggle.Value, StringComparison.Ordinal);
        Assert.Matches(new Regex("<ul[^>]*id=\"tenantSetupNav\"[^>]*aria-labelledby=\"tenantSetupNavToggle\""), sidebar.Html);
        // Each group heading names its list.
        foreach (var id in new[] { "tenantNavGroupOperations", "tenantNavGroupReceiptPrinting" })
            Assert.Matches(new Regex($"id=\"{id}\"[^<]*</span>\\s*<ul[^>]*aria-labelledby=\"{id}\""), sidebar.Html);
        // Store status and Menu and products are two links of their own under Operations, without a heading.
        Assert.Equal(["operations", "platforms", "receipt-printing", "setup"], sidebar.Groups.Keys);
        Assert.DoesNotContain("wasla-sidebar-group__label", sidebar.Groups["platforms"].Html, StringComparison.Ordinal);
        Assert.DoesNotContain("aria-labelledby", sidebar.Groups["platforms"].Html, StringComparison.Ordinal);
        Assert.DoesNotContain("tenantNavGroupPlatforms", sidebar.Html, StringComparison.Ordinal);
        // The old settings dropdown and the Print Bridge parent link are gone.
        Assert.DoesNotContain("tenantSettingsMenu", sidebar.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-bs-toggle=\"dropdown\" data-bs-auto-close=\"true\" aria-expanded=\"false\" aria-haspopup", sidebar.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("wasla-sidebar-nav-sub", sidebar.Html, StringComparison.Ordinal);
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------

    private sealed record Group(IReadOnlyList<string> Links, bool HasLogout, string Html);

    private sealed record SidebarView(
        string Html,
        IReadOnlyDictionary<string, Group> Groups,
        IReadOnlyList<string> FooterLinks,
        IReadOnlyList<string> CurrentLinks,
        string Footer,
        string? SetupExpanded,
        bool SetupHidden);

    /// <summary>The rendered sidebar: its groups in order with their link targets, the foot, and the setup group's state.</summary>
    private static SidebarView Sidebar(string page)
    {
        var start = page.IndexOf("<aside class=\"app-sidebar\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "No tenant sidebar on the page.");
        var html = page[start..(page.IndexOf("</aside>", start, StringComparison.Ordinal) + "</aside>".Length)];
        var mainEnd = html.IndexOf("<div class=\"wasla-sidebar-bottom\">", StringComparison.Ordinal);
        Assert.True(mainEnd > 0, "No sidebar foot.");
        var main = html[..mainEnd];
        var footer = html[mainEnd..];

        var starts = GroupStart().Matches(main).ToList();
        var groups = new Dictionary<string, Group>();
        for (var i = 0; i < starts.Count; i++)
        {
            var end = i + 1 < starts.Count ? starts[i + 1].Index : main.Length;
            var body = main[starts[i].Index..end];
            groups.Add(starts[i].Groups[1].Value, new Group(NavLinks(body), LogoutForm().IsMatch(body), body));
        }

        var current = NavLink().Matches(html)
            .Where(m => m.Value.Contains("aria-current", StringComparison.Ordinal))
            .Select(m =>
            {
                Assert.Contains("aria-current=\"page\"", m.Value, StringComparison.Ordinal);
                Assert.Matches(new Regex("class=\"nav-link active\""), m.Value);
                return Href(m.Value);
            })
            .ToList();
        // No other element of the sidebar claims to be the current page.
        Assert.Equal(current.Count, Regex.Matches(html, "aria-current").Count);

        var toggle = SetupToggle().Match(html);
        var expanded = toggle.Success ? Regex.Match(toggle.Value, "aria-expanded=\"([a-z]+)\"").Groups[1].Value : null;
        var list = Regex.Match(html, "<ul[^>]*id=\"tenantSetupNav\"[^>]*>");
        return new SidebarView(html, groups, NavLinks(footer), current, footer, expanded,
            list.Success && Regex.IsMatch(list.Value, "\\shidden(=\"hidden\")?[\\s>]"));
    }

    private static List<string> NavLinks(string html) => NavLink().Matches(html).Select(m => Href(m.Value)).ToList();

    private static string Href(string tag) => WebUtility.HtmlDecode(Regex.Match(tag, "href=\"([^\"]*)\"").Groups[1].Value);

    [GeneratedRegex("<li class=\"wasla-sidebar-group[^\"]*\" data-wasla-nav-group=\"([a-z-]+)\">")]
    private static partial Regex GroupStart();

    [GeneratedRegex("<a class=\"nav-link[^\"]*\"[^>]*>")]
    private static partial Regex NavLink();

    [GeneratedRegex("<form method=\"post\" action=\"/auth/logout\"")]
    private static partial Regex LogoutForm();

    [GeneratedRegex("<button[^>]*id=\"tenantSetupNavToggle\"[^>]*>")]
    private static partial Regex SetupToggle();

    /// <summary>
    /// A host whose rollout gate admits alpha (or no tenant, with <paramref name="gateOpen"/> false), with one active
    /// Trendyol GO connection in alpha so the menu screen has a connection to show.
    /// </summary>
    private static async Task<Host> StartAsync(bool gateOpen)
    {
        var storage = new TenantSessionStorage();
        try
        {
            var web = await TenantSessionWebHost.StartAsync(
                configuration: new Dictionary<string, string?>
                {
                    ["Wasla:PlatformManagement:Enabled"] = gateOpen ? "true" : "false",
                    ["Wasla:PlatformManagement:TenantIds:0"] = storage.AlphaId.ToString(),
                    // Several sign-ins from one client network in one test.
                    ["AuthenticationRateLimiting:TenantLogin:PermitLimit"] = "10000"
                },
                storage: storage);
            var connection = Connection();
            connection.Id = ConnectionId;
            web.Tenants.Seed(web.AlphaId, db => db.PlatformConnections.Add(connection));
            return new Host(web, storage);
        }
        catch
        {
            storage.Dispose();
            throw;
        }
    }

    /// <summary>The host and the databases it runs on, disposed together.</summary>
    private sealed class Host(TenantSessionWebHost web, TenantSessionStorage storage) : IAsyncDisposable
    {
        public TenantSessionWebHost Web { get; } = web;

        public async ValueTask DisposeAsync()
        {
            await Web.DisposeAsync();
            storage.Dispose();
        }
    }

    private static async Task<TenantSessionClient> SignInAsync(Host host, UserRole role)
    {
        var email = $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@example.test";
        host.Web.SeedUser(host.Web.AlphaId, email, role);
        var client = host.Web.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(email);
        return client;
    }

    private static async Task<string> PageAsync(Host host, TenantSessionClient client, string path)
    {
        var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"{(int)response.StatusCode} for {path}. Log: {string.Join(" | ", host.Web.Logs.Entries.Where(e => e.Contains("Exception", StringComparison.Ordinal)).Take(2).Concat(host.Web.Logs.Entries.TakeLast(4)))}");
        return body;
    }
}
