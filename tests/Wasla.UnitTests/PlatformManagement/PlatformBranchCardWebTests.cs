using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Auth;
using static Wasla.UnitTests.PlatformManagement.PlatformCommandTestKit;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-273: the branch card over HTTP, through the real tenant pipeline (<see cref="TenantSessionWebHost"/>: tenant
/// resolution, the session cookie, the policies, antiforgery, the tenant check, the real Application services over SQLite)
/// with scripted provider clients. The browser behaviour is in <c>PlatformBranchCardBrowserTests</c>; the role and tenant
/// matrix in <see cref="PlatformManagementWebAccessTests"/>.
/// </summary>
public sealed partial class PlatformBranchCardWebTests
{
    private static readonly Guid ConnectionId = Guid.Parse("27300000-0000-4000-8000-0000000000a1");
    private static readonly Guid BetaConnectionId = Guid.Parse("27300000-0000-4000-8000-0000000000b1");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheCard_ShowsWhatThePlatformShowed_WhenItWasRead_AndTheWeek()
    {
        var store = new ScriptedStoreClient();
        store.Branches["STORE-1"] = PlatformBranchStatus.Closed;
        store.OnRead = connection => Task.FromResult(PlatformCallResult<PlatformBranch>.Success(new PlatformBranch(
            connection.StoreId,
            "Kadıköy",
            PlatformBranchStatus.Closed,
            new PlatformWeeklyHours(
            [
                new(DayOfWeek.Friday, new TimeOnly(18, 0), new TimeOnly(23, 59)),
                new(DayOfWeek.Saturday, new TimeOnly(0, 0), new TimeOnly(2, 0)),
                new(DayOfWeek.Saturday, new TimeOnly(11, 0), new TimeOnly(23, 0))
            ]))));
        await using var web = await StartAsync(store);
        using var owner = await SignInAsync(web, UserRole.Owner);

        var response = await owner.GetAsync(CardPath(ConnectionId));
        var html = await AssertOkAsync(web, response);

        Assert.True(response.Headers.CacheControl?.NoStore, "A card read may be stored by the browser.");
        Assert.Contains("data-branch-observed=\"Closed\"", html, StringComparison.Ordinal);
        Assert.Contains("data-branch-observed-at", html, StringComparison.Ordinal);
        Assert.Contains("Kadıköy", WebUtility.HtmlDecode(html), StringComparison.Ordinal);
        // Seven days, Monday first; Friday's shift past midnight is one shift that ends the next day.
        Assert.Equal(
            ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"],
            DayRows().Matches(html).Select(m => m.Groups[1].Value));
        Assert.Single(NextDayMarks().Matches(html));
        Assert.Contains("18:00–02:00", html, StringComparison.Ordinal);
        Assert.Contains("11:00–23:00", html, StringComparison.Ordinal);
        Assert.Matches(KeyField(), html);
        Assert.Contains("data-branch-action=\"open\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-branch-action=\"close\"", html, StringComparison.Ordinal);
        Assert.Equal(1, store.Reads);
        Assert.Equal(0, store.Writes);
        AssertNoCommand(web);
    }

    [Fact]
    public async Task Close_ReadBackFromThePlatform_IsTheOnlySuccess_AndANewKeyFollows()
    {
        var store = new ScriptedStoreClient();
        await using var web = await StartAsync(store);
        using var owner = await SignInAsync(web, UserRole.Owner);
        var card = await AssertOkAsync(web, await owner.GetAsync(CardPath(ConnectionId)));
        var key = KeyField().Match(card).Groups[1].Value;

        var response = await PostStatusAsync(owner, card, "Closed");
        var status = await AssertOkAsync(web, response);

        Assert.StartsWith("<div class=\"wasla-branch-status\"", status.TrimStart(), StringComparison.Ordinal);
        Assert.Contains("data-branch-feedback=\"Success\"", status, StringComparison.Ordinal);
        Assert.Contains("The platform shows the branch closed.", status, StringComparison.Ordinal);
        Assert.Contains("data-branch-observed=\"Closed\"", status, StringComparison.Ordinal);
        Assert.DoesNotContain("data-command-badge", status, StringComparison.Ordinal);
        Assert.NotEqual(key, KeyField().Match(status).Groups[1].Value);
        Assert.Equal(["branch-read", "branch-write", "branch-read"], store.Calls.Select(c => c.Kind));
        Assert.Equal(PlatformCommandStatus.Verified, Assert.Single(Commands(web)).Status);
    }

    [Fact]
    public async Task AWriteNotYetShown_AwaitsVerification_WithTheBranchActionsDisabled_AndTheCardFollowsItFromTheDatabase()
    {
        // The platform accepts the write, but its read still shows the branch open: a verification read is still due.
        var store = new ScriptedStoreClient { OnWrite = (_, _) => Task.FromResult(Ok) };
        await using var web = await StartAsync(store);
        using var owner = await SignInAsync(web, UserRole.Owner);
        var card = await AssertOkAsync(web, await owner.GetAsync(CardPath(ConnectionId)));

        var first = await AssertOkAsync(web, await PostStatusAsync(owner, card, "Closed"));

        Assert.Contains("data-branch-feedback=\"Info\"", first, StringComparison.Ordinal);
        Assert.Contains("Awaiting verification: the request was sent, but the platform does not show the change yet.", first, StringComparison.Ordinal);
        Assert.Contains("data-command-badge=\"AwaitingVerification\"", first, StringComparison.Ordinal);
        Assert.DoesNotContain("data-command-badge=\"ResultUncertain\"", first, StringComparison.Ordinal);
        Assert.Contains("data-branch-observed=\"Open\"", first, StringComparison.Ordinal);
        Assert.Contains("data-branch-desired=\"Closed\"", first, StringComparison.Ordinal);
        AssertActionsDisabled(first);
        var command = Assert.Single(Commands(web));
        var follow = WebUtility.HtmlDecode(FollowUrl().Match(first).Groups[1].Value);
        Assert.Equal($"{CardPath(ConnectionId)}/status?command={command.Id:D}", follow);
        var providerCalls = store.Calls.Count;

        // The card's check: the stored state again, without a provider call, still awaiting.
        var checkResponse = await owner.GetAsync(follow);
        var check = await AssertOkAsync(web, checkResponse);
        Assert.True(checkResponse.Headers.CacheControl?.NoStore, "A check may be stored by the browser.");
        Assert.StartsWith("<div class=\"wasla-branch-status\"", check.TrimStart(), StringComparison.Ordinal);
        Assert.Contains("data-command-badge=\"AwaitingVerification\"", check, StringComparison.Ordinal);
        Assert.Contains("data-branch-feedback=\"Info\"", check, StringComparison.Ordinal);
        Assert.Equal(follow, WebUtility.HtmlDecode(FollowUrl().Match(check).Groups[1].Value));
        AssertActionsDisabled(check);

        // A page opened meanwhile follows the same command again.
        var reopened = await AssertOkAsync(web, await owner.GetAsync(CardPath(ConnectionId)));
        Assert.Equal(follow, WebUtility.HtmlDecode(FollowUrl().Match(reopened).Groups[1].Value));
        Assert.Contains("data-branch-command-detail=\"Info\"", reopened, StringComparison.Ordinal);
        AssertActionsDisabled(reopened);
        providerCalls = store.Calls.Count;

        // The Worker's verification read shows the branch closed.
        VerifyAsTheWorker(web, command.Id, PlatformTargetStatus.Closed);
        var verified = await AssertOkAsync(web, await owner.GetAsync(follow));

        Assert.Contains("data-branch-feedback=\"Success\"", verified, StringComparison.Ordinal);
        Assert.Contains("The platform shows the branch closed.", verified, StringComparison.Ordinal);
        Assert.Contains("data-branch-observed=\"Closed\"", verified, StringComparison.Ordinal);
        Assert.DoesNotContain("data-command-badge", verified, StringComparison.Ordinal);
        Assert.DoesNotMatch(FollowUrl(), verified);
        Assert.DoesNotContain("aria-disabled", verified, StringComparison.Ordinal);
        Assert.Contains("data-branch-action=\"open\"", verified, StringComparison.Ordinal);
        Assert.Equal(providerCalls, store.Calls.Count);
        Assert.Equal(1, store.Writes);
    }

    [Fact]
    public async Task ResultUncertain_OnceNoVerificationReadIsDue_ShowsTheObservedState_AndPressingAgainIsANewCommand()
    {
        var store = new ScriptedStoreClient { OnWrite = (_, _) => Task.FromResult(Ok) };
        await using var web = await StartAsync(store);
        using var owner = await SignInAsync(web, UserRole.Owner);
        var card = await AssertOkAsync(web, await owner.GetAsync(CardPath(ConnectionId)));
        var first = await AssertOkAsync(web, await PostStatusAsync(owner, card, "Closed"));
        var follow = WebUtility.HtmlDecode(FollowUrl().Match(first).Groups[1].Value);

        // No Worker read the command: its next read is more than a minute overdue.
        OverdueAsWithoutAWorker(web, Assert.Single(Commands(web)).Id);
        var expired = await AssertOkAsync(web, await owner.GetAsync(follow));

        Assert.Contains("data-branch-feedback=\"Warning\"", expired, StringComparison.Ordinal);
        Assert.Contains("Result uncertain: the platform did not confirm the change.", expired, StringComparison.Ordinal);
        Assert.Contains("data-command-badge=\"ResultUncertain\"", expired, StringComparison.Ordinal);
        Assert.Contains("data-branch-observed=\"Open\"", expired, StringComparison.Ordinal);
        Assert.DoesNotMatch(FollowUrl(), expired);
        Assert.DoesNotContain("aria-disabled", expired, StringComparison.Ordinal);

        // Press again: the region carries a new key, so this is a new command (the first one is superseded).
        var again = await AssertOkAsync(web, await PostStatusAsync(owner, expired, "Closed"));
        Assert.Contains("data-command-badge=\"AwaitingVerification\"", again, StringComparison.Ordinal);
        Assert.Equal(2, store.Writes);
        Assert.Equal(
            [PlatformCommandStatus.Superseded, PlatformCommandStatus.Unknown],
            Commands(web).OrderBy(c => c.CreatedAt).ThenBy(c => c.DesiredVersion).Select(c => c.Status));

        // Once that one is overdue too, a later read shows the platform's current state next to the uncertain request.
        OverdueAsWithoutAWorker(web, Commands(web).Single(c => c.Status == PlatformCommandStatus.Unknown).Id);
        var refreshed = await AssertOkAsync(web, await owner.GetAsync(CardPath(ConnectionId)));
        Assert.Contains("data-branch-observed=\"Open\"", refreshed, StringComparison.Ordinal);
        Assert.Contains("data-command-badge=\"ResultUncertain\"", refreshed, StringComparison.Ordinal);
        Assert.Contains("data-branch-command-detail=\"Warning\"", refreshed, StringComparison.Ordinal);
        Assert.DoesNotMatch(FollowUrl(), refreshed);
    }

    [Fact]
    public async Task TheCheck_AnswersOnlyTheTenantsOwnConnection()
    {
        var store = new ScriptedStoreClient();
        await using var web = await StartAsync(store);
        using var owner = await SignInAsync(web, UserRole.Owner);

        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"{CardPath(BetaConnectionId)}/status")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"{CardPath(Guid.NewGuid())}/status")).StatusCode);
        var plain = await AssertOkAsync(web, await owner.GetAsync($"{CardPath(ConnectionId)}/status"));
        Assert.DoesNotMatch(FollowUrl(), plain);
        Assert.Empty(store.Calls);
    }

    [Fact]
    public async Task AChangeMadeOutsideWasla_ShowsTheDriftBadge_OnTheReadThatFoundIt()
    {
        var store = new ScriptedStoreClient();
        await using var web = await StartAsync(store);
        using var owner = await SignInAsync(web, UserRole.Owner);
        var card = await AssertOkAsync(web, await owner.GetAsync(CardPath(ConnectionId)));
        Assert.Contains("data-branch-feedback=\"Success\"", await AssertOkAsync(web, await PostStatusAsync(owner, card, "Closed")), StringComparison.Ordinal);

        // Reopened in the seller panel.
        store.Branches["STORE-1"] = PlatformBranchStatus.Open;
        var drifted = await AssertOkAsync(web, await owner.GetAsync(CardPath(ConnectionId)));

        Assert.Contains("data-command-badge=\"Drifted\"", drifted, StringComparison.Ordinal);
        Assert.Contains("data-branch-observed=\"Open\"", drifted, StringComparison.Ordinal);
        Assert.Contains("data-branch-desired=\"Closed\"", drifted, StringComparison.Ordinal);
        Assert.Equal(1, store.Writes);
    }

    [Fact]
    public async Task ARecorderThatFails_LeavesTheCardWorking()
    {
        var store = new ScriptedStoreClient();
        await using var web = await StartAsync(store, services =>
        {
            services.RemoveAll<IPlatformTargetObservationRecorder>();
            services.AddScoped<IPlatformTargetObservationRecorder, FailingRecorder>();
        });
        using var owner = await SignInAsync(web, UserRole.Owner);

        var card = await AssertOkAsync(web, await owner.GetAsync(CardPath(ConnectionId)));

        Assert.Contains("data-branch-observed=\"Open\"", card, StringComparison.Ordinal);
        Assert.Contains("data-branch-feedback=\"Success\"", await AssertOkAsync(web, await PostStatusAsync(owner, card, "Closed")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSameFormPostedTwice_IsOneCommand()
    {
        var store = new ScriptedStoreClient();
        await using var web = await StartAsync(store);
        using var owner = await SignInAsync(web, UserRole.Owner);
        var card = await AssertOkAsync(web, await owner.GetAsync(CardPath(ConnectionId)));

        await AssertOkAsync(web, await PostStatusAsync(owner, card, "Closed"));
        var repeat = await AssertOkAsync(web, await PostStatusAsync(owner, card, "Closed"));

        Assert.Contains("data-branch-feedback=\"Success\"", repeat, StringComparison.Ordinal);
        Assert.Single(Commands(web));
        Assert.Equal(1, store.Writes);
    }

    [Fact]
    public async Task ABusyConnection_IsRefusedWithTheBusyMessage_AndNothingIsSent()
    {
        var store = new ScriptedStoreClient();
        await using var web = await StartAsync(store, services =>
        {
            services.RemoveAll<IPlatformCommandService>();
            services.AddScoped<IPlatformCommandService>(_ => new AnsweringCommands(new PlatformCommandResult(PlatformCommandAnswer.Busy)));
        });
        using var owner = await SignInAsync(web, UserRole.Owner);
        var card = await AssertOkAsync(web, await owner.GetAsync(CardPath(ConnectionId)));

        var status = await AssertOkAsync(web, await PostStatusAsync(owner, card, "Closed"));

        Assert.Contains("data-branch-feedback=\"Warning\"", status, StringComparison.Ordinal);
        Assert.Contains("Another operation is running on this branch. Try again shortly.", status, StringComparison.Ordinal);
        Assert.Equal(0, store.Writes);
    }

    [Fact]
    public async Task AnotherTenantsConnection_GetsTheAnswerOfAnUnknownOne_AndNothingRuns()
    {
        var store = new ScriptedStoreClient();
        await using var web = await StartAsync(store);
        using var owner = await SignInAsync(web, UserRole.Owner);
        var card = await AssertOkAsync(web, await owner.GetAsync(CardPath(ConnectionId)));
        var readsBefore = store.Reads;

        foreach (var id in new[] { BetaConnectionId, Guid.NewGuid() })
        {
            var read = await owner.GetAsync(CardPath(id));
            Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
            Assert.Equal(string.Empty, await read.Content.ReadAsStringAsync(Ct));

            var write = await owner.PostFormAsync($"{CardPath(id)}/status", Fields(card, "Closed"));
            Assert.Equal(HttpStatusCode.NotFound, write.StatusCode);
            Assert.Equal(string.Empty, await write.Content.ReadAsStringAsync(Ct));
        }

        Assert.Equal(readsBefore, store.Reads);
        Assert.Equal(0, store.Writes);
        AssertNoCommand(web);
        AssertNoCommand(web, web.BetaId);
        using var beta = Open(web, web.BetaId);
        Assert.Empty(beta.PlatformTargetStates);
    }

    [Theory]
    [InlineData("Active")]
    [InlineData("open")]
    [InlineData("")]
    public async Task ATargetOtherThanOpenOrClosed_IsABadRequest(string target)
    {
        var store = new ScriptedStoreClient();
        await using var web = await StartAsync(store);
        using var owner = await SignInAsync(web, UserRole.Owner);
        var card = await AssertOkAsync(web, await owner.GetAsync(CardPath(ConnectionId)));

        Assert.Equal(HttpStatusCode.BadRequest, (await PostStatusAsync(owner, card, target)).StatusCode);
        Assert.Equal(0, store.Writes);
        AssertNoCommand(web);
    }

    [Fact]
    public async Task TheEntryPage_ListsEachConnection_AndTheNavigationLinksToIt_ForOwnerAndManager()
    {
        var store = new ScriptedStoreClient();
        await using var web = await StartAsync(store);
        web.Tenants.Seed(web.AlphaId, db => db.PlatformConnections.Add(Connection(platform: FoodPlatform.Yemeksepeti, storeId: "YS-1", isActive: false)));

        foreach (var role in new[] { UserRole.Owner, UserRole.Manager })
        {
            using var user = await SignInAsync(web, role);
            var page = await AssertOkAsync(web, await user.GetAsync("/platform-management"));

            Assert.Contains($"data-read-url=\"{CardPath(ConnectionId)}\"", page, StringComparison.Ordinal);
            // The managed connection gets a branch card; the inactive one is listed apart, with its notice.
            Assert.Single(CardFrames().Matches(page));
            Assert.Single(OtherConnections().Matches(page));
            // The connections page admits the Owner only, so only the Owner is offered its link beside the list.
            Assert.Equal(role == UserRole.Owner, page.Contains("<a class=\"wasla-btn wasla-btn--quiet\" href=\"/platform-connections\">", StringComparison.Ordinal));
            Assert.Contains("This platform connection is inactive.", page, StringComparison.Ordinal);
            // An inactive Yemeksepeti connection gets no Partner panel text (WAS-349).
            Assert.DoesNotContain("data-menu-partner-panel", page, StringComparison.Ordinal);
            Assert.Contains("href=\"/platform-management\"", page, StringComparison.Ordinal);
            // The page itself reads no provider; each card reads its branch over HTTP.
            Assert.Equal(0, store.Reads);
        }

        using var kitchen = await SignInAsync(web, UserRole.Kitchen);
        var orders = await AssertOkAsync(web, await kitchen.GetAsync("/orders"));
        Assert.DoesNotContain("href=\"/platform-management\"", orders, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("en-US", "Platforms")]
    [InlineData("tr-TR", "Platformlar")]
    [InlineData("ar-SA", "المنصات")]
    [InlineData("ru-RU", "Платформы")]
    public async Task WithNoBranchCard_TheListIsHeadedPlatforms_InEveryCulture(string culture, string heading)
    {
        var store = new ScriptedStoreClient();
        await using var web = await StartAsync(store);
        // The tenant's only connection is inactive, so no branch is managed and every connection is in the list.
        web.Tenants.Seed(web.AlphaId, db => db.PlatformConnections.Single(c => c.Id == ConnectionId).IsActive = false);
        using var owner = await SignInAsync(web, UserRole.Owner);
        owner.Cookies[CookieRequestCultureProvider.DefaultCookieName] =
            Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)));

        var page = await AssertOkAsync(web, await owner.GetAsync("/platform-management"));

        Assert.Empty(CardFrames().Matches(page));
        Assert.Single(OtherConnections().Matches(page));
        // A key missing from the culture's resources would be shown as its own name.
        Assert.Equal(heading, WebUtility.HtmlDecode(OthersHeading().Match(page).Groups[1].Value));
    }

    /// <summary>
    /// WAS-349 (C): an active Yemeksepeti connection without a branch card (as in Real mode, where Wasla registers no
    /// Yemeksepeti branch client) is listed with its "Menu and products": its menu is edited in the Yemeksepeti Partner
    /// panel, named, not linked. Trendyol GO's card keeps its menu section and link, with no Partner panel text.
    /// </summary>
    [Fact]
    public async Task AListedYemeksepetiConnection_SaysItsMenuIsEditedInThePartnerPanel_WithoutALink()
    {
        var store = new ScriptedStoreClient();
        await using var web = await StartAsync(store);
        var yemeksepeti = Connection(platform: FoodPlatform.Yemeksepeti, storeId: "YS-1");
        web.Tenants.Seed(web.AlphaId, db => db.PlatformConnections.Add(yemeksepeti));

        foreach (var role in new[] { UserRole.Owner, UserRole.Manager })
        {
            using var user = await SignInAsync(web, role);
            var page = await AssertOkAsync(web, await user.GetAsync("/platform-management"));

            // The item runs to the next item or the list's end (its badges are a list of their own).
            var item = Regex.Match(
                page,
                $"<li class=\"wasla-branch-others__item\" data-connection-id=\"{yemeksepeti.Id:D}\">.*?(?=<li class=\"wasla-branch-others__item\"|</ul>\\s*</section>)",
                RegexOptions.Singleline);
            Assert.True(item.Success, $"{role}: Yemeksepeti is not listed.");
            var menu = Regex.Match(item.Value, "<div class=\"wasla-branch-others__menu\" data-menu-partner-panel>.*?</div>", RegexOptions.Singleline);
            Assert.True(menu.Success, $"{role}: no Menu and products text.");
            Assert.Contains("<p class=\"wasla-branch-others__menu-title\">Menu and products</p>", menu.Value, StringComparison.Ordinal);
            Assert.Contains("You can edit your Yemeksepeti menu in the Yemeksepeti Partner panel.", menu.Value, StringComparison.Ordinal);
            Assert.DoesNotContain("<a", item.Value, StringComparison.Ordinal);
            Assert.Single(Regex.Matches(page, "data-menu-partner-panel"));

            // Trendyol GO's card: its menu section and link as before.
            Assert.Single(CardFrames().Matches(page));
            Assert.Contains($"href=\"/platform-management/connections/{ConnectionId:D}/menu\"", page, StringComparison.Ordinal);
            Assert.Equal(0, store.Reads);
        }
    }

    /// <summary>
    /// WAS-349 (C): a Yemeksepeti connection with a branch card (as in Mock mode) has its "Menu and products" section where
    /// Trendyol GO has its own, with the Partner panel text and without the menu link. Deactivated, it has neither.
    /// </summary>
    [Fact]
    public async Task AYemeksepetiBranchCard_HasMenuAndProducts_WithThePartnerPanelText_AndNoMenuLink()
    {
        var store = new ScriptedStoreClient();
        await using var web = await StartAsync(store, services =>
            services.AddSingleton<IPlatformStoreClient>(new ScriptedStoreClient(Wasla.Integrations.Platform.ProviderPlatform.Yemeksepeti)));
        var yemeksepeti = Connection(platform: FoodPlatform.Yemeksepeti, storeId: "YS-1");
        web.Tenants.Seed(web.AlphaId, db => db.PlatformConnections.Add(yemeksepeti));
        using var manager = await SignInAsync(web, UserRole.Manager);

        var page = await AssertOkAsync(web, await manager.GetAsync("/platform-management"));

        var cards = BranchSections(page);
        Assert.Equal(2, cards.Count);
        var yemeksepetiCard = Assert.Single(cards, c => c.Contains($"data-connection-id=\"{yemeksepeti.Id:D}\"", StringComparison.Ordinal));
        var trendyolCard = Assert.Single(cards, c => c.Contains($"data-connection-id=\"{ConnectionId:D}\"", StringComparison.Ordinal));
        var section = Regex.Match(
            yemeksepetiCard, "<section class=\"wasla-surface wasla-branch-panel wasla-branch-menu\"[^>]*data-menu-partner-panel>.*?</section>", RegexOptions.Singleline);
        Assert.True(section.Success, "The Yemeksepeti card has no Menu and products section.");
        Assert.Matches("<h3 class=\"wasla-branch-panel__title\" id=\"branch-[0-9a-f]{32}-menu\">Menu and products</h3>", section.Value);
        Assert.Contains(
            "<p class=\"wasla-branch-panel__note\">You can edit your Yemeksepeti menu in the Yemeksepeti Partner panel.</p>", section.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("<a", section.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("data-menu-link", yemeksepetiCard, StringComparison.Ordinal);
        Assert.Contains("data-menu-link", trendyolCard, StringComparison.Ordinal);
        Assert.DoesNotContain("data-menu-partner-panel", trendyolCard, StringComparison.Ordinal);
        Assert.Equal(0, store.Reads);

        web.Tenants.Seed(web.AlphaId, db => db.PlatformConnections.Single(c => c.Id == yemeksepeti.Id).IsActive = false);
        var deactivated = await AssertOkAsync(web, await manager.GetAsync("/platform-management"));
        Assert.DoesNotContain("data-menu-partner-panel", deactivated, StringComparison.Ordinal);
    }

    /// <summary>WAS-349: a tenant without a Yemeksepeti connection sees the branch page as before, with no Partner panel text.</summary>
    [Fact]
    public async Task WithoutAYemeksepetiConnection_TheEntryPageHasNoPartnerPanelText()
    {
        var store = new ScriptedStoreClient();
        await using var web = await StartAsync(store);
        using var owner = await SignInAsync(web, UserRole.Owner);

        var page = await AssertOkAsync(web, await owner.GetAsync("/platform-management"));

        Assert.Single(CardFrames().Matches(page));
        Assert.Empty(OtherConnections().Matches(page));
        Assert.Contains($"href=\"/platform-management/connections/{ConnectionId:D}/menu\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-menu-partner-panel", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Partner panel", page, StringComparison.Ordinal);
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------

    /// <summary>Each branch card's frame, from its opening tag to the next card's or the end of the page.</summary>
    private static IReadOnlyList<string> BranchSections(string page)
    {
        var starts = CardFrames().Matches(page).Select(m => m.Index).ToList();
        return starts.Select((start, i) => page[start..(i + 1 < starts.Count ? starts[i + 1] : page.Length)]).ToList();
    }

    private static string CardPath(Guid connectionId) => $"/platform-management/connections/{connectionId}/branch";

    private static Task<HttpResponseMessage> PostStatusAsync(TenantSessionClient client, string html, string target) =>
        client.PostFormAsync($"{CardPath(ConnectionId)}/status", Fields(html, target));

    /// <summary>The form as the card rendered it: its antiforgery token and idempotency key, and the pressed button's target.</summary>
    private static KeyValuePair<string, string>[] Fields(string html, string target) =>
    [
        new("__RequestVerificationToken", WebUtility.HtmlDecode(TokenField().Match(html).Groups[1].Value)),
        new("idempotencyKey", KeyField().Match(html).Groups[1].Value),
        new("targetStatus", target)
    ];

    /// <summary>
    /// A host with one active connection in alpha and in beta, the scripted <paramref name="store"/> as the only branch
    /// client and the Mock menu client.
    /// </summary>
    private static async Task<Host> StartAsync(
        ScriptedStoreClient store,
        Action<IServiceCollection>? configure = null)
    {
        var storage = new TenantSessionStorage();
        try
        {
            var web = await TenantSessionWebHost.StartAsync(
                sharedDataProtectionKeys: storage.Keys,
                configuration: new Dictionary<string, string?>
                {
                    // Several sign-ins from one client network in one test.
                    ["AuthenticationRateLimiting:TenantLogin:PermitLimit"] = "10000"
                },
                configureServices: services =>
                {
                    services.RemoveAll<IPlatformStoreClient>();
                    services.AddSingleton<IPlatformStoreClient>(store);
                    configure?.Invoke(services);
                },
                storage: storage);

            var alpha = Connection();
            alpha.Id = ConnectionId;
            web.Tenants.Seed(web.AlphaId, db => db.PlatformConnections.Add(alpha));
            var beta = Connection(storeId: "BETA-STORE");
            beta.Id = BetaConnectionId;
            web.Tenants.Seed(web.BetaId, db => db.PlatformConnections.Add(beta));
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

        public Guid AlphaId => Web.AlphaId;

        public Guid BetaId => Web.BetaId;

        public RecordingTenantDbFactory Tenants => Web.Tenants;

        public CapturingLoggerProvider Logs => Web.Logs;

        public async ValueTask DisposeAsync()
        {
            await Web.DisposeAsync();
            storage.Dispose();
        }
    }

    private static async Task<TenantSessionClient> SignInAsync(Host host, UserRole role)
    {
        var email = $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@example.test";
        host.Web.SeedUser(host.AlphaId, email, role);
        var client = host.Web.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(email);
        return client;
    }

    private static async Task<string> AssertOkAsync(Host host, HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"{(int)response.StatusCode} for {response.RequestMessage?.RequestUri?.PathAndQuery}. Log: {string.Join(" | ", host.Logs.Entries.TakeLast(8))}");
        return body;
    }

    private static TenantDbContext Open(Host host, Guid tenantId) =>
        new(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(host.Tenants.ConnectionStringFor(tenantId)).Options);

    /// <summary>Both branch actions as the card renders them while a command is under way (WAS-280).</summary>
    private static void AssertActionsDisabled(string html)
    {
        var actions = ActionButtons().Matches(html).Select(m => m.Value).ToList();
        Assert.NotEmpty(actions);
        Assert.All(actions, button =>
        {
            Assert.Contains("aria-disabled=\"true\"", button, StringComparison.Ordinal);
            Assert.Contains("aria-describedby=\"branch-progress-", button, StringComparison.Ordinal);
        });
    }

    /// <summary>What the Worker's verification read stores when it shows the target (PlatformCommandVerifier).</summary>
    private static void VerifyAsTheWorker(Host host, Guid commandId, PlatformTargetStatus shown)
    {
        using var db = Open(host, host.AlphaId);
        var now = DateTime.UtcNow;
        var command = db.PlatformCommands.Single(c => c.Id == commandId);
        command.Status = PlatformCommandStatus.Verified;
        command.Outcome = PlatformCommandOutcomes.Verified;
        command.ReadBackStatus = shown;
        command.ReadBackAt = now;
        command.VerificationAttempts++;
        command.NextReadAt = null;
        command.UpdatedAt = now;
        var target = db.PlatformTargetStates.Single(t => t.ConnectionId == command.ConnectionId && t.TargetKind == command.TargetKind);
        target.ObservedStatus = shown;
        target.ObservedAt = now;
        target.Reconciliation = PlatformTargetReconciliation.InSync;
        target.UpdatedAt = now;
        db.SaveChanges();
    }

    /// <summary>A command no Worker read: its next verification read is more than the screens' grace overdue.</summary>
    private static void OverdueAsWithoutAWorker(Host host, Guid commandId)
    {
        using var db = Open(host, host.AlphaId);
        var command = db.PlatformCommands.Single(c => c.Id == commandId);
        command.NextReadAt = DateTime.UtcNow - PlatformCommandWindow.ScreenWaitGrace - TimeSpan.FromSeconds(1);
        db.SaveChanges();
    }

    private static List<PlatformCommand> Commands(Host host)
    {
        using var db = Open(host, host.AlphaId);
        return [.. db.PlatformCommands];
    }

    private static void AssertNoCommand(Host host, Guid? tenantId = null)
    {
        using var db = Open(host, tenantId ?? host.AlphaId);
        Assert.Empty(db.PlatformCommands);
    }

    private sealed class FailingRecorder : IPlatformTargetObservationRecorder
    {
        public Task<PlatformTargetObservationResult> RecordAsync(Guid tenantId, PlatformTargetObservationReport report, CancellationToken ct) =>
            throw new InvalidOperationException("the tenant database is busy");

        public Task RecordProductsAsync(Guid tenantId, PlatformProductObservationsReport report, CancellationToken ct) =>
            throw new InvalidOperationException("The branch card records one target.");
    }

    private sealed class AnsweringCommands(PlatformCommandResult answer) : IPlatformCommandService
    {
        public Task<PlatformCommandResult> SetBranchStatusAsync(PlatformBranchCommandRequest request, CancellationToken ct) => Task.FromResult(answer);

        public Task<PlatformCommandResult> SetProductSaleStatusAsync(PlatformProductCommandRequest request, CancellationToken ct) => Task.FromResult(answer);
    }

    [GeneratedRegex("data-branch-follow-url=\"([^\"]+)\"")]
    private static partial Regex FollowUrl();

    [GeneratedRegex("<button type=\"button\"[^>]*data-branch-action=\"(?:open|close)\"[^>]*>")]
    private static partial Regex ActionButtons();

    [GeneratedRegex("name=\"idempotencyKey\" value=\"([0-9a-f]{32})\"")]
    private static partial Regex KeyField();

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex TokenField();

    [GeneratedRegex("<tr data-branch-day=\"(\\w+)\">")]
    private static partial Regex DayRows();

    [GeneratedRegex("data-branch-next-day")]
    private static partial Regex NextDayMarks();

    [GeneratedRegex("<section class=\"wasla-branch\"[^>]*data-branch-card")]
    private static partial Regex CardFrames();

    [GeneratedRegex("<li class=\"wasla-branch-others__item\" data-connection-id=")]
    private static partial Regex OtherConnections();

    [GeneratedRegex("<h2 class=\"wasla-branch-others__title\" id=\"platform-management-others\">([^<]*)</h2>")]
    private static partial Regex OthersHeading();
}
