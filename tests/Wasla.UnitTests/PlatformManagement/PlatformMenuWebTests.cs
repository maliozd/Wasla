using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Domain.Enums;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Auth;
using static Wasla.UnitTests.PlatformManagement.PlatformCommandTestKit;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-274 over HTTP, through the real tenant pipeline (<see cref="TenantSessionWebHost"/>: tenant resolution, the tenant
/// cookie, the policies, antiforgery, the gate filter, the real controller, view, command service and menu query over
/// SQLite), with a scripted <see cref="IPlatformMenuClient"/> in place of the provider. The roles, the gate and
/// antiforgery of these endpoints run in the WAS-268 matrix (<see cref="PlatformManagementWebAccessTests"/>); these tests
/// show what the page shows and what a press sends. No provider is called.
/// </summary>
public sealed class PlatformMenuWebTests
{
    private const string AccessDenied = "/auth/access-denied";

    /// <summary>The sidebar's "Menu and products".</summary>
    private const string EntryPath = "/platform-management/menu";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ThePage_ShowsEachProductsProviderStatus_BySection_WithItsOpenCommand()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.SeedState("102", PlatformTargetReconciliation.Unknown, PlatformTargetStatus.Active, "STORE-1", PlatformCommandStatus.Unknown);
        // A row and command of an earlier store are never shown as this store's.
        fixture.SeedState("103", PlatformTargetReconciliation.Failed, PlatformTargetStatus.Active, "STORE-OLD", PlatformCommandStatus.Failed);
        using var owner = await fixture.SignInAsync(UserRole.Owner);

        var html = await (await owner.GetAsync(fixture.MenuPath)).Content.ReadAsStringAsync(Ct);

        Assert.Equal(1, fixture.Menu.Reads);
        Assert.Contains("<bdi>Soups</bdi>", html);
        Assert.Contains("<bdi>Drinks</bdi>", html);
        Assert.Equal("active", Row(html, "101").Status);
        Assert.Equal("passive", Row(html, "102").Status);
        Assert.Equal("unknown", Row(html, "103").Status);
        Assert.Equal("ResultUncertain", Row(html, "102").Badge);
        Assert.Equal("none", Row(html, "101").Badge);
        Assert.Equal("none", Row(html, "103").Badge);
        Assert.Contains("Requested: put on sale (", html);
        // The 0 TL warning, on the product whose removal would leave a required choice without a free option.
        Assert.Contains("This product is the last active 0 TL option of a required choice: Sauce.", html);
        Assert.Contains("Read from the platform: ", html);
        // No provider id of the store or the supplier is on the page.
        Assert.DoesNotContain("STORE-1", html);
        Assert.DoesNotContain("SUPPLIER-1", html);

        // A second open is served from the cache. A Refresh right after it shows the same read and says when a Refresh
        // reads the platform again (WAS-297); the query tests cover the read after the interval.
        var again = await (await owner.GetAsync(fixture.MenuPath)).Content.ReadAsStringAsync(Ct);
        Assert.Contains("(a recent read, shown again)", again);
        Assert.Equal(1, fixture.Menu.Reads);
        var refresh = await owner.GetAsync(fixture.MenuPath + "?refresh=true");
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        var held = await refresh.Content.ReadAsStringAsync(Ct);
        // The read time stays a clock time, the one the details and the price dialog copy; the note is a line of its own.
        Assert.Matches(@"<span class=""wasla-menu__read-at""><time datetime=""[^""]+"">Read from the platform: [^<]+ \(a recent read, shown again\)</time></span>", held);
        Assert.Matches(
            @"<span class=""wasla-menu__refresh-note"" data-menu-refresh-note>The menu can be read from the platform again after \d{1,2}:\d{2}:\d{2}((&#xA0;|&#x202F;| | )[AP]M)?\.</span>",
            held);
        Assert.DoesNotContain("data-menu-refresh-note", again);
        Assert.Equal(1, fixture.Menu.Reads);
    }

    /// <summary>
    /// The entry page (WAS-273) links to the menu of an active connection whose platform offers it, and the link opens the
    /// menu. The page has the menu route's own policy and gate, which the WAS-268 matrix runs on both.
    /// </summary>
    [Fact]
    public async Task TheEntryPage_LinksToTheMenu_OnlyWhereItOpens()
    {
        await using var fixture = await Fixture.StartAsync();
        var withoutMenu = fixture.AddConnection(FoodPlatform.Yemeksepeti, "YS-1");
        using var manager = await fixture.SignInAsync(UserRole.Manager);

        var entry = await (await manager.GetAsync("/platform-management")).Content.ReadAsStringAsync(Ct);

        Assert.Contains($"data-connection-id=\"{withoutMenu:D}\"", entry);
        var link = Assert.Single(MenuLinks(entry));
        Assert.Equal(fixture.MenuPath, link);
        Assert.Equal(0, fixture.Menu.Reads);
        var menu = await manager.GetAsync(link);
        Assert.Equal(HttpStatusCode.OK, menu.StatusCode);
        Assert.Equal("active", Row(await menu.Content.ReadAsStringAsync(Ct), "101").Status);

        fixture.Deactivate(fixture.ConnectionId);
        Assert.Empty(MenuLinks(await (await manager.GetAsync("/platform-management")).Content.ReadAsStringAsync(Ct)));
    }

    /// <summary>
    /// The sidebar's entry with the tenant's one active connection whose platform offers menu management: that menu, as the
    /// connection's own address shows it, with no choice of platform. Refresh stays on the entry; a press goes to the
    /// connection's own address.
    /// </summary>
    [Fact]
    public async Task TheEntry_WithOneMenuConnection_ShowsItsMenu_WithoutAChoice()
    {
        await using var fixture = await Fixture.StartAsync();
        // A platform without menu management is not offered.
        fixture.AddConnection(FoodPlatform.Yemeksepeti, "YS-1");
        using var manager = await fixture.SignInAsync(UserRole.Manager);

        var response = await manager.GetAsync(EntryPath);
        var html = await response.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(("active", "none"), Row(html, "101"));
        Assert.Equal("passive", Row(html, "102").Status);
        Assert.Contains("This product is the last active 0 TL option of a required choice: Sauce.", html);
        Assert.Empty(Choices(html));
        Assert.DoesNotContain("data-menu-no-connection", html);
        Assert.Contains($"href=\"{EntryPath}?refresh=true\"", html);
        Assert.Contains($"action=\"{fixture.StatusPath}\"", html);
        Assert.Contains($"\"statusUrl\":\"{fixture.StatusPath}\"", html);
        Assert.Contains("/js/platform-management/platform-menu.js", html);
        Assert.Equal(1, fixture.Menu.Reads);

        // Refresh stays on the entry. Right after a read it shows that read (WAS-297), without a second provider read.
        Assert.Equal(HttpStatusCode.OK, (await manager.GetAsync(EntryPath + "?refresh=true")).StatusCode);
        Assert.Equal(1, fixture.Menu.Reads);
        Assert.All(fixture.Menu.Calls, call => Assert.Equal(fixture.ConnectionId, call.ConnectionId));
    }

    /// <summary>
    /// The entry takes no connection from the request: an id in the query is ignored, and another tenant's connection is
    /// neither read nor offered. At its own address it stays not found.
    /// </summary>
    [Fact]
    public async Task TheEntry_TakesNoConnectionFromTheRequest_AndNeverReadsAnotherTenantsMenu()
    {
        await using var fixture = await Fixture.StartAsync();
        using var owner = await fixture.SignInAsync(UserRole.Owner);

        foreach (var query in new[] { $"?connectionId={fixture.BetaConnectionId:D}", $"?connection={fixture.BetaConnectionId:D}" })
        {
            var response = await owner.GetAsync(EntryPath + query);
            var html = await response.Content.ReadAsStringAsync(Ct);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains($"action=\"{fixture.StatusPath}\"", html);
            // (The language menu's return address repeats the query; no link or form leads to the connection.)
            Assert.DoesNotContain($"/platform-management/connections/{fixture.BetaConnectionId:D}", html);
        }

        Assert.All(fixture.Menu.Calls, call => Assert.Equal(("menu-read", fixture.ConnectionId, "STORE-1"), (call.Kind, call.ConnectionId, call.StoreId)));
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"/platform-management/connections/{fixture.BetaConnectionId:D}/menu")).StatusCode);
        Assert.DoesNotContain(fixture.Menu.Calls, call => call.ConnectionId == fixture.BetaConnectionId);
    }

    public static TheoryData<string> WithoutAMenuConnection => new() { "no connection", "inactive", "inactive Yemeksepeti" };

    /// <summary>
    /// Without an active connection whose platform offers menu management, and without an active Yemeksepeti connection,
    /// the entry shows a localized empty state and reads no menu. Only the Owner, whom the Platform Connections page admits,
    /// gets its link. An inactive Yemeksepeti connection changes nothing (WAS-349).
    /// </summary>
    [Theory]
    [MemberData(nameof(WithoutAMenuConnection))]
    public async Task TheEntry_WithoutAMenuConnection_ShowsTheEmptyState_AndReadsNoMenu(string tenantHas)
    {
        await using var fixture = await Fixture.StartAsync();
        if (tenantHas == "no connection")
        {
            fixture.Remove(fixture.ConnectionId);
        }
        else
        {
            fixture.Deactivate(fixture.ConnectionId);
            if (tenantHas == "inactive Yemeksepeti")
                fixture.Deactivate(fixture.AddConnection(FoodPlatform.Yemeksepeti, "YS-1"));
        }

        using var owner = await fixture.SignInAsync(UserRole.Owner);
        using var manager = await fixture.SignInAsync(UserRole.Manager);

        foreach (var (client, connectionsLink) in new[] { (owner, true), (manager, false) })
        {
            var response = await client.GetAsync(EntryPath);
            var html = await response.Content.ReadAsStringAsync(Ct);
            var empty = Regex.Match(html, "<section[^>]*data-menu-no-connection[^>]*>.*?</section>", RegexOptions.Singleline);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(empty.Success, $"{tenantHas}: no empty state.");
            // No connection at all is another state than connections without a menu Wasla opens (WAS-291).
            string[] says = tenantHas == "no connection"
                ? ["No platform is connected", connectionsLink ? "Connect a platform to receive orders." : "Orders can arrive once the business owner connects a platform."]
                : ["There is no platform connection whose menu can be opened", connectionsLink ? "Check your connections on the Platform connections page." : "The business owner manages the connections."];
            Assert.All(says, text => Assert.Contains(text, empty.Value));
            Assert.Equal(connectionsLink, empty.Value.Contains("href=\"/platform-connections\"", StringComparison.Ordinal));
            Assert.DoesNotContain("data-menu-product", html);
            Assert.DoesNotContain("platformMenuAntiForgery", html);
            Assert.DoesNotContain("platform-menu.js", html);
            Assert.DoesNotContain("data-menu-partner-panel", html);
            Assert.DoesNotContain("data-menu-partner-note", html);
            Assert.DoesNotContain("Partner panel", html);
            Assert.Empty(Choices(html));
        }

        Assert.Empty(fixture.Menu.Calls);
    }

    public static TheoryData<string, string> PartnerPanelTitles => new()
    {
        { "en-US", "Your Yemeksepeti menu is in the Partner panel" },
        { "tr-TR", "Yemeksepeti menünüz Partner panelinde" },
        { "ar-SA", "قائمتك على Yemeksepeti في لوحة Partner" },
        { "ru-RU", "Ваше меню Yemeksepeti — в панели Partner" }
    };

    /// <summary>
    /// WAS-349 (A): with no connection whose menu opens but an active Yemeksepeti connection, the entry says that the
    /// Yemeksepeti menu is edited in the Yemeksepeti Partner panel, in place of the generic empty state, in every culture,
    /// for the Owner and the Manager alike. The Partner panel is named, not linked, and nothing is read from a platform.
    /// </summary>
    [Theory]
    [MemberData(nameof(PartnerPanelTitles))]
    public async Task TheEntry_WithOnlyAYemeksepetiConnection_SaysItsMenuIsEditedInThePartnerPanel_AndReadsNoMenu(string culture, string title)
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Deactivate(fixture.ConnectionId);
        fixture.AddConnection(FoodPlatform.Yemeksepeti, "YS-1");

        foreach (var role in new[] { UserRole.Owner, UserRole.Manager })
        {
            using var client = await fixture.SignInAsync(role);
            client.Cookies[CookieRequestCultureProvider.DefaultCookieName] =
                Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)));

            var response = await client.GetAsync(EntryPath);
            var html = await response.Content.ReadAsStringAsync(Ct);
            var state = Regex.Match(html, "<section[^>]*data-menu-partner-panel[^>]*>.*?</section>", RegexOptions.Singleline);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(state.Success, $"{culture} {role}: no Partner panel state.");
            Assert.Equal(title, WebUtility.HtmlDecode(Regex.Match(state.Value, "<h2[^>]*>([^<]*)</h2>").Groups[1].Value));
            if (culture == "en-US")
            {
                Assert.Contains(
                    "On Yemeksepeti, menu and product changes are made in the Yemeksepeti Partner panel. You can use the Partner panel to put a product on or off sale, update a price or add a new product. Your Yemeksepeti orders keep coming to Wasla as usual.",
                    state.Value);
            }

            // In place of the generic empty state, with no link at all: neither to the Partner panel nor to the connections.
            Assert.DoesNotContain("data-menu-no-connection", html);
            Assert.DoesNotContain("<a", state.Value);
            Assert.DoesNotContain("data-menu-partner-note", html);
            Assert.DoesNotContain("data-menu-product", html);
            Assert.DoesNotContain("platformMenuAntiForgery", html);
            Assert.DoesNotContain("platform-menu.js", html);
            Assert.Empty(Choices(html));
        }

        Assert.Empty(fixture.Menu.Calls);
    }

    public static TheoryData<string> MenuPages => new() { "entry", "connection" };

    /// <summary>
    /// WAS-349 (B): a menu shown, and an active Yemeksepeti connection besides: a short note above the menu says where the
    /// Yemeksepeti menu is edited, on the entry and at the connection's own address alike. The menu itself, its one provider
    /// read and its press address stay as they are.
    /// </summary>
    [Theory]
    [MemberData(nameof(MenuPages))]
    public async Task AMenuShown_WithAnActiveYemeksepetiConnection_HasTheShortNoteAboveIt(string page)
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.AddConnection(FoodPlatform.Yemeksepeti, "YS-1");
        using var manager = await fixture.SignInAsync(UserRole.Manager);

        var html = await (await manager.GetAsync(page == "entry" ? EntryPath : fixture.MenuPath)).Content.ReadAsStringAsync(Ct);

        var note = Regex.Match(html, "<p class=\"wasla-menu__partner-note\" data-menu-partner-note>.*?</p>", RegexOptions.Singleline);
        Assert.True(note.Success, $"{page}: no note.");
        Assert.Contains("<span>You can edit your Yemeksepeti menu in the Yemeksepeti Partner panel.</span>", note.Value);
        Assert.DoesNotContain("<a", note.Value);
        // Above the menu: before its first product.
        Assert.True(note.Index < html.IndexOf("data-product-id=\"101\"", StringComparison.Ordinal), $"{page}: the note is not above the menu.");
        Assert.Equal(("active", "none"), Row(html, "101"));
        Assert.Contains($"action=\"{fixture.StatusPath}\"", html);
        Assert.DoesNotContain("data-menu-partner-panel", html);
        Assert.DoesNotContain("data-menu-no-connection", html);
        Assert.Empty(Choices(html));
        Assert.Equal(1, fixture.Menu.Reads);
        Assert.All(fixture.Menu.Calls, call => Assert.Equal(fixture.ConnectionId, call.ConnectionId));
    }

    /// <summary>
    /// WAS-349: a menu shown without an active Yemeksepeti connection (none, or an inactive one) has no note: the page is
    /// what it was before.
    /// </summary>
    [Theory]
    [InlineData("no Yemeksepeti")]
    [InlineData("inactive Yemeksepeti")]
    public async Task AMenuShown_WithoutAnActiveYemeksepetiConnection_HasNoNote(string tenantHas)
    {
        await using var fixture = await Fixture.StartAsync();
        if (tenantHas == "inactive Yemeksepeti")
            fixture.Deactivate(fixture.AddConnection(FoodPlatform.Yemeksepeti, "YS-1"));
        using var owner = await fixture.SignInAsync(UserRole.Owner);

        foreach (var path in new[] { EntryPath, fixture.MenuPath })
        {
            var html = await (await owner.GetAsync(path)).Content.ReadAsStringAsync(Ct);

            Assert.Equal(("active", "none"), Row(html, "101"));
            Assert.DoesNotContain("data-menu-partner-note", html);
            Assert.DoesNotContain("data-menu-partner-panel", html);
            Assert.DoesNotContain("Partner panel", html);
        }
    }

    /// <summary>
    /// With several connections whose platform offers menu management, the entry shows the first one's menu, in the
    /// platforms' order, and offers each one's menu at its own address, which marks its own platform as the current one.
    /// A connection that stops offering its menu leaves the choice.
    /// </summary>
    [Fact]
    public async Task TheEntry_WithSeveralMenuConnections_OffersEachMenu_AndShowsTheFirst()
    {
        var other = new ScriptedMenuClient(ProviderPlatform.Yemeksepeti);
        other.AddProduct("YS-1", "201", PlatformSaleStatus.Active);
        await using var fixture = await Fixture.StartAsync(other);
        var yemeksepeti = fixture.AddConnection(FoodPlatform.Yemeksepeti, "YS-1");
        var yemeksepetiPath = $"/platform-management/connections/{yemeksepeti:D}/menu";
        using var owner = await fixture.SignInAsync(UserRole.Owner);

        var entry = await (await owner.GetAsync(EntryPath)).Content.ReadAsStringAsync(Ct);

        // Yemeksepeti comes before Trendyol GO in the platforms' order.
        Assert.Equal([(yemeksepetiPath, "Yemeksepeti", true), (fixture.MenuPath, "Trendyol Go by Uber Eats", false)], Choices(entry));
        Assert.Equal("active", Row(entry, "201").Status);
        Assert.DoesNotContain("data-product-id=\"101\"", entry);
        Assert.Contains($"action=\"{yemeksepetiPath}/product-status\"", entry);
        Assert.Equal((1, 0), (other.Reads, fixture.Menu.Reads));
        // A Yemeksepeti connection whose menu Wasla opens is not sent to the Partner panel (WAS-349).
        Assert.DoesNotContain("data-menu-partner-note", entry);

        // Each platform's link opens its own menu, marked as the current one.
        var trendyol = await (await owner.GetAsync(fixture.MenuPath)).Content.ReadAsStringAsync(Ct);
        Assert.Equal([(yemeksepetiPath, "Yemeksepeti", false), (fixture.MenuPath, "Trendyol Go by Uber Eats", true)], Choices(trendyol));
        Assert.Equal("active", Row(trendyol, "101").Status);
        Assert.DoesNotContain("data-product-id=\"201\"", trendyol);
        Assert.Equal((1, 1), (other.Reads, fixture.Menu.Reads));
        Assert.All(other.Calls, call => Assert.Equal(yemeksepeti, call.ConnectionId));
        Assert.All(fixture.Menu.Calls, call => Assert.Equal(fixture.ConnectionId, call.ConnectionId));

        // Deactivated, Yemeksepeti leaves the choice; with one menu left there is none.
        fixture.Deactivate(yemeksepeti);
        var single = await (await owner.GetAsync(EntryPath)).Content.ReadAsStringAsync(Ct);
        Assert.Empty(Choices(single));
        Assert.Equal("active", Row(single, "101").Status);
    }

    /// <summary>A status read back after the menu read started is the one shown, with its own time.</summary>
    [Fact]
    public async Task ANewerReadBack_IsShownInsteadOfTheMenuReads_WithItsTime()
    {
        await using var fixture = await Fixture.StartAsync();
        var readBack = DateTime.UtcNow.AddMinutes(5);
        fixture.SeedState("101", PlatformTargetReconciliation.InSync, PlatformTargetStatus.Passive, "STORE-1", PlatformCommandStatus.Verified, readBack);
        using var owner = await fixture.SignInAsync(UserRole.Owner);

        var html = await (await owner.GetAsync(fixture.MenuPath)).Content.ReadAsStringAsync(Ct);

        Assert.Equal(("passive", "none"), Row(html, "101"));
        Assert.Contains($"data-read-at=\"{readBack.ToString("O", System.Globalization.CultureInfo.InvariantCulture)}\"", html);
        Assert.Single(Regex.Matches(html, "data-product-read>read "));
    }

    [Fact]
    public async Task ThePage_ForAnotherTenantsConnection_IsNotFound_AndReadsNothing()
    {
        await using var fixture = await Fixture.StartAsync();
        using var owner = await fixture.SignInAsync(UserRole.Owner);

        var foreign = await owner.GetAsync($"/platform-management/connections/{fixture.BetaConnectionId:D}/menu");
        var unknown = await owner.GetAsync($"/platform-management/connections/{Guid.NewGuid():D}/menu");

        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(Ct), await foreign.Content.ReadAsStringAsync(Ct));
        Assert.Equal(0, fixture.Menu.Reads);
    }

    /// <summary>A product id is sent only under the tenant's own connection: another tenant's connection id is not found.</summary>
    [Fact]
    public async Task APress_ForAnotherTenantsConnection_IsNotFound_AndSendsNothing()
    {
        await using var fixture = await Fixture.StartAsync();
        using var owner = await fixture.SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(AccessDenied);

        var response = await owner.PostFormAsync($"/platform-management/connections/{fixture.BetaConnectionId:D}/menu/product-status",
            Form(token, "101", "passive", Key()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync(Ct));
        Assert.Empty(fixture.Menu.Calls);
        Assert.Equal(0, fixture.Commands(fixture.AlphaId) + fixture.Commands(fixture.BetaId));
    }

    public static TheoryData<string, string, string> InvalidPresses => new()
    {
        { "101", "open", "valid-key" },
        { "101", "", "valid-key" },
        { "", "passive", "valid-key" },
        { "101", "passive", "" },
        { "101", "passive", "control\u0001key" },
        { "10/1", "passive", "valid-key" },
        { "..", "passive", "valid-key" }
    };

    [Theory]
    [MemberData(nameof(InvalidPresses))]
    public async Task AnInvalidPress_Is400_AndSendsNothing(string productId, string status, string key)
    {
        await using var fixture = await Fixture.StartAsync();
        using var manager = await fixture.SignInAsync(UserRole.Manager);
        var token = await manager.AntiforgeryTokenAsync(AccessDenied);

        var response = await manager.PostFormAsync(fixture.StatusPath, Form(token, productId, status, key == "valid-key" ? Key() : key));
        var answer = await Json(response);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("danger", answer.GetProperty("tone").GetString());
        Assert.Equal("The request was not valid. Reload the page and try again.", answer.GetProperty("message").GetString());
        Assert.Empty(fixture.Menu.Calls);
        Assert.Equal(0, fixture.Commands(fixture.AlphaId));
    }

    /// <summary>
    /// Take off sale, then put on sale: each answer carries the read-back's status and time, clears the badge and gives
    /// the next press's key. The command clears the cached menu, so the next open reads the provider again.
    /// </summary>
    [Fact]
    public async Task TakeOffSale_ThenPutOnSale_AnswerTheReadBack_AndTheNextOpenReadsTheProvider()
    {
        await using var fixture = await Fixture.StartAsync();
        using var owner = await fixture.SignInAsync(UserRole.Owner);
        await owner.GetAsync(fixture.MenuPath);
        await owner.GetAsync(fixture.MenuPath);
        Assert.Equal(1, fixture.Menu.Reads);
        var token = await owner.AntiforgeryTokenAsync(AccessDenied);

        var takeOff = await owner.PostFormAsync(fixture.StatusPath, Form(token, "101", "passive", Key()));
        var off = await Json(takeOff);

        Assert.Equal(HttpStatusCode.OK, takeOff.StatusCode);
        Assert.Equal("success", off.GetProperty("tone").GetString());
        Assert.Equal("The platform shows the product off sale.", off.GetProperty("message").GetString());
        Assert.Equal("passive", off.GetProperty("status").GetString());
        Assert.Equal("Off sale", off.GetProperty("statusLabel").GetString());
        Assert.EndsWith("Z", off.GetProperty("statusReadAt").GetString());
        Assert.Equal(0, off.GetProperty("badges").GetArrayLength());
        Assert.Matches("^[0-9a-f]{32}$", off.GetProperty("nextKey").GetString()!);
        Assert.Equal(1, fixture.Menu.Writes);

        var readsBefore = fixture.Menu.Reads;
        var page = await (await owner.GetAsync(fixture.MenuPath)).Content.ReadAsStringAsync(Ct);
        Assert.Equal(readsBefore + 1, fixture.Menu.Reads);
        Assert.Equal("passive", Row(page, "101").Status);

        var putOn = await Json(await owner.PostFormAsync(fixture.StatusPath, Form(token, "101", "active", Key())));
        Assert.Equal("The platform shows the product on sale.", putOn.GetProperty("message").GetString());
        Assert.Equal("active", putOn.GetProperty("status").GetString());
        Assert.Equal(2, fixture.Menu.Writes);
        Assert.Equal(["101:Passive", "101:Active"], fixture.Menu.Calls.Where(c => c.Kind == "product-write").Select(c => $"{c.Target}:{c.Status}"));
        // Every write went to the connection's own store.
        Assert.All(fixture.Menu.Calls, c => Assert.Equal("STORE-1", c.StoreId));
    }

    /// <summary>
    /// A write that times out and a read-back that still shows the old status: "Result uncertain" with the last read and
    /// the advice to check the seller panel, and the next open shows the badge beside the provider's status.
    /// </summary>
    [Fact]
    public async Task AWriteNotYetShown_AwaitsVerification_WithTheProductActionsDisabled_AndTheCheckFollowsItFromTheDatabase()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Menu.OnWrite = (_, _, _) => Task.FromResult(TimedOut);
        using var owner = await fixture.SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(AccessDenied);

        var response = await owner.PostFormAsync(fixture.StatusPath, Form(token, "101", "passive", Key()));
        var answer = await Json(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("info", answer.GetProperty("tone").GetString());
        Assert.StartsWith("Awaiting verification: the request was sent", answer.GetProperty("message").GetString());
        // The status is the read-back's, never the request's.
        Assert.Equal("active", answer.GetProperty("status").GetString());
        var badge = Assert.Single(answer.GetProperty("badges").EnumerateArray());
        Assert.Equal("AwaitingVerification", badge.GetProperty("kind").GetString());
        Assert.Equal("Awaiting verification", badge.GetProperty("label").GetString());
        Assert.Equal("text-bg-info", badge.GetProperty("cssClass").GetString());
        Assert.StartsWith("Requested: take off sale (", answer.GetProperty("request").GetString());
        Assert.True(answer.GetProperty("inProgress").GetBoolean());
        Assert.Equal(1, fixture.Menu.Writes);

        // A page opened meanwhile follows the command again: the row says so and both actions wait.
        var page = await (await owner.GetAsync(fixture.MenuPath)).Content.ReadAsStringAsync(Ct);
        Assert.Equal("AwaitingVerification", Row(page, "101").Badge);
        var row = RowHtml(page, "101");
        Assert.Contains("data-in-progress=\"true\"", row, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(row, "data-product-action=\"[a-z]+\"[^>]*aria-disabled=\"true\"[^>]*aria-describedby=\"menu-product-\\d+-message\"").Count);
        Assert.Contains("Awaiting verification: the request was sent", WebUtility.HtmlDecode(row), StringComparison.Ordinal);
        var reads = fixture.Menu.Reads;

        // The screen's check: the stored state, without a provider call, still awaiting.
        var checkResponse = await owner.GetAsync(fixture.CheckPath("101"));
        var check = await Json(checkResponse);
        Assert.Equal(HttpStatusCode.OK, checkResponse.StatusCode);
        Assert.True(checkResponse.Headers.CacheControl?.NoStore, "A check may be stored by the browser.");
        Assert.True(check.GetProperty("inProgress").GetBoolean());
        Assert.Equal("AwaitingVerification", Assert.Single(check.GetProperty("badges").EnumerateArray()).GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, check.GetProperty("nextKey").ValueKind);

        // The Worker's verification read shows the product off sale.
        fixture.VerifyAsTheWorker("101", PlatformTargetStatus.Passive);
        var verified = await Json(await owner.GetAsync(fixture.CheckPath("101")));

        Assert.Equal("success", verified.GetProperty("tone").GetString());
        Assert.Equal("The platform shows the product off sale.", verified.GetProperty("message").GetString());
        Assert.Equal("passive", verified.GetProperty("status").GetString());
        Assert.False(string.IsNullOrEmpty(verified.GetProperty("statusReadAt").GetString()));
        Assert.Empty(verified.GetProperty("badges").EnumerateArray());
        Assert.False(verified.GetProperty("inProgress").GetBoolean());
        Assert.Equal(reads, fixture.Menu.Reads);
        Assert.Equal(1, fixture.Menu.Writes);
    }

    [Fact]
    public async Task AnUncertainResult_OnceNoVerificationReadIsDue_IsAnsweredWithTheLastRead_AndShownOnTheNextOpen()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Menu.OnWrite = (_, _, _) => Task.FromResult(TimedOut);
        using var owner = await fixture.SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(AccessDenied);
        await owner.PostFormAsync(fixture.StatusPath, Form(token, "101", "passive", Key()));

        // No Worker read the command: its next read is more than a minute overdue.
        fixture.OverdueAsWithoutAWorker("101");
        var answer = await Json(await owner.GetAsync(fixture.CheckPath("101")));

        Assert.Equal("warning", answer.GetProperty("tone").GetString());
        Assert.StartsWith("Result uncertain: the platform did not confirm the change.", answer.GetProperty("message").GetString());
        Assert.Contains("Check the platform's seller panel, or press again", answer.GetProperty("message").GetString());
        Assert.Equal("active", answer.GetProperty("status").GetString());
        var badge = Assert.Single(answer.GetProperty("badges").EnumerateArray());
        Assert.Equal("ResultUncertain", badge.GetProperty("kind").GetString());
        Assert.Equal("Result uncertain", badge.GetProperty("label").GetString());
        Assert.Equal("text-bg-warning", badge.GetProperty("cssClass").GetString());
        Assert.StartsWith("Requested: take off sale (", answer.GetProperty("request").GetString());
        Assert.False(answer.GetProperty("inProgress").GetBoolean());

        var page = await (await owner.GetAsync(fixture.MenuPath)).Content.ReadAsStringAsync(Ct);
        Assert.Equal("active", Row(page, "101").Status);
        Assert.Equal("ResultUncertain", Row(page, "101").Badge);
        Assert.DoesNotContain("data-in-progress=\"true\"", RowHtml(page, "101"), StringComparison.Ordinal);
        Assert.DoesNotContain("aria-disabled", RowHtml(page, "101"), StringComparison.Ordinal);
        Assert.Equal(1, fixture.Menu.Writes);
    }

    /// <summary>
    /// Figma Ö1-D1: the requests being followed are listed above the menu with their real count, from the stored commands
    /// only; an uncertain result says so in its row with the time of the read its status comes from, and only it offers Read
    /// again, a link to the page's fresh read. The "Show" choice counts uncertain results and changes made outside Wasla.
    /// </summary>
    [Fact]
    public async Task TheRequestsBeingFollowed_HaveTheirRealCount_AndOnlyAnUncertainResultOffersReadAgain()
    {
        await using var fixture = await Fixture.StartAsync();
        using var owner = await fixture.SignInAsync(UserRole.Owner);

        // Nothing followed: the list is not shown and counts nothing.
        var none = await (await owner.GetAsync(fixture.MenuPath)).Content.ReadAsStringAsync(Ct);
        Assert.Empty(FollowedProducts(none));
        Assert.Contains("data-menu-requests hidden=\"hidden\"", none, StringComparison.Ordinal);

        fixture.SeedState("102", PlatformTargetReconciliation.Unknown, PlatformTargetStatus.Active, "STORE-1", PlatformCommandStatus.Unknown);
        // A failed command of an earlier store is neither this store's nor followed.
        fixture.SeedState("103", PlatformTargetReconciliation.Failed, PlatformTargetStatus.Active, "STORE-OLD", PlatformCommandStatus.Failed);
        var html = await (await owner.GetAsync(fixture.MenuPath)).Content.ReadAsStringAsync(Ct);

        Assert.Equal(["102"], FollowedProducts(html));
        Assert.DoesNotContain("data-menu-requests hidden", html, StringComparison.Ordinal);
        Assert.Contains("data-menu-requests-count>Requests: 1</span>", html, StringComparison.Ordinal);
        Assert.Contains("Result uncertain · Requested: put on sale (", WebUtility.HtmlDecode(html), StringComparison.Ordinal);

        var uncertain = RowHtml(html, "102");
        Assert.Contains("data-badges=\"ResultUncertain\"", uncertain, StringComparison.Ordinal);
        Assert.Contains("Result uncertain: the platform did not confirm the change.", WebUtility.HtmlDecode(uncertain), StringComparison.Ordinal);
        Assert.Matches("data-product-read[^>]*>read ", uncertain);
        Assert.Matches($"<a class=\"wasla-btn wasla-menu__reread\" href=\"{Regex.Escape(fixture.MenuPath)}\\?refresh=true\"", uncertain);
        Assert.DoesNotMatch("data-product-reread[^>]*\\shidden=", uncertain);
        Assert.Matches("data-product-reread[^>]*\\shidden=\"hidden\"", RowHtml(html, "101"));
        // The product's name opens its details; the details' panel is on the page, filled by the script from the rows.
        Assert.Contains("data-product-open", uncertain, StringComparison.Ordinal);
        Assert.Contains("id=\"platformMenuDetail\"", html, StringComparison.Ordinal);

        Assert.Contains("Result uncertain (1)", html, StringComparison.Ordinal);
        Assert.Contains("Changed outside Wasla (0)", html, StringComparison.Ordinal);
        Assert.Contains("Awaiting verification (0)", html, StringComparison.Ordinal);
        Assert.Equal(0, fixture.Menu.Writes);
    }

    private static IReadOnlyList<string> FollowedProducts(string html) =>
        Regex.Matches(html, "data-request-product=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();

    [Fact]
    public async Task TheCheck_TakesAValidProductId_AndAnswersOnlyTheTenantsOwnConnection()
    {
        await using var fixture = await Fixture.StartAsync();
        using var owner = await fixture.SignInAsync(UserRole.Owner);

        Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync(fixture.MenuPath + "/product-status")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync(fixture.CheckPath("a/b"))).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await owner.GetAsync($"/platform-management/connections/{fixture.BetaConnectionId:D}/menu/product-status?productId=101")).StatusCode);

        // A product Wasla never changed: nothing stored, nothing to follow.
        var none = await Json(await owner.GetAsync(fixture.CheckPath("101")));
        Assert.False(none.GetProperty("inProgress").GetBoolean());
        Assert.Equal(string.Empty, none.GetProperty("message").GetString());
        Assert.Empty(none.GetProperty("badges").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, none.GetProperty("status").ValueKind);
        Assert.Empty(fixture.Menu.Calls);
    }

    /// <summary>A press repeated with its key (no answer arrived) returns the first press's command and sends nothing more.</summary>
    [Fact]
    public async Task ARepeatedPress_ReturnsTheFirstCommand_AndSendsOnce()
    {
        await using var fixture = await Fixture.StartAsync();
        using var owner = await fixture.SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(AccessDenied);
        var key = Key();

        var first = await Json(await owner.PostFormAsync(fixture.StatusPath, Form(token, "101", "passive", key)));
        var repeat = await Json(await owner.PostFormAsync(fixture.StatusPath, Form(token, "101", "passive", key)));

        Assert.Equal(first.GetProperty("message").GetString(), repeat.GetProperty("message").GetString());
        Assert.Equal(1, fixture.Menu.Writes);
        Assert.Equal(1, fixture.Commands(fixture.AlphaId));
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    private static string Key() => Guid.NewGuid().ToString("N");

    private static KeyValuePair<string, string>[] Form(string token, string productId, string status, string key) =>
    [
        new("__RequestVerificationToken", token),
        new("productId", productId),
        new("status", status),
        new("idempotencyKey", key)
    ];

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return document.RootElement.Clone();
    }

    /// <summary>The choice of platform: each link's address, its platform's name and whether it is marked current.</summary>
    private static IReadOnlyList<(string Url, string Name, bool Current)> Choices(string html)
    {
        var nav = Regex.Match(html, "<nav[^>]*data-menu-platforms[^>]*>(.*?)</nav>", RegexOptions.Singleline);
        if (!nav.Success)
            return [];

        return Regex.Matches(nav.Groups[1].Value, "<a([^>]*)><bdi>([^<]*)</bdi></a>")
            .Select(m =>
            {
                var current = m.Groups[1].Value.Contains("aria-current=\"page\"", StringComparison.Ordinal);
                Assert.Equal(current, m.Groups[1].Value.Contains("is-current", StringComparison.Ordinal));
                return (Regex.Match(m.Groups[1].Value, "href=\"([^\"]+)\"").Groups[1].Value, m.Groups[2].Value, current);
            })
            .ToList();
    }

    private static IReadOnlyList<string> MenuLinks(string html) =>
        Regex.Matches(html, "<a[^>]*data-menu-link[^>]*>").Select(m => Regex.Match(m.Value, "href=\"([^\"]+)\"").Groups[1].Value).ToList();

    /// <summary>The first rendered row of a product: its provider status and its command badge.</summary>
    private static (string Status, string Badge) Row(string html, string productId)
    {
        var row = Regex.Match(html, $"<li[^>]*data-product-id=\"{Regex.Escape(productId)}\"[^>]*>(.*?)</li>", RegexOptions.Singleline);
        Assert.True(row.Success, $"No row for product {productId}.");
        var status = Regex.Match(row.Value, "data-status=\"([a-z]+)\"").Groups[1].Value;
        var badge = Regex.Match(row.Value, "data-command-badge=\"([A-Za-z]+)\"");
        return (status, badge.Success ? badge.Groups[1].Value : "none");
    }

    /// <summary>The whole first rendered row of a product, from its opening tag to its message (its badges are a list too).</summary>
    private static string RowHtml(string html, string productId)
    {
        var row = Regex.Match(html, $"<li[^>]*data-product-id=\"{Regex.Escape(productId)}\"[^>]*>.*?data-product-message[^>]*>.*?</p>\\s*</li>", RegexOptions.Singleline);
        Assert.True(row.Success, $"No row for product {productId}.");
        return row.Value;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly TenantSessionStorage _storage;
        private readonly TenantSessionWebHost _web;

        private Fixture(TenantSessionStorage storage, TenantSessionWebHost web, ScriptedMenuClient menu, Guid connectionId, Guid betaConnectionId)
        {
            _storage = storage;
            _web = web;
            Menu = menu;
            ConnectionId = connectionId;
            BetaConnectionId = betaConnectionId;
        }

        public ScriptedMenuClient Menu { get; }

        public Guid ConnectionId { get; }

        public Guid BetaConnectionId { get; }

        public Guid AlphaId => _web.AlphaId;

        public Guid BetaId => _web.BetaId;

        public string MenuPath => $"/platform-management/connections/{ConnectionId:D}/menu";

        public string StatusPath => MenuPath + "/product-status";

        /// <summary>The screen's check of one product while its command is under way (WAS-280).</summary>
        public string CheckPath(string productId) => $"{StatusPath}?productId={Uri.EscapeDataString(productId)}";

        /// <param name="other">A second platform's menu client, for a tenant with several menus.</param>
        public static async Task<Fixture> StartAsync(ScriptedMenuClient? other = null)
        {
            var storage = new TenantSessionStorage();
            var menu = new ScriptedMenuClient();
            menu.OnRead = connection => Task.FromResult(PlatformCallResult<PlatformMenu>.Success(WithSections(menu.Current(connection))));
            menu.AddProduct("STORE-1", "101", PlatformSaleStatus.Active);
            menu.AddProduct("STORE-1", "102", PlatformSaleStatus.Passive);
            menu.AddProduct("STORE-1", "103", PlatformSaleStatus.Unknown);
            menu.AddProduct("STORE-B", "101", PlatformSaleStatus.Active);

            var web = await TenantSessionWebHost.StartAsync(
                sharedDataProtectionKeys: storage.Keys,
                configuration: new Dictionary<string, string?>
                {
                    ["AuthenticationRateLimiting:TenantLogin:PermitLimit"] = "10000"
                },
                configureServices: services =>
                {
                    services.RemoveAll<IPlatformMenuClient>();
                    services.AddSingleton<IPlatformMenuClient>(menu);
                    if (other is not null)
                        services.AddSingleton<IPlatformMenuClient>(other);
                },
                storage: storage);

            var alpha = Connection(storeId: "STORE-1");
            var beta = Connection(storeId: "STORE-B");
            web.Tenants.Seed(web.AlphaId, db => db.PlatformConnections.Add(alpha));
            web.Tenants.Seed(web.BetaId, db => db.PlatformConnections.Add(beta));
            return new Fixture(storage, web, menu, alpha.Id, beta.Id);
        }

        /// <summary>Two sections, product 101 is the only free option of a required sauce choice.</summary>
        private static PlatformMenu WithSections(PlatformMenu products) => new(
            [
                new PlatformMenuSection("S1", "Soups", PlatformSaleStatus.Active, ["101", "103"], 1),
                new PlatformMenuSection("S2", "Drinks", PlatformSaleStatus.Active, ["102"], 2)
            ],
            products.Products,
            [],
            [
                new PlatformMenuModifierGroup("G1", "Sauce", PlatformSaleStatus.Unknown,
                    [new PlatformMenuModifierOption("101", "101", PlatformSaleStatus.Active, 0m), new PlatformMenuModifierOption("102", "102", PlatformSaleStatus.Passive, 0m)],
                    Min: 1, Max: 1)
            ]);

        public void SeedState(
            string productId, PlatformTargetReconciliation reconciliation, PlatformTargetStatus desired, string store, PlatformCommandStatus command,
            DateTime? observedAt = null)
        {
            var at = DateTime.UtcNow.AddMinutes(-2);
            var user = Guid.Parse("27400000-0000-4000-8000-00000000d0d0");
            _web.Tenants.Seed(_web.AlphaId, db =>
            {
                db.PlatformTargetStates.Add(new PlatformTargetState
                {
                    ConnectionId = ConnectionId,
                    TargetKind = PlatformTargetKind.Product,
                    ProviderTargetId = productId,
                    StoreIdSnapshot = store,
                    DesiredStatus = desired,
                    DesiredVersion = 1,
                    DesiredByUserId = user,
                    DesiredAt = at,
                    ObservedStatus = observedAt is null ? null : desired,
                    ObservedAt = observedAt,
                    Reconciliation = reconciliation,
                    CreatedAt = at,
                    UpdatedAt = at
                });
                db.PlatformCommands.Add(new PlatformCommand
                {
                    ConnectionId = ConnectionId,
                    TargetKind = PlatformTargetKind.Product,
                    ProviderTargetId = productId,
                    TargetStatus = desired,
                    DesiredVersion = 1,
                    IdempotencyKey = Guid.NewGuid().ToString("N"),
                    StoreIdSnapshot = store,
                    SupplierIdSnapshot = "SUPPLIER-1",
                    Status = command,
                    RequestedByUserId = user,
                    CreatedAt = at,
                    UpdatedAt = at
                });
            });
        }

        /// <summary>What the Worker's verification read stores when it shows the target (PlatformCommandVerifier).</summary>
        public void VerifyAsTheWorker(string productId, PlatformTargetStatus shown)
        {
            var now = DateTime.UtcNow;
            _web.Tenants.Seed(_web.AlphaId, db =>
            {
                var command = db.PlatformCommands.Where(c => c.ProviderTargetId == productId).OrderByDescending(c => c.DesiredVersion).First();
                command.Status = PlatformCommandStatus.Verified;
                command.Outcome = PlatformCommandOutcomes.Verified;
                command.ReadBackStatus = shown;
                command.ReadBackAt = now;
                command.VerificationAttempts++;
                command.NextReadAt = null;
                command.UpdatedAt = now;
                var target = db.PlatformTargetStates.Single(t => t.TargetKind == PlatformTargetKind.Product && t.ProviderTargetId == productId);
                target.ObservedStatus = shown;
                target.ObservedAt = now;
                target.Reconciliation = PlatformTargetReconciliation.InSync;
                target.UpdatedAt = now;
            });
        }

        /// <summary>A command no Worker read: its next verification read is more than the screens' grace overdue.</summary>
        public void OverdueAsWithoutAWorker(string productId) =>
            _web.Tenants.Seed(_web.AlphaId, db =>
                db.PlatformCommands.Where(c => c.ProviderTargetId == productId).OrderByDescending(c => c.DesiredVersion).First().NextReadAt =
                    DateTime.UtcNow - PlatformCommandWindow.ScreenWaitGrace - TimeSpan.FromSeconds(1));

        public Guid AddConnection(FoodPlatform platform, string storeId)
        {
            var connection = Connection(platform, storeId: storeId);
            _web.Tenants.Seed(_web.AlphaId, db => db.PlatformConnections.Add(connection));
            return connection.Id;
        }

        public void Deactivate(Guid connectionId) =>
            _web.Tenants.Seed(_web.AlphaId, db => db.PlatformConnections.Single(c => c.Id == connectionId).IsActive = false);

        public void Remove(Guid connectionId) =>
            _web.Tenants.Seed(_web.AlphaId, db => db.PlatformConnections.Remove(db.PlatformConnections.Single(c => c.Id == connectionId)));

        public int Commands(Guid tenantId)
        {
            using var db = new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(_web.Tenants.ConnectionStringFor(tenantId)).Options);
            return db.PlatformCommands.Count();
        }

        public async Task<TenantSessionClient> SignInAsync(UserRole role)
        {
            var email = $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@example.test";
            _web.SeedUser(_web.AlphaId, email, role);
            var client = _web.Client(TenantSessionWebHost.AlphaHost);
            await client.LoginAsync(email);
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            await _web.DisposeAsync();
            _storage.Dispose();
        }
    }
}
