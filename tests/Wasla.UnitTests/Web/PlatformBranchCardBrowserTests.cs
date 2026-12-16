using System.Text.Json;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.PlatformManagement;
using Xunit;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-273: the branch card in a real headless browser against <see cref="TenantVisualWebHost"/> (real controllers,
/// views, scripts and Application services over SQLite) with the rollout gate open for the test tenant and a scripted
/// Trendyol GO branch client in place of the provider. It covers Open, Close with its confirmation, "result uncertain",
/// a refresh that neither adds listeners nor breaks an open confirmation, keyboard use and status announcements, and
/// Arabic right to left at phone width. Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class PlatformBranchCardBrowserTests : IAsyncLifetime
{
    private const string Page = "/platform-management";

    // Records what the page sends: every command post with its form, every card read (a provider read) and every check of
    // a command under way (WAS-280, Wasla's database only).
    private const string Recorder = """
        window.__posts = [];
        window.__reads = 0;
        window.__checks = 0;
        window.__checksDone = 0;
        const realFetch = window.fetch.bind(window);
        window.fetch = (url, options) => {
          const text = String((url && url.url) || url);
          if (options && options.method === 'POST') window.__posts.push({ url: text, body: String(options.body || '') });
          else if (text.endsWith('/branch')) window.__reads++;
          else if (text.indexOf('/branch/status?command=') !== -1) {
            window.__checks++;
            return realFetch(url, options).finally(() => { window.__checksDone++; });
          }
          return realFetch(url, options);
        };
        """;

    // Makes the page stop following a command 1.5 s after it started (the page's own limit is ten minutes), so a test can
    // let the following run out while the tab is hidden.
    private const string ShortFollowing = """
        Object.defineProperty(window, 'waslaPlatformBranchOptions', {
          configurable: true,
          get() { return window.__branchOptions; },
          set(value) { if (value) value.followMaxMs = 1500; window.__branchOptions = value; }
        });
        """;

    private static readonly PlatformWeeklyHours Week = new(
    [
        new(DayOfWeek.Monday, new TimeOnly(10, 0), new TimeOnly(22, 0)),
        new(DayOfWeek.Tuesday, new TimeOnly(10, 0), new TimeOnly(22, 0)),
        new(DayOfWeek.Wednesday, new TimeOnly(10, 0), new TimeOnly(22, 0)),
        new(DayOfWeek.Thursday, new TimeOnly(10, 0), new TimeOnly(22, 0)),
        new(DayOfWeek.Friday, new TimeOnly(10, 0), new TimeOnly(23, 59)),
        new(DayOfWeek.Saturday, new TimeOnly(0, 0), new TimeOnly(1, 0)),
        new(DayOfWeek.Saturday, new TimeOnly(10, 0), new TimeOnly(23, 0))
    ]);

    private readonly ScriptedStoreClient _store = new();
    private TenantVisualWebHost _host = null!;

    public PlatformBranchCardBrowserTests() =>
        // The platform shows the branch's current state (open until a write applies), its name and its week.
        _store.OnRead = connection => Task.FromResult(PlatformCallResult<PlatformBranch>.Success(new PlatformBranch(
            connection.StoreId,
            "Kadıköy",
            _store.Branches.GetValueOrDefault(connection.StoreId, PlatformBranchStatus.Open),
            Week)));

    public async ValueTask InitializeAsync() =>
        _host = await TenantVisualWebHost.StartAsync(
            configuration: new Dictionary<string, string?>
            {
                ["Wasla:PlatformManagement:Enabled"] = "true",
                ["Wasla:PlatformManagement:TenantIds:0"] = TenantVisualWebHost.TenantId.ToString()
            },
            configureServices: services =>
            {
                services.RemoveAll<IPlatformStoreClient>();
                services.AddSingleton<IPlatformStoreClient>(_store);
            });

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task Close_AsksFirst_EscapeSendsNothing_AndOpenAndClose_ShowOnlyWhatWasReadBack()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadAsync(browser, ct);

        var card = await CardAsync(browser, ct);
        Assert.Equal("Open", card.GetProperty("observed").GetString());
        Assert.True(card.GetProperty("hasTime").GetBoolean(), $"The read time is missing: {card}");
        Assert.Equal(["close"], Actions(card));
        Assert.Equal(7, card.GetProperty("days").GetInt32());
        Assert.True(await browser.EvaluateAsync<bool>("!!document.querySelector('a.nav-link.active[href=\"/platform-management\"]')", ct),
            "The sidebar does not lead to the page.");

        // Figma Ö1-D1 on a wide page: the platforms list beside the card repeats what the card shows, and holds no action.
        var platformName = Resource("tr-TR", "Orders.PlatformTrendyolGo");
        var row = await RowAsync(browser, ct);
        Assert.True(row.GetProperty("shown").GetBoolean(), $"The platforms list is not shown at 1440 px: {row}");
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Branch.Open"), row.GetProperty("state").GetString());
        Assert.Equal("Kadıköy", row.GetProperty("branch").GetString());
        Assert.Equal(row.GetProperty("cardTime").GetString(), row.GetProperty("time").GetString());
        Assert.Equal(row.GetProperty("todayCell").GetString(), row.GetProperty("today").GetString());
        Assert.Equal(0, row.GetProperty("actions").GetInt32());
        Assert.True(row.GetProperty("besideCard").GetBoolean(), $"The card is not beside the list: {row}");
        Assert.Equal([Resource("tr-TR", "PlatformManagement.Branch.HoursDay"), platformName], row.GetProperty("hoursHead").EnumerateArray().Select(h => h.GetString()));

        // Keyboard: Enter on Close opens the confirmation, titled with the platform and the branch the platform reported;
        // Escape closes it, sends nothing and gives focus back.
        await FocusAsync(browser, "[data-branch-action=\"close\"]", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        var dialog = await DialogAsync(browser, ct);
        Assert.Equal(string.Format(Resource("tr-TR", "PlatformManagement.Branch.CloseConfirmTitle"), platformName, "Kadıköy"), dialog.GetProperty("title").GetString());
        Assert.Contains("Diğer platformların durumu değişmez.", dialog.GetProperty("body").GetString(), StringComparison.Ordinal);
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Branch.CloseConfirmBody"), dialog.GetProperty("body").GetString());
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Branch.CloseAction"), dialog.GetProperty("confirm").GetString());
        Assert.Equal("cancel", dialog.GetProperty("focused").GetString());
        await browser.PressKeyAsync("Escape", shift: false, ct);
        await WaitClosedAsync(browser, ct);
        Assert.True(await browser.WaitForAsync("document.activeElement && document.activeElement.getAttribute('data-branch-action') === 'close'", TimeSpan.FromSeconds(5), ct),
            "Focus did not return to Close.");
        Assert.Equal(0, await PostsAsync(browser, ct));
        Assert.Equal(0, _store.Writes);

        // Confirmed: one post; the card shows what the read-back showed, and says so.
        await ClickAsync(browser, "close", ct);
        await DialogAsync(browser, ct);
        await AcceptAsync(browser, ct);
        await WaitObservedAsync(browser, "Closed", ct);
        card = await CardAsync(browser, ct);
        Assert.Equal("Success", card.GetProperty("feedback").GetString());
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Command.VerifiedClosed"), card.GetProperty("feedbackText").GetString());
        Assert.Equal(["open"], Actions(card));
        Assert.Equal(1, await PostsAsync(browser, ct));
        Assert.Equal(1, _store.Writes);
        // The list's row follows the command's answer, not only a read.
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Branch.Closed"), (await RowAsync(browser, ct)).GetProperty("state").GetString());
        Assert.True(await browser.WaitForAsync("document.activeElement && document.activeElement.hasAttribute('data-branch-title')", TimeSpan.FromSeconds(5), ct),
            "Focus was lost when Close went away.");
        await WaitAnnouncedAsync(browser, Resource("tr-TR", "PlatformManagement.Command.VerifiedClosed"), ct);

        // Open asks nothing and sends at once, with a new key.
        await ClickAsync(browser, "open", ct);
        await WaitObservedAsync(browser, "Open", ct);
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Command.VerifiedOpen"), (await CardAsync(browser, ct)).GetProperty("feedbackText").GetString());
        var posts = await PostedKeysAsync(browser, ct);
        Assert.Equal(2, posts.Count);
        Assert.NotEqual(posts[0], posts[1]);
        Assert.Equal(2, _store.Writes);
        Assert.Equal([PlatformCommandStatus.Verified, PlatformCommandStatus.Verified], await CommandStatusesAsync(ct));
        Assert.Null(_host.ServerErrorsFor(Page));
    }

    [Fact]
    public async Task AWriteNotYetShown_AwaitsVerification_WithTheActionsDisabled_AndTheCardUpdatesItselfWhenTheWorkerVerifies()
    {
        var ct = TestContext.Current.CancellationToken;
        // The platform accepts the write, but its read still shows the branch open when the request reads it back.
        _store.OnWrite = (_, _) => Task.FromResult(PlatformCommandTestKit.Ok);
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadAsync(browser, ct);

        await ClickAsync(browser, "close", ct);
        await DialogAsync(browser, ct);
        await AcceptAsync(browser, ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-command-badge=\"AwaitingVerification\"]')", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + " Awaiting verification was not shown.");

        var card = await CardAsync(browser, ct);
        Assert.Equal("Open", card.GetProperty("observed").GetString());
        Assert.Equal("Info", card.GetProperty("feedback").GetString());
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Command.AwaitingVerification"), card.GetProperty("feedbackText").GetString());
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Command.Badge.AwaitingVerification"), card.GetProperty("badges")[0].GetString());
        Assert.Equal("Closed", card.GetProperty("desired").GetString());
        Assert.Equal(["close"], Actions(card));
        Assert.Equal(["close"], Disabled(card));
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Command.AwaitingVerification"), card.GetProperty("describedBy").GetString());
        Assert.True(card.GetProperty("following").GetBoolean());
        await WaitAnnouncedAsync(browser, Resource("tr-TR", "PlatformManagement.Command.AwaitingVerification"), ct);

        // The disabled action does nothing: no confirmation, no second command.
        await ClickAsync(browser, "close", ct);
        Assert.False(await browser.WaitForAsync("!!document.querySelector('#waslaConfirmDialog.show')", TimeSpan.FromSeconds(1), ct),
            "A disabled Close still asked for confirmation.");
        Assert.Equal(1, await PostsAsync(browser, ct));

        // The card checks Wasla on its own meanwhile, without reading the platform.
        Assert.True(await browser.WaitForAsync("window.__checks >= 1", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + " The card did not check the command again.");
        var providerReads = _store.Reads;

        // The Worker's verification read shows the branch closed; the page is not reloaded.
        _store.Branches[TenantVisualWebHost.TrendyolStoreId] = PlatformBranchStatus.Closed;
        await VerifyAsTheWorkerAsync(PlatformTargetStatus.Closed, ct);
        await WaitObservedAsync(browser, "Closed", ct);

        card = await CardAsync(browser, ct);
        Assert.Equal("Success", card.GetProperty("feedback").GetString());
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Command.VerifiedClosed"), card.GetProperty("feedbackText").GetString());
        Assert.Empty(card.GetProperty("badges").EnumerateArray());
        Assert.Equal(["open"], Actions(card));
        Assert.Empty(Disabled(card));
        Assert.False(card.GetProperty("following").GetBoolean());
        await WaitAnnouncedAsync(browser, Resource("tr-TR", "PlatformManagement.Command.VerifiedClosed"), ct);
        Assert.Equal(1, await browser.EvaluateAsync<int>("window.__reads", ct));
        Assert.Equal(providerReads, _store.Reads);
        Assert.Equal(1, _store.Writes);

        // Once the result is final the card stops checking.
        var checks = await browser.EvaluateAsync<int>("window.__checks", ct);
        Assert.False(await browser.WaitForAsync($"window.__checks > {checks}", TimeSpan.FromSeconds(7), ct), "The card kept checking after the result.");
        Assert.Null(_host.ServerErrorsFor(Page));
    }

    /// <summary>
    /// The timing behind the intermittent "The card did not show Closed" (WAS-280): the Worker's verification commits
    /// between the two reads of one check, forced here by <see cref="WriteBetweenTheCheckReads"/>. That check may show the
    /// branch closed while the command still awaits verification, but it never ends the following on the open branch: the
    /// next check shows the result and ends it.
    /// </summary>
    [Fact]
    public async Task TheWorkersVerification_CommittedBetweenTheTwoReadsOfACheck_DoesNotLeaveTheCardOnTheOldState()
    {
        var ct = TestContext.Current.CancellationToken;
        _store.OnWrite = (_, _) => Task.FromResult(PlatformCommandTestKit.Ok);
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadAsync(browser, ct);
        await PressCloseAndAwaitAsync(browser, ct);
        var statusPath = await browser.EvaluateAsync<string>("document.querySelector('[data-branch-card] [data-branch-status]').closest('[data-branch-card]').getAttribute('data-read-url')", ct) + "/status";

        // The card's next check meets the Worker's verification between its two reads. The check after it waits at the
        // server, so the card keeps what that check answered until the test lets the next one go on.
        var between = new WriteBetweenTheCheckReads(async () =>
        {
            _store.Branches[TenantVisualWebHost.TrendyolStoreId] = PlatformBranchStatus.Closed;
            await VerifyAsTheWorkerAsync(PlatformTargetStatus.Closed, CancellationToken.None);
        });
        _host.InterceptTenantDatabase(between);
        between.Arm();
        await between.Ran.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        var next = _host.HoldNextRequest("GET", statusPath);
        Assert.True(await browser.WaitForAsync(
                "document.querySelector('[data-branch-observed]').getAttribute('data-branch-observed') === 'Closed' || !document.querySelector('[data-branch-status]').getAttribute('data-branch-follow-url')",
                TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + " The card did not take the answer of the check that met the verification.");

        // That check shows the closed branch, still awaiting verification, and keeps following.
        var met = await CardAsync(browser, ct);
        Assert.True(met.GetProperty("following").GetBoolean(), $"The check that met the verification ended the following: {met}");
        Assert.Equal("Closed", met.GetProperty("observed").GetString());
        Assert.Equal("Info", met.GetProperty("feedback").GetString());
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Command.AwaitingVerification"), met.GetProperty("feedbackText").GetString());
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Command.Badge.AwaitingVerification"), met.GetProperty("badges")[0].GetString());
        Assert.Equal(["open"], Actions(met));
        Assert.Equal(["open"], Disabled(met));

        // The next check reads the result: the card shows it and ends the following.
        await next.Reached.WaitAsync(TimeSpan.FromSeconds(15), ct);
        next.Release();
        await WaitObservedAsync(browser, "Closed", ct);
        var card = await CardAsync(browser, ct);
        Assert.Equal("Success", card.GetProperty("feedback").GetString());
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Command.VerifiedClosed"), card.GetProperty("feedbackText").GetString());
        Assert.Empty(card.GetProperty("badges").EnumerateArray());
        Assert.Equal(["open"], Actions(card));
        Assert.Empty(Disabled(card));
        await WaitAnnouncedAsync(browser, Resource("tr-TR", "PlatformManagement.Command.VerifiedClosed"), ct);
        var checks = await browser.EvaluateAsync<int>("window.__checks", ct);
        Assert.False(await browser.WaitForAsync($"window.__checks > {checks}", TimeSpan.FromSeconds(7), ct), "The card kept checking after the result.");
        Assert.Equal(1, _store.Writes);
        Assert.Null(_host.ServerErrorsFor(Page));
    }

    [Fact]
    public async Task AfterAReload_TheCardFollowsTheCommandAgain_AndShowsResultUncertainOnceItRunsOut_ThenPressingAgainSendsANewCommand()
    {
        var ct = TestContext.Current.CancellationToken;
        // The platform accepts every write, but its reads keep showing the branch open, and no Worker reads the command.
        _store.OnWrite = (_, _) => Task.FromResult(PlatformCommandTestKit.Ok);
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadAsync(browser, ct);
        await ClickAsync(browser, "close", ct);
        await DialogAsync(browser, ct);
        await AcceptAsync(browser, ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-command-badge=\"AwaitingVerification\"]')", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + " Awaiting verification was not shown.");

        // A reload follows the command under way again.
        await LoadAsync(browser, ct);
        var card = await CardAsync(browser, ct);
        Assert.Equal("Info", card.GetProperty("detail").GetString());
        Assert.Equal(["close"], Disabled(card));
        Assert.True(card.GetProperty("following").GetBoolean());

        // No Worker read it: its next read is now more than a minute overdue.
        await OverdueAsWithoutAWorkerAsync(ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-command-badge=\"ResultUncertain\"]')", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + " Result uncertain was not shown when the verification ran out.");

        card = await CardAsync(browser, ct);
        Assert.Equal("Open", card.GetProperty("observed").GetString());
        Assert.True(card.GetProperty("hasTime").GetBoolean(), $"Result uncertain without the time of the read: {card}");
        Assert.Equal("Warning", card.GetProperty("feedback").GetString());
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Command.ResultUncertain"), card.GetProperty("feedbackText").GetString());
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Command.Badge.ResultUncertain"), card.GetProperty("badges")[0].GetString());
        Assert.Equal(["close"], Actions(card));
        Assert.Empty(Disabled(card));
        Assert.False(card.GetProperty("following").GetBoolean());
        await WaitAnnouncedAsync(browser, Resource("tr-TR", "PlatformManagement.Command.ResultUncertain"), ct);

        // Press again: a new command, with the new key the answer carried.
        await ClickAsync(browser, "close", ct);
        await DialogAsync(browser, ct);
        await AcceptAsync(browser, ct);
        Assert.True(await browser.WaitForAsync("window.__posts.length === 1 && !document.querySelector('[data-branch-status][aria-busy]') && !!document.querySelector('[data-command-badge=\"AwaitingVerification\"]')", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + " The second press did not finish.");
        Assert.Equal(2, _store.Writes);
        Assert.Equal([PlatformCommandStatus.Superseded, PlatformCommandStatus.Unknown], await CommandStatusesAsync(ct));
        Assert.Null(_host.ServerErrorsFor(Page));
    }

    [Fact]
    public async Task BackInTheTab_AfterTheFollowingRanOutWhileHidden_TheCardReadsWaslaAgain_AndShowsTheResult()
    {
        var ct = TestContext.Current.CancellationToken;
        _store.OnWrite = (_, _) => Task.FromResult(PlatformCommandTestKit.Ok);
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct, ShortFollowing);
        await LoadAsync(browser, ct);
        await ClickAsync(browser, "close", ct);
        await DialogAsync(browser, ct);
        await AcceptAsync(browser, ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-command-badge=\"AwaitingVerification\"]')", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + " Awaiting verification was not shown.");

        // The tab is hidden: nothing is checked, and the following runs out (1.5 s here) at its first due check. A check
        // that started before the tab was hidden finishes first, so it reads the command before the Worker's result.
        await SetTabHiddenAsync(browser, hidden: true, ct);
        await WaitChecksSettledAsync(browser, ct);
        var checks = await browser.EvaluateAsync<int>("window.__checks", ct);

        // Meanwhile the Worker's verification read shows the branch closed.
        _store.Branches[TenantVisualWebHost.TrendyolStoreId] = PlatformBranchStatus.Closed;
        await VerifyAsTheWorkerAsync(PlatformTargetStatus.Closed, ct);
        Assert.False(await browser.WaitForAsync($"window.__checks > {checks}", TimeSpan.FromSeconds(7), ct), "A hidden tab checked the command.");
        var card = await CardAsync(browser, ct);
        Assert.Equal("Open", card.GetProperty("observed").GetString());
        Assert.Equal(["close"], Disabled(card));
        var providerReads = _store.Reads;

        // Back in the tab: the card reads Wasla at once and shows the result, without a reload or a provider read.
        await SetTabHiddenAsync(browser, hidden: false, ct);
        await WaitObservedAsync(browser, "Closed", ct);

        card = await CardAsync(browser, ct);
        Assert.Equal("Success", card.GetProperty("feedback").GetString());
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Command.VerifiedClosed"), card.GetProperty("feedbackText").GetString());
        Assert.Empty(card.GetProperty("badges").EnumerateArray());
        Assert.Equal(["open"], Actions(card));
        Assert.Empty(Disabled(card));
        Assert.False(card.GetProperty("following").GetBoolean());
        await WaitAnnouncedAsync(browser, Resource("tr-TR", "PlatformManagement.Command.VerifiedClosed"), ct);
        Assert.Equal(checks + 1, await browser.EvaluateAsync<int>("window.__checks", ct));
        Assert.Equal(1, await browser.EvaluateAsync<int>("window.__reads", ct));
        Assert.Equal(providerReads, _store.Reads);
        Assert.Null(_host.ServerErrorsFor(Page));
    }

    // ---- WAS-280 night checks: network outage, tab return, Arabic phone and keyboard ---------------------------------

    [Fact]
    public async Task NetworkOutage_WhileAwaitingVerification_TheCardShowsTheResultByItselfOnceTheNetworkIsBack()
    {
        var ct = TestContext.Current.CancellationToken;
        _store.OnWrite = (_, _) => Task.FromResult(PlatformCommandTestKit.Ok);
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadAsync(browser, ct);
        await PressCloseAndAwaitAsync(browser, ct);

        // The connection drops: the next check fails, and the Worker verifies the command meanwhile.
        await browser.SetOfflineAsync(true, ct);
        await WaitChecksSettledAsync(browser, ct);
        var checks = await browser.EvaluateAsync<int>("window.__checks", ct);
        Assert.True(await browser.WaitForAsync($"window.__checks > {checks} && window.__checksDone === window.__checks", TimeSpan.FromSeconds(15), ct),
            "No check was tried while offline.");
        _store.Branches[TenantVisualWebHost.TrendyolStoreId] = PlatformBranchStatus.Closed;
        await VerifyAsTheWorkerAsync(PlatformTargetStatus.Closed, ct);
        var offline = await CardAsync(browser, ct);
        Assert.Equal("Open", offline.GetProperty("observed").GetString());
        Assert.Equal(["close"], Disabled(offline));
        Assert.True(offline.GetProperty("following").GetBoolean());

        // Back online: the card shows the result without a reload, its actions open and the checks stop.
        await browser.SetOfflineAsync(false, ct);
        await WaitObservedAsync(browser, "Closed", ct);
        var card = await CardAsync(browser, ct);
        Assert.Equal("Success", card.GetProperty("feedback").GetString());
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Command.VerifiedClosed"), card.GetProperty("feedbackText").GetString());
        Assert.Empty(Disabled(card));
        Assert.False(card.GetProperty("following").GetBoolean());
        var after = await browser.EvaluateAsync<int>("window.__checks", ct);
        Assert.False(await browser.WaitForAsync($"window.__checks > {after}", TimeSpan.FromSeconds(7), ct), "The card kept checking after the result.");
        Assert.Equal(1, await browser.EvaluateAsync<int>("window.__reads", ct));
        Assert.Null(_host.ServerErrorsFor(Page));
    }

    [Fact]
    public async Task NetworkOutage_LongerThanTheFollowing_TheCardReadsWaslaAgainWhenTheNetworkIsBack()
    {
        var ct = TestContext.Current.CancellationToken;
        _store.OnWrite = (_, _) => Task.FromResult(PlatformCommandTestKit.Ok);
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct, ShortFollowing);
        await LoadAsync(browser, ct);
        await PressCloseAndAwaitAsync(browser, ct);

        // Offline past the following's limit (1.5 s here, ten minutes on a real page): the following ends at its next due
        // check, which fails. Then the Worker verifies the command.
        await browser.SetOfflineAsync(true, ct);
        await WaitFollowingStoppedAsync(browser, ct);
        _store.Branches[TenantVisualWebHost.TrendyolStoreId] = PlatformBranchStatus.Closed;
        await VerifyAsTheWorkerAsync(PlatformTargetStatus.Closed, ct);

        // Back online, tab visible all along: the card should read Wasla again and show the result without a reload.
        await browser.SetOfflineAsync(false, ct);
        Assert.True(await browser.WaitForAsync(
                "document.querySelector('[data-branch-observed]').getAttribute('data-branch-observed') === 'Closed'", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + " After the network came back the card still showed the command under way (no reload).");
        var card = await CardAsync(browser, ct);
        Assert.Equal("Success", card.GetProperty("feedback").GetString());
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Command.VerifiedClosed"), card.GetProperty("feedbackText").GetString());
        Assert.Empty(Disabled(card));
        Assert.False(card.GetProperty("following").GetBoolean());
        var after = await browser.EvaluateAsync<int>("window.__checks", ct);
        Assert.False(await browser.WaitForAsync($"window.__checks > {after}", TimeSpan.FromSeconds(7), ct), "The card kept checking after the result.");
        Assert.Equal(1, await browser.EvaluateAsync<int>("window.__reads", ct));
        Assert.Null(_host.ServerErrorsFor(Page));
    }

    [Fact]
    public async Task TabReturn_TheResultIsAnnouncedOnce_AndTheChecksStop()
    {
        var ct = TestContext.Current.CancellationToken;
        _store.OnWrite = (_, _) => Task.FromResult(PlatformCommandTestKit.Ok);
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadAsync(browser, ct);
        await PressCloseAndAwaitAsync(browser, ct);
        await RecordAnnouncementsAsync(browser, "[data-wasla-confirm-announcer]", ct);

        // Hidden while the Worker verifies: a hidden tab asks nothing (a check started before it was hidden finishes first).
        await SetTabHiddenAsync(browser, hidden: true, ct);
        await WaitChecksSettledAsync(browser, ct);
        var checks = await browser.EvaluateAsync<int>("window.__checks", ct);
        _store.Branches[TenantVisualWebHost.TrendyolStoreId] = PlatformBranchStatus.Closed;
        await VerifyAsTheWorkerAsync(PlatformTargetStatus.Closed, ct);
        Assert.False(await browser.WaitForAsync($"window.__checks > {checks}", TimeSpan.FromSeconds(7), ct), "A hidden tab checked the command.");

        // Back in the tab within the following's limit: one check, the result, one announcement, then no more checks.
        await SetTabHiddenAsync(browser, hidden: false, ct);
        await WaitObservedAsync(browser, "Closed", ct);
        var verified = Resource("tr-TR", "PlatformManagement.Command.VerifiedClosed");
        await WaitAnnouncedAsync(browser, verified, ct);
        Assert.False(await browser.WaitForAsync($"window.__checks > {checks + 1}", TimeSpan.FromSeconds(7), ct), "The card kept checking after the result.");
        Assert.Equal(checks + 1, await browser.EvaluateAsync<int>("window.__checks", ct));
        Assert.Equal(1, await browser.EvaluateAsync<int>($"window.__said.filter(t => t === {JsonSerializer.Serialize(verified)}).length", ct));
        Assert.Null(_host.ServerErrorsFor(Page));
    }

    [Fact]
    public async Task Arabic_AtPhoneWidth_TheAwaitingMessageFits_AndTheDisabledActionSendsNothingByKeyboard()
    {
        var ct = TestContext.Current.CancellationToken;
        _store.OnWrite = (_, _) => Task.FromResult(PlatformCommandTestKit.Ok);
        await using var browser = await BrowserAsync("ar-SA", 390, 844, ct);
        await LoadAsync(browser, ct);
        await PressCloseAndAwaitAsync(browser, ct);

        var layout = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const width = document.documentElement.clientWidth;
              const message = document.querySelector('[data-branch-feedback]');
              const box = message.getBoundingClientRect();
              const close = document.querySelector('[data-branch-action="close"]');
              const c = close.getBoundingClientRect();
              return {
                dir: document.documentElement.getAttribute('dir'),
                overflow: document.documentElement.scrollWidth > width,
                messageInside: box.left >= 0 && box.right <= width,
                message: message.textContent.trim(),
                closeInside: c.left >= 0 && c.right <= width,
                closeDisabled: close.getAttribute('aria-disabled') === 'true'
              };
            })()
            """, ct);
        Assert.Equal("rtl", layout.GetProperty("dir").GetString());
        Assert.False(layout.GetProperty("overflow").GetBoolean(), "The page scrolls sideways while awaiting verification.");
        Assert.True(layout.GetProperty("messageInside").GetBoolean(), "The awaiting message runs off the screen.");
        Assert.Equal(Resource("ar-SA", "PlatformManagement.Command.AwaitingVerification"), layout.GetProperty("message").GetString());
        Assert.True(layout.GetProperty("closeInside").GetBoolean());
        Assert.True(layout.GetProperty("closeDisabled").GetBoolean());

        // Enter and Space on the disabled action: no confirmation, no command.
        await FocusAsync(browser, "[data-branch-action=\"close\"]", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.False(await browser.WaitForAsync("!!document.querySelector('#waslaConfirmDialog.show')", TimeSpan.FromSeconds(1), ct), "Enter on a disabled Close asked to confirm.");
        await browser.PressKeyAsync(" ", shift: false, ct);
        Assert.False(await browser.WaitForAsync("!!document.querySelector('#waslaConfirmDialog.show')", TimeSpan.FromSeconds(1), ct), "Space on a disabled Close asked to confirm.");
        Assert.Equal(1, await PostsAsync(browser, ct));
        Assert.Equal(1, _store.Writes);
        Assert.Null(_host.ServerErrorsFor(Page));
    }

    /// <summary>Waits until the page has stopped following: no new check for seven seconds after the last one finished.</summary>
    private static async Task WaitFollowingStoppedAsync(HeadlessChromium browser, CancellationToken ct)
    {
        for (var i = 0; i < 6; i++)
        {
            await WaitChecksSettledAsync(browser, ct);
            var checks = await browser.EvaluateAsync<int>("window.__checks", ct);
            if (!await browser.WaitForAsync($"window.__checks > {checks}", TimeSpan.FromSeconds(7), ct))
                return;
        }

        Assert.Fail("The page kept checking past its limit.");
    }

    /// <summary>Waits until no check the page started is still on its way.</summary>
    private static async Task WaitChecksSettledAsync(HeadlessChromium browser, CancellationToken ct) =>
        Assert.True(await browser.WaitForAsync("window.__checksDone === window.__checks", TimeSpan.FromSeconds(15), ct), "A check never finished.");

    private async Task PressCloseAndAwaitAsync(HeadlessChromium browser, CancellationToken ct)
    {
        await ClickAsync(browser, "close", ct);
        await DialogAsync(browser, ct);
        await AcceptAsync(browser, ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-command-badge=\"AwaitingVerification\"]')", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + " Awaiting verification was not shown.");
    }

    /// <summary>Records every non-empty text the live region announces from now on, in window.__said.</summary>
    private static async Task RecordAnnouncementsAsync(HeadlessChromium browser, string selector, CancellationToken ct) =>
        Assert.True(await browser.EvaluateAsync<bool>($$"""
            (() => {
              window.__said = [];
              const region = document.querySelector({{JsonSerializer.Serialize(selector)}});
              new MutationObserver(() => { const text = region.textContent; if (text) window.__said.push(text); })
                .observe(region, { childList: true, characterData: true, subtree: true });
              return true;
            })()
            """, ct));

    [Fact]
    public async Task Refresh_AddsNoListener_AndARefreshBehindAnOpenConfirmation_DoesNotBreakIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadAsync(browser, ct);

        // Several refreshes, each read once per click: no listener was added by replacing the card.
        for (var i = 2; i <= 4; i++)
        {
            await ClickAsync(browser, "refresh", ct);
            Assert.True(await browser.WaitForAsync($"window.__reads === {i} && !document.querySelector('[data-branch-card][aria-busy]')", TimeSpan.FromSeconds(15), ct),
                $"Refresh {i - 1} did not read exactly once.");
        }
        Assert.Equal(4, _store.Reads);
        await WaitAnnouncedAsync(browser, string.Format(Resource("tr-TR", "PlatformManagement.Branch.StatusSummary"), Resource("tr-TR", "PlatformManagement.Branch.Open")), ct);

        // A read held at the server while the operator opens the Close confirmation; the platform closes the branch
        // meanwhile (as from its seller panel). The read lands behind the dialog.
        var readUrl = await browser.EvaluateAsync<string>("document.querySelector('[data-branch-card][data-read-url]:not([data-read-url=\"\"])').getAttribute('data-read-url')", ct);
        var hold = _host.HoldNextRequest("GET", readUrl);
        await ClickAsync(browser, "refresh", ct);
        await hold.Reached.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await ClickAsync(browser, "close", ct);
        await DialogAsync(browser, ct);
        _store.Branches[TenantVisualWebHost.TrendyolStoreId] = PlatformBranchStatus.Closed;
        hold.Release();

        Assert.True(await browser.WaitForAsync("document.querySelector('[data-branch-observed]').getAttribute('data-branch-observed') === 'Closed'", TimeSpan.FromSeconds(15), ct),
            "The held read did not update the card behind the dialog.");
        Assert.True(await browser.WaitForAsync("!document.querySelector('[data-wasla-confirm-notice]').hidden", TimeSpan.FromSeconds(5), ct),
            "The dialog did not say that Close is no longer offered.");
        var dialog = await browser.EvaluateAsync<JsonElement>("""
            (() => ({
              open: !!document.querySelector('#waslaConfirmDialog.show'),
              acceptHidden: document.querySelector('[data-wasla-confirm-accept]').hidden,
              notice: document.querySelector('[data-wasla-confirm-notice]').textContent,
              modals: document.querySelectorAll('.modal.show').length,
              backdrops: document.querySelectorAll('.modal-backdrop').length
            }))()
            """, ct);
        Assert.True(dialog.GetProperty("open").GetBoolean());
        Assert.True(dialog.GetProperty("acceptHidden").GetBoolean());
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Branch.ConfirmStale"), dialog.GetProperty("notice").GetString());
        Assert.Equal((1, 1), (dialog.GetProperty("modals").GetInt32(), dialog.GetProperty("backdrops").GetInt32()));

        await browser.EvaluateAsync<bool>("(() => { document.querySelector('[data-wasla-confirm-cancel]').click(); return true; })()", ct);
        await WaitClosedAsync(browser, ct);
        Assert.True(await browser.WaitForAsync("document.activeElement && document.activeElement.hasAttribute('data-branch-title')", TimeSpan.FromSeconds(5), ct),
            "Focus did not land in the card after its Close button went away.");
        Assert.Equal(0, await PostsAsync(browser, ct));

        // One click, one post: still exactly one listener after all the replacements.
        await ClickAsync(browser, "open", ct);
        await WaitObservedAsync(browser, "Open", ct);
        Assert.Equal(1, await PostsAsync(browser, ct));
        Assert.Equal(1, _store.Writes);
        Assert.Equal(1, await browser.EvaluateAsync<int>("document.querySelectorAll('[data-platform-branches][data-branch-bound]').length", ct));
    }

    [Fact]
    public async Task ACommandSentDuringARefresh_LeavesNothingBusy_AndALaterRefreshShowsDrift()
    {
        var ct = TestContext.Current.CancellationToken;
        _store.Branches[TenantVisualWebHost.TrendyolStoreId] = PlatformBranchStatus.Closed;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, ct);
        await LoadAsync(browser, ct);
        var readUrl = await browser.EvaluateAsync<string>("document.querySelector('[data-branch-card] [data-branch-status]').closest('[data-branch-card]').getAttribute('data-read-url')", ct);

        // A refresh is on its way when the operator presses Open; both requests are held at the server.
        var read = _host.HoldNextRequest("GET", readUrl);
        var write = _host.HoldNextRequest("POST", readUrl + "/status");
        await ClickAsync(browser, "refresh", ct);
        await read.Reached.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await ClickAsync(browser, "open", ct);
        await write.Reached.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal("true", await browser.EvaluateAsync<string>("document.querySelector('[data-branch-status]').getAttribute('aria-busy')", ct));

        write.Release();
        await WaitObservedAsync(browser, "Open", ct);
        read.Release();
        Assert.True(await browser.WaitForAsync("!document.querySelector('[data-branch-card][aria-busy]') && !document.querySelector('.wasla-branch-card__refresh.is-busy')", TimeSpan.FromSeconds(5), ct),
            "The overtaken refresh left the card busy.");

        // The platform closes the branch on its own: the next refresh says it changed outside Wasla.
        _store.Branches[TenantVisualWebHost.TrendyolStoreId] = PlatformBranchStatus.Closed;
        await ClickAsync(browser, "refresh", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-command-badge=\"Drifted\"]')", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + " Drift was not shown.");
        var card = await CardAsync(browser, ct);
        Assert.Equal("Closed", card.GetProperty("observed").GetString());
        Assert.Equal("Open", card.GetProperty("desired").GetString());
        Assert.Equal(Resource("tr-TR", "PlatformManagement.Command.Badge.Drifted"), card.GetProperty("badges")[0].GetString());
        Assert.Equal(1, _store.Writes);
    }

    [Fact]
    public async Task Arabic_RightToLeft_AtPhoneWidth_ReadsAndClosesWithLocalizedText()
    {
        var ct = TestContext.Current.CancellationToken;
        _store.OnRead = connection => Task.FromResult(PlatformCallResult<PlatformBranch>.Success(new PlatformBranch(
            connection.StoreId,
            "فرع كاديكوي",
            _store.Branches.GetValueOrDefault(connection.StoreId, PlatformBranchStatus.Open),
            new PlatformWeeklyHours(
            [
                new(DayOfWeek.Friday, new TimeOnly(18, 0), new TimeOnly(0, 0)),
                new(DayOfWeek.Saturday, new TimeOnly(0, 0), new TimeOnly(2, 0))
            ]))));
        await using var browser = await BrowserAsync("ar-SA", 390, 844, ct);
        await LoadAsync(browser, ct);

        var layout = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const card = document.querySelector('[data-branch-card][data-read-url]:not([data-read-url=\"\"])');
              const range = card.querySelector('.wasla-branch-hours__range');
              const refresh = card.querySelector('[data-branch-action="refresh"]');
              const rect = card.getBoundingClientRect();
              return {
                dir: document.documentElement.getAttribute('dir'),
                overflow: document.documentElement.scrollWidth - document.documentElement.clientWidth,
                cardInside: rect.left >= -1 && rect.right <= window.innerWidth + 1,
                rangeDir: range ? range.getAttribute('dir') : null,
                range: range ? range.textContent.trim() : null,
                state: card.querySelector('[data-branch-observed]').textContent.trim(),
                refreshName: refresh.getAttribute('aria-label'),
                title: card.querySelector('[data-branch-title]').textContent.trim()
              };
            })()
            """, ct);
        Assert.Equal("rtl", layout.GetProperty("dir").GetString());
        Assert.True(layout.GetProperty("overflow").GetInt32() <= 0, $"Sideways overflow at 390 px: {layout}");
        Assert.True(layout.GetProperty("cardInside").GetBoolean(), $"The card leaves the screen: {layout}");
        Assert.Equal("ltr", layout.GetProperty("rangeDir").GetString());
        Assert.Equal("18:00–02:00", layout.GetProperty("range").GetString());
        Assert.Equal(Resource("ar-SA", "PlatformManagement.Branch.Open"), layout.GetProperty("state").GetString());
        Assert.Equal(
            string.Format(Resource("ar-SA", "PlatformManagement.Branch.RefreshLabel"), layout.GetProperty("title").GetString()),
            layout.GetProperty("refreshName").GetString());

        await FocusAsync(browser, "[data-branch-action=\"close\"]", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        var dialog = await DialogAsync(browser, ct);
        Assert.Equal(
            string.Format(Resource("ar-SA", "PlatformManagement.Branch.CloseConfirmTitle"), Resource("ar-SA", "Orders.PlatformTrendyolGo"), "فرع كاديكوي"),
            dialog.GetProperty("title").GetString());
        Assert.Equal("فرع كاديكوي", dialog.GetProperty("identity").GetString());
        await AcceptAsync(browser, ct);
        await WaitObservedAsync(browser, "Closed", ct);
        Assert.Equal(Resource("ar-SA", "PlatformManagement.Command.VerifiedClosed"), (await CardAsync(browser, ct)).GetProperty("feedbackText").GetString());
        await WaitAnnouncedAsync(browser, Resource("ar-SA", "PlatformManagement.Command.VerifiedClosed"), ct);
        Assert.True(await browser.EvaluateAsync<int>("document.documentElement.scrollWidth - document.documentElement.clientWidth", ct) <= 0,
            "Sideways overflow after the answer.");
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The store status screen's colour hierarchy (Figma "Mağaza durumu", "Öneri · Görsel ayrım", owner's choice of
    /// 2026-12-13). The selected platform's row and today's row take the shared selection colour (#FFF4E8 in the light
    /// theme, 2026-12-14) with the accent edge at the reading start; the selected sidebar link takes the sidebar's own
    /// selected stone (#EAE5DE in the light theme) here and on the Dashboard. Table headings sit darker than the cards, the panel carries an accent line on top, a closed day reads in
    /// the main text colour, and the state is a compact badge at the end of its label's line (the owner's preview of
    /// 2026-12-14) in its own colour (open success, closed danger, an uncertain result warning), 15 px for every state at
    /// every width. A settled Open's mark pulses twice and rests within five seconds, and stays still under reduced motion
    /// (also with AdminLTE's global rule switched off); Closed and an uncertain result do not pulse. Text keeps 4.5:1 (the
    /// brand's white-on-orange primary button excepted) and keyboard focus on the branch's action is a solid ring at least
    /// 3:1 on the card.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", "light", 1440)]
    [InlineData("ar-SA", "light", 1440)]
    [InlineData("tr-TR", "dark", 390)]
    public async Task WhatIsSelected_TakesTheSelectionColour_AndTheStateSitsInItsOwnColour(string culture, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px";
        await using var browser = await BrowserAsync(culture, width, 900, ct);
        await browser.SetSystemColorSchemeAsync(theme, ct);
        await browser.NavigateAsync(new Uri(_host.BaseAddress, "/dashboard"), ct);
        await browser.EvaluateAsync<bool>($"(localStorage.setItem('Wasla.tenant.theme', '{theme}'), true)", ct);

        const string Resolve = "const resolve = v => { const p = document.createElement('i'); p.style.color = 'var(' + v + ')'; document.body.appendChild(p); const c = getComputedStyle(p).color; p.remove(); return c; };";
        const string Sidebar = "getComputedStyle(document.querySelector('.wasla-sidebar-nav-main .nav-link.active')).backgroundColor";

        // ---- Another screen: the selected sidebar link takes the sidebar's own selected stone (#EAE5DE in the light theme,
        // the owner's choice of 2026-12-14) with its label at 4.5:1; the language menu's chosen language (marked here for
        // the measurement) keeps the shared selection colour ---------------------------------------------------------
        await browser.NavigateAsync(new Uri(_host.BaseAddress, "/dashboard"), ct);
        Assert.True(await browser.WaitForAsync("document.readyState === 'complete' && !!document.querySelector('.wasla-sidebar-nav-main .nav-link.active')", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + " The Dashboard did not load.");
        var neighbour = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              {{Resolve}}
              const link = document.querySelector('.wasla-sidebar-nav-main .nav-link.active');
              const language = document.querySelector('.wasla-sidebar-lang-menu .dropdown-item');
              language.classList.add('active');
              const chosenLanguage = getComputedStyle(language).backgroundColor;
              language.classList.remove('active');
              return { bg: {{Sidebar}}, sidebarSelected: resolve('--wasla-sidebar-selected-bg'), selected: resolve('--wasla-selected-bg'),
                       language: chosenLanguage, label: ratio(parse(getComputedStyle(link).color), behind(link)) };
            })()
            """, ct);
        Assert.Equal(neighbour.GetProperty("sidebarSelected").GetString(), neighbour.GetProperty("bg").GetString());
        Assert.Equal(neighbour.GetProperty("selected").GetString(), neighbour.GetProperty("language").GetString());
        Assert.True(neighbour.GetProperty("label").GetDouble() >= 4.5, $"{label}: the selected sidebar link's label is below 4.5:1: {neighbour}");
        if (theme == "light")
        {
            Assert.Equal("rgb(234, 229, 222)", neighbour.GetProperty("bg").GetString());
            Assert.Equal("rgb(255, 244, 232)", neighbour.GetProperty("selected").GetString());
        }
        else
        {
            Assert.Equal(neighbour.GetProperty("selected").GetString(), neighbour.GetProperty("bg").GetString());
        }

        // ---- The store status screen ---------------------------------------------------------------------------------
        await LoadAsync(browser, ct);
        await WaitObservedAsync(browser, "Open", ct);
        var look = $$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              {{Resolve}}
              const selected = resolve('--wasla-selected-bg'), accent = resolve('--wasla-accent');
              const rtl = document.documentElement.dir === 'rtl';
              const edge = el => { const s = getComputedStyle(el).boxShadow; return s.startsWith(accent) && s.includes(rtl ? ' -3px ' : ' 3px ') && s.endsWith('inset'); };
              const card = document.querySelector('[data-branch-card] .wasla-branch-card');
              const row = document.querySelector('.wasla-branch-list__row.is-current');
              const today = document.querySelector('.wasla-branch-hours__table tr:has([aria-current="date"])');
              const head = document.querySelector('.wasla-branch-hours__table thead th');
              const closed = document.querySelector('.wasla-branch-hours__closed');
              const badge = document.querySelector('[data-branch-observed]'), bs = getComputedStyle(badge), mark = getComputedStyle(badge, '::before');
              const box = badge.getBoundingClientRect();
              const labelBox = document.querySelector('.wasla-branch-status__now > .wasla-branch-status__label').getBoundingClientRect();
              const ms = v => v.split(',').map(d => parseFloat(d) * 1000)[0];
              const state = document.querySelector('[data-branch-status]').getAttribute('data-branch-state');
              const uncertain = !!document.querySelector('[data-branch-status] [data-command-badge="ResultUncertain"]');
              const tone = uncertain || state === 'Unknown' ? 'warning' : state === 'Open' ? 'success' : 'danger';
              let min = 99, worst = '';
              for (const el of document.querySelectorAll('.wasla-platform-management *')) {
                if (el.closest('.wasla-btn--primary') || !shown(el)) continue;
                if (![...el.childNodes].some(n => n.nodeType === 3 && n.textContent.trim())) continue;
                const b = behind(el); if (!b) continue;
                const r = ratio(parse(getComputedStyle(el).color), b);
                if (r < min) { min = r; worst = describe(el) + ' ' + el.textContent.trim().slice(0, 30); }
              }
              return {
                state, tone,
                sidebar: {{Sidebar}} === resolve('--wasla-sidebar-selected-bg'),
                row: !shown(row) || (getComputedStyle(row.cells[0]).backgroundColor === selected && edge(row.cells[0])),
                today: getComputedStyle(today.cells[0]).backgroundColor === selected && edge(today.cells[0]),
                size: parseFloat(bs.fontSize),
                headDarker: lum(behind(head)) < lum(parse(getComputedStyle(card).backgroundColor)),
                topLine: getComputedStyle(card).borderTopColor === accent && parseFloat(getComputedStyle(card).borderTopWidth) === 2,
                closedDay: !!closed && getComputedStyle(closed).color === resolve('--wasla-text'),
                badge: bs.backgroundColor === resolve('--wasla-' + tone + '-soft') && parseFloat(bs.borderTopLeftRadius) >= box.height / 2 - 0.5,
                oneLine: Math.abs((labelBox.top + labelBox.bottom) / 2 - (box.top + box.bottom) / 2) < 4
                         && (rtl ? labelBox.left > box.right : labelBox.right < box.left),
                pulse: mark.animationName,
                pulseMs: mark.animationName === 'none' ? 0 : ms(mark.animationDelay) + ms(mark.animationDuration) * parseFloat(mark.animationIterationCount),
                contrast: min, worst
              };
            })()
            """;

        async Task CheckAsync(string expectedTone)
        {
            var shown = await browser.EvaluateAsync<JsonElement>(look, ct);
            Assert.Equal(expectedTone, shown.GetProperty("tone").GetString());
            foreach (var check in new[] { "sidebar", "row", "today", "headDarker", "topLine", "closedDay", "badge", "oneLine" })
                Assert.True(shown.GetProperty(check).GetBoolean(), $"{label} ({expectedTone}): {check} does not hold: {shown}");
            Assert.Equal(15, shown.GetProperty("size").GetDouble(), 1);
            if (expectedTone == "success")
            {
                Assert.Equal("wasla-branch-live", shown.GetProperty("pulse").GetString());
                Assert.InRange(shown.GetProperty("pulseMs").GetDouble(), 1, 5000);
            }
            else
            {
                Assert.Equal("none", shown.GetProperty("pulse").GetString());
            }
            Assert.True(shown.GetProperty("contrast").GetDouble() >= 4.5, $"{label} ({expectedTone}): text below 4.5:1: {shown}");
        }

        await CheckAsync("success");

        // Reduced motion: the open mark stays still, as served and with AdminLTE's stylesheet (whose global rule would
        // stop it anyway) switched off.
        await browser.SetReducedMotionAsync("reduce", ct);
        var still = await browser.EvaluateAsync<string>("""
            (() => {
              const adminLte = [...document.styleSheets].find(s => (s.href || '').includes('/admin-lte@'));
              const name = () => getComputedStyle(document.querySelector('[data-branch-observed]'), '::before').animationName;
              const served = name();
              if (adminLte) adminLte.disabled = true;
              try { return served + '|' + name() + '|' + !!adminLte; } finally { if (adminLte) adminLte.disabled = false; }
            })()
            """, ct);
        Assert.Equal("none|none|true", still);
        await browser.SetReducedMotionAsync("no-preference", ct);

        // Keyboard focus on Close: a solid ring of its own, at least 3:1 on the card.
        await FocusAsync(browser, "[data-branch-action=\"refresh\"]", ct);
        await browser.PressKeyAsync("Tab", shift: false, ct);
        Assert.True(await browser.WaitForAsync("document.activeElement && document.activeElement.getAttribute('data-branch-action') === 'close'", TimeSpan.FromSeconds(5), ct),
            $"{label}: Tab from Refresh did not reach Close.");
        var focus = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              const e = document.activeElement, s = getComputedStyle(e);
              return { ring: e.matches(':focus-visible') && s.outlineStyle === 'solid' && parseFloat(s.outlineWidth) >= 2, contrast: ratio(parse(s.outlineColor), behind(e.parentElement)) };
            })()
            """, ct);
        Assert.True(focus.GetProperty("ring").GetBoolean() && focus.GetProperty("contrast").GetDouble() >= 3, $"{label}: no clear focus ring on Close: {focus}");

        // Closed: the danger block.
        await ClickAsync(browser, "close", ct);
        await DialogAsync(browser, ct);
        await AcceptAsync(browser, ct);
        await WaitObservedAsync(browser, "Closed", ct);
        await CheckAsync("danger");

        // An Open the platform accepts but never shows, and no Worker reads: the result turns uncertain, a warning block.
        _store.OnWrite = (_, _) => Task.FromResult(PlatformCommandTestKit.Ok);
        await ClickAsync(browser, "open", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-command-badge=\"AwaitingVerification\"]')", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + $" {label}: awaiting verification was not shown.");
        await OverdueAsWithoutAWorkerAsync(ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-command-badge=\"ResultUncertain\"]') && !document.querySelector('[data-branch-status][aria-busy]')", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + $" {label}: result uncertain was not shown.");
        await CheckAsync("warning");
        Assert.Null(_host.ServerErrorsFor(Page));
    }

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, int height, CancellationToken ct, string? extraScript = null)
    {
        var browser = await _host.BrowserAsync(culture, width, height, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the branch card checks.");
        return await browser.SetUpAsync(started => started.AddScriptBeforePageScriptsAsync(Recorder + (extraScript ?? string.Empty), ct));
    }

    /// <summary>Hides or shows the tab as the page sees it (document.hidden and a visibilitychange event).</summary>
    private static async Task SetTabHiddenAsync(HeadlessChromium browser, bool hidden, CancellationToken ct) =>
        Assert.Equal(hidden, await browser.EvaluateAsync<bool>($$"""
            (() => {
              window.__tabHidden = {{(hidden ? "true" : "false")}};
              if (!window.__tabPatched) {
                window.__tabPatched = true;
                Object.defineProperty(document, 'hidden', { configurable: true, get: () => window.__tabHidden === true });
                Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => window.__tabHidden === true ? 'hidden' : 'visible' });
              }
              document.dispatchEvent(new Event('visibilitychange'));
              return document.hidden;
            })()
            """, ct));

    private async Task LoadAsync(HeadlessChromium browser, CancellationToken ct)
    {
        await browser.NavigateAsync(new Uri(_host.BaseAddress, Page), ct);
        if (!await browser.WaitForAsync("!!window.bootstrap && getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", TimeSpan.FromSeconds(15), ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-branch-card] [data-branch-status]')", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + " The branch card did not load.");
        Assert.Equal(1, await browser.EvaluateAsync<int>("window.__reads", ct));
    }

    private static async Task<JsonElement> CardAsync(HeadlessChromium browser, CancellationToken ct) =>
        await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const card = document.querySelector('[data-branch-card][data-read-url]:not([data-read-url=\"\"])');
              const feedback = card.querySelector('[data-branch-feedback]');
              const detail = card.querySelector('[data-branch-command-detail]');
              const desired = card.querySelector('[data-branch-desired]');
              return {
                observed: card.querySelector('[data-branch-observed]').getAttribute('data-branch-observed'),
                hasTime: !!card.querySelector('[data-branch-observed-at] time[datetime]'),
                feedback: feedback ? feedback.getAttribute('data-branch-feedback') : '',
                feedbackText: feedback ? feedback.textContent.trim() : '',
                detail: detail ? detail.getAttribute('data-branch-command-detail') : '',
                desired: desired ? desired.getAttribute('data-branch-desired') : '',
                badges: Array.from(card.querySelectorAll('[data-command-badge]')).map(b => b.textContent.trim()),
                actions: Array.from(card.querySelectorAll('[data-branch-command-form] [data-branch-action]')).map(b => b.getAttribute('data-branch-action')),
                disabled: Array.from(card.querySelectorAll('[data-branch-command-form] [data-branch-action][aria-disabled="true"]')).map(b => b.getAttribute('data-branch-action')),
                describedBy: (() => {
                  const button = card.querySelector('[data-branch-command-form] [data-branch-action][aria-describedby]');
                  const target = button && document.getElementById(button.getAttribute('aria-describedby'));
                  return target ? target.textContent.trim() : '';
                })(),
                following: (card.querySelector('[data-branch-status]').getAttribute('data-branch-follow-url') || '') !== '',
                days: card.querySelectorAll('[data-branch-day]').length
              };
            })()
            """, ct);

    // The platforms list's row (Figma Ö1-D1) beside the card, and what the card itself shows, to compare.
    private static async Task<JsonElement> RowAsync(HeadlessChromium browser, CancellationToken ct) =>
        await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const card = document.querySelector('[data-branch-card][data-read-url]:not([data-read-url=\"\"])');
              const list = card.querySelector('[data-branch-list]');
              const panel = card.querySelector('.wasla-branch-card');
              const text = el => el ? el.textContent.replace(/\s+/g, ' ').trim() : '';
              const today = card.querySelector('[data-branch-hours-slot] [aria-current="date"]');
              const l = list.getBoundingClientRect();
              const p = panel.getBoundingClientRect();
              return {
                shown: getComputedStyle(list).display !== 'none' && l.width > 0,
                besideCard: Math.abs(l.top - p.top) < 2 && (document.documentElement.dir === 'rtl' ? p.right <= l.left + 1 : l.right <= p.left + 1),
                state: text(list.querySelector('[data-branch-row-state]')),
                branch: text(list.querySelector('[data-branch-row-name]')),
                time: text(list.querySelector('[data-branch-row-time]')),
                cardTime: text(card.querySelector('[data-branch-observed-at]')),
                today: text(list.querySelector('[data-branch-row-today]')),
                todayCell: today ? text(today.closest('tr').querySelector('td')) : '',
                actions: list.querySelectorAll('button, a, [data-branch-action]').length,
                hoursHead: Array.from(card.querySelectorAll('[data-branch-hours-slot] thead th')).map(text)
              };
            })()
            """, ct);

    private static string[] Actions(JsonElement card) =>
        card.GetProperty("actions").EnumerateArray().Select(a => a.GetString()!).ToArray();

    private static string[] Disabled(JsonElement card) =>
        card.GetProperty("disabled").EnumerateArray().Select(a => a.GetString()!).ToArray();

    private static async Task ClickAsync(HeadlessChromium browser, string action, CancellationToken ct) =>
        Assert.True(await browser.EvaluateAsync<bool>(
            $"(() => {{ const b = document.querySelector('[data-branch-card] [data-branch-action=\"{action}\"]'); if (!b) return false; b.click(); return true; }})()", ct),
            $"No {action} button on the card.");

    private static async Task FocusAsync(HeadlessChromium browser, string selector, CancellationToken ct) =>
        Assert.True(await browser.EvaluateAsync<bool>(
            $"(() => {{ const b = document.querySelector('[data-branch-card] {selector.Replace("'", "\\'")}'); if (!b) return false; b.focus(); return document.activeElement === b; }})()", ct),
            $"{selector} cannot take focus.");

    /// <summary>
    /// Waits until the card shows <paramref name="state"/> as a result: read, and no longer following a command. A check
    /// can show the new state while the command still awaits verification (WAS-280); the next check gives the result.
    /// </summary>
    private async Task WaitObservedAsync(HeadlessChromium browser, string state, CancellationToken ct) =>
        Assert.True(await browser.WaitForAsync(
            $"document.querySelector('[data-branch-observed]').getAttribute('data-branch-observed') === '{state}' && !document.querySelector('[data-branch-status][aria-busy]') && !document.querySelector('[data-branch-status]').getAttribute('data-branch-follow-url')",
            TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + $" The card did not show {state} with the command finished.");

    private static async Task WaitAnnouncedAsync(HeadlessChromium browser, string text, CancellationToken ct) =>
        Assert.True(await browser.WaitForAsync(
            $"document.querySelector('[data-wasla-confirm-announcer]').textContent === {JsonSerializer.Serialize(text)}", TimeSpan.FromSeconds(5), ct),
            $"Not announced: {text}");

    private static async Task<JsonElement> DialogAsync(HeadlessChromium browser, CancellationToken ct)
    {
        Assert.True(await browser.WaitForAsync(
            "!!document.querySelector('#waslaConfirmDialog.show') && document.querySelector('#waslaConfirmDialog').contains(document.activeElement) && document.activeElement !== document.querySelector('#waslaConfirmDialog')",
            TimeSpan.FromSeconds(5), ct), "The confirmation dialog did not open with focus on a control.");
        return await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const accept = document.querySelector('[data-wasla-confirm-accept]');
              const cancel = document.querySelector('[data-wasla-confirm-cancel]');
              const identity = document.querySelector('.wasla-confirm-identity__primary');
              return {
                title: document.querySelector('[data-wasla-confirm-title]').textContent,
                body: document.querySelector('[data-wasla-confirm-body]').textContent,
                confirm: accept.textContent,
                identity: identity ? identity.textContent : null,
                focused: document.activeElement === accept ? 'confirm' : document.activeElement === cancel ? 'cancel' : 'other'
              };
            })()
            """, ct);
    }

    /// <summary>Clicks Confirm until the dialog takes it (it ignores activation for a moment after opening).</summary>
    private static async Task AcceptAsync(HeadlessChromium browser, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var closing = await browser.EvaluateAsync<bool>("""
                (() => {
                  const dialog = document.querySelector('#waslaConfirmDialog');
                  if (!dialog.classList.contains('show')) return true;
                  document.querySelector('[data-wasla-confirm-accept]').click();
                  return false;
                })()
                """, ct);
            if (closing)
                break;
            await browser.WaitForAsync("!document.querySelector('#waslaConfirmDialog.show')", TimeSpan.FromMilliseconds(150), ct);
        }

        await WaitClosedAsync(browser, ct);
    }

    private static async Task WaitClosedAsync(HeadlessChromium browser, CancellationToken ct) =>
        Assert.True(await browser.WaitForAsync(
            "!document.querySelector('#waslaConfirmDialog.show') && !document.querySelector('.modal-backdrop')", TimeSpan.FromSeconds(5), ct),
            "The confirmation dialog did not close.");

    private static Task<int> PostsAsync(HeadlessChromium browser, CancellationToken ct) =>
        browser.EvaluateAsync<int>("window.__posts.length", ct);

    /// <summary>The idempotency key of every command post, in order.</summary>
    private static async Task<List<string>> PostedKeysAsync(HeadlessChromium browser, CancellationToken ct) =>
        (await browser.EvaluateAsync<JsonElement>(
            "window.__posts.map(p => new URLSearchParams(p.body).get('idempotencyKey'))", ct))
        .EnumerateArray().Select(k => k.GetString()!).ToList();

    private async Task<List<PlatformCommandStatus>> CommandStatusesAsync(CancellationToken ct)
    {
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        return await db.PlatformCommands
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.DesiredVersion)
            .Select(c => c.Status)
            .ToListAsync(ct);
    }

    /// <summary>What the Worker's verification read stores when it shows the target (PlatformCommandVerifier), for the newest command.</summary>
    private async Task VerifyAsTheWorkerAsync(PlatformTargetStatus shown, CancellationToken ct)
    {
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        var now = DateTime.UtcNow;
        var command = await db.PlatformCommands.OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.DesiredVersion).FirstAsync(ct);
        command.Status = PlatformCommandStatus.Verified;
        command.Outcome = PlatformCommandOutcomes.Verified;
        command.ReadBackStatus = shown;
        command.ReadBackAt = now;
        command.VerificationAttempts++;
        command.NextReadAt = null;
        command.UpdatedAt = now;
        var target = await db.PlatformTargetStates.SingleAsync(
            t => t.ConnectionId == command.ConnectionId && t.TargetKind == command.TargetKind && t.ProviderTargetId == command.ProviderTargetId, ct);
        target.ObservedStatus = shown;
        target.ObservedAt = now;
        target.Reconciliation = PlatformTargetReconciliation.InSync;
        target.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The newest command, as if no Worker read it: its next verification read is more than the screens' grace overdue.</summary>
    private async Task OverdueAsWithoutAWorkerAsync(CancellationToken ct)
    {
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        var command = await db.PlatformCommands.OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.DesiredVersion).FirstAsync(ct);
        command.NextReadAt = DateTime.UtcNow - PlatformCommandWindow.ScreenWaitGrace - TimeSpan.FromSeconds(1);
        await db.SaveChangesAsync(ct);
    }

    private static string Resource(string culture, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!.Elements("data").Single(e => e.Attribute("name")!.Value == key).Element("value")!.Value;
}
