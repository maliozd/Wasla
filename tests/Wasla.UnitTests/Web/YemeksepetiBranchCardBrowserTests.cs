using System.Text.Json;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Mock;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Admin;
using Xunit;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-334: the Yemeksepeti branch card in a real headless browser against <see cref="TenantVisualWebHost"/> (real
/// controllers, views, scripts and Application services over SQLite), with the Yemeksepeti mock branch client as the only
/// branch client. It covers the close's reason and duration: the choices the read offered, the confirmation that names
/// them, the posted fields, and the closure line of the next read. Same browser and CDN prerequisites as the other
/// headless-browser tests. Nothing reaches a provider.
/// </summary>
[Trait("Category", "Browser")]
public sealed class YemeksepetiBranchCardBrowserTests : IAsyncLifetime
{
    private const string Page = "/platform-management";
    private const string Culture = "tr-TR";

    // Records every command post with its form.
    private const string Recorder = """
        window.__posts = [];
        const realFetch = window.fetch.bind(window);
        window.fetch = (url, options) => {
          if (options && options.method === 'POST') window.__posts.push(String(options.body || ''));
          return realFetch(url, options);
        };
        """;

    private readonly NarrowingStoreClient _store = new();
    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() =>
        _host = await TenantVisualWebHost.StartAsync(
            configureServices: services =>
            {
                services.RemoveAll<IPlatformStoreClient>();
                services.AddSingleton<IPlatformStoreClient>(_store);
            });

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task Close_TakesTheChosenReasonAndDuration_TheConfirmationNamesThem_AndTheNextReadShowsThem()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(ct);
        await LoadAsync(browser, ct);

        // The choices are exactly what the read offered, each with its visible label.
        var form = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const card = document.querySelector('[data-branch-card]');
              const values = s => Array.from(card.querySelectorAll(s + ' option')).map(o => o.value);
              const label = s => { const el = card.querySelector(s); return el && el.labels.length ? el.labels[0].textContent.trim() : ''; };
              return {
                reasons: values('[data-branch-close-reason]'),
                durations: values('[data-branch-close-duration]'),
                reasonLabel: label('[data-branch-close-reason]'),
                durationLabel: label('[data-branch-close-duration]'),
                actions: Array.from(card.querySelectorAll('[data-branch-command-form] [data-branch-action]')).map(b => b.getAttribute('data-branch-action'))
              };
            })()
            """, ct);
        Assert.Equal(["BusyKitchen", "Closed", "NoCouriers", "TechnicalProblem", "MenuUpdate", "Other"], Strings(form, "reasons"));
        Assert.Equal(["until-reopened", "today", "minutes-30", "minutes-60", "minutes-120"], Strings(form, "durations"));
        Assert.Equal(Resource("PlatformManagement.Branch.CloseReasonLabel"), form.GetProperty("reasonLabel").GetString());
        Assert.Equal(Resource("PlatformManagement.Branch.CloseDurationLabel"), form.GetProperty("durationLabel").GetString());
        Assert.Equal(["close"], Strings(form, "actions"));

        // The confirmation names the chosen reason and duration.
        Assert.True(await browser.EvaluateAsync<bool>("""
            (() => {
              const card = document.querySelector('[data-branch-card]');
              card.querySelector('[data-branch-close-reason]').value = 'TechnicalProblem';
              card.querySelector('[data-branch-close-duration]').value = 'minutes-60';
              card.querySelector('[data-branch-action="close"]').click();
              return true;
            })()
            """, ct));
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#waslaConfirmDialog.show')", TimeSpan.FromSeconds(5), ct), "The confirmation did not open.");
        var reason = Resource("PlatformManagement.Branch.CloseReason.TechnicalProblem");
        var duration = string.Format(Resource("PlatformManagement.Branch.Closing.ForMinutes"), 60);
        Assert.Equal(
            Resource("PlatformManagement.Branch.CloseConfirmBody") + " " + string.Format(Resource("PlatformManagement.Branch.CloseConfirmDetails"), reason, duration),
            await browser.EvaluateAsync<string>("document.querySelector('[data-wasla-confirm-body]').textContent", ct));
        await AcceptAsync(browser, ct);

        Assert.True(await browser.WaitForAsync(
            "document.querySelector('[data-branch-observed]').getAttribute('data-branch-observed') === 'Closed' && !document.querySelector('[data-branch-status]').getAttribute('data-branch-follow-url')",
            TimeSpan.FromSeconds(15), ct), (_host.ServerErrors ?? "") + " The card did not show the store closed.");
        var post = new Dictionary<string, string>(
            (await browser.EvaluateAsync<JsonElement>("Array.from(new URLSearchParams(window.__posts[0]).entries())", ct))
                .EnumerateArray()
                .Select(e => KeyValuePair.Create(e[0].GetString()!, e[1].GetString()!)));
        Assert.Equal(1, await browser.EvaluateAsync<int>("window.__posts.length", ct));
        Assert.Equal("Closed", post["targetStatus"]);
        Assert.Equal("TechnicalProblem", post["closeReason"]);
        Assert.Equal("minutes-60", post["closeDuration"]);
        Assert.Equal([PlatformCommandStatus.Verified], await CommandStatusesAsync(ct));

        // A read shows the closure's reason and when it opens again.
        Assert.True(await browser.EvaluateAsync<bool>(
            "(() => { const b = document.querySelector('[data-branch-card] [data-branch-action=\"refresh\"]'); if (!b) return false; b.click(); return true; })()", ct),
            "No Refresh status on the card.");
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-branch-card] [data-branch-closed-reason]') && !!document.querySelector('[data-branch-card] [data-branch-closed-until] time[datetime]')", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + " The read did not show the closure.");
        Assert.Equal(
            string.Format(Resource("PlatformManagement.Branch.ClosedReason"), reason),
            await browser.EvaluateAsync<string>("document.querySelector('[data-branch-card] [data-branch-closed-reason]').textContent.trim()", ct));
        Assert.Null(_host.ServerErrorsFor(Page));
    }

    /// <summary>
    /// A refresh that answers while the Close confirmation is open replaces the card behind it. What the dialog named is
    /// what is sent, with the key of the fresh form, and the card keeps the choice.
    /// </summary>
    [Fact]
    public async Task ARefreshBehindTheConfirmation_DoesNotChangeWhatIsSent_AndTheCardKeepsTheChoice()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(ct);
        await LoadAsync(browser, ct);

        await PickAsync(browser, "NoCouriers", "minutes-30", ct);
        await RefreshBehindTheConfirmationAsync(browser, () => { }, ct);
        Assert.Contains(
            string.Format(Resource("PlatformManagement.Branch.CloseConfirmDetails"),
                Resource("PlatformManagement.Branch.CloseReason.NoCouriers"),
                string.Format(Resource("PlatformManagement.Branch.Closing.ForMinutes"), 30)),
            await browser.EvaluateAsync<string>("document.querySelector('[data-wasla-confirm-body]').textContent", ct),
            StringComparison.Ordinal);
        var fresh = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const form = document.querySelector('[data-branch-card] [data-branch-command-form]');
              return {
                key: form.querySelector('[name="idempotencyKey"]').value,
                reason: form.querySelector('[data-branch-close-reason]').value,
                duration: form.querySelector('[data-branch-close-duration]').value
              };
            })()
            """, ct);

        await AcceptAsync(browser, ct);
        Assert.True(await browser.WaitForAsync("window.__posts.length === 1", TimeSpan.FromSeconds(10), ct), "The confirmed close was not sent.");
        var post = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const p = new URLSearchParams(window.__posts[0]);
              return { key: p.get('idempotencyKey'), reason: p.get('closeReason'), duration: p.get('closeDuration') };
            })()
            """, ct);

        Assert.Equal(("NoCouriers", "minutes-30"), (post.GetProperty("reason").GetString(), post.GetProperty("duration").GetString()));
        Assert.Equal(fresh.GetProperty("key").GetString(), post.GetProperty("key").GetString());
        Assert.Equal(("NoCouriers", "minutes-30"), (fresh.GetProperty("reason").GetString(), fresh.GetProperty("duration").GetString()));
    }

    [Fact]
    public async Task ARefreshThatNoLongerOffersTheConfirmedDuration_IsSaidInTheConfirmation_AndNothingIsSent()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(ct);
        await LoadAsync(browser, ct);

        await PickAsync(browser, "NoCouriers", "minutes-30", ct);
        await RefreshBehindTheConfirmationAsync(browser, () => _store.OffersMinutes = false, ct);

        Assert.True(await browser.WaitForAsync("!document.querySelector('[data-wasla-confirm-notice]').hidden", TimeSpan.FromSeconds(5), ct),
            "The dialog did not say that the choice is no longer offered.");
        Assert.Equal(
            Resource("PlatformManagement.Branch.ConfirmChoiceGone"),
            await browser.EvaluateAsync<string>("document.querySelector('[data-wasla-confirm-notice]').textContent", ct));
        Assert.True(await browser.EvaluateAsync<bool>("document.querySelector('[data-wasla-confirm-accept]').hidden", ct));
        Assert.True(await browser.EvaluateAsync<bool>("(() => { document.querySelector('[data-wasla-confirm-cancel]').click(); return true; })()", ct));
        Assert.True(await browser.WaitForAsync("!document.querySelector('#waslaConfirmDialog.show')", TimeSpan.FromSeconds(5), ct), "The confirmation did not close.");

        Assert.Equal(0, await browser.EvaluateAsync<int>("window.__posts.length", ct));
        Assert.Empty(await CommandStatusesAsync(ct));
        // The reason is still offered and stays chosen.
        Assert.Equal("NoCouriers", await browser.EvaluateAsync<string>("document.querySelector('[data-branch-close-reason]').value", ct));
    }

    private async Task<HeadlessChromium> BrowserAsync(CancellationToken ct)
    {
        var started = await _host.BrowserAsync(Culture, 1440, 900, mobile: false, ct);
        if (started is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the branch card checks.");
        return await started.SetUpAsync(b => b.AddScriptBeforePageScriptsAsync(Recorder, ct));
    }

    private async Task LoadAsync(HeadlessChromium browser, CancellationToken ct)
    {
        await browser.NavigateAsync(new Uri(_host.BaseAddress, Page), ct);
        if (!await browser.WaitForAsync("!!window.bootstrap && getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", TimeSpan.FromSeconds(15), ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-branch-card] [data-branch-status] [data-branch-close-reason]')", TimeSpan.FromSeconds(15), ct),
            (_host.ServerErrors ?? "") + " The Yemeksepeti card with its close choices did not load.");
    }

    /// <summary>Chooses the close's reason and duration as the operator does: each select reports its change.</summary>
    private static async Task PickAsync(HeadlessChromium browser, string reason, string duration, CancellationToken ct) =>
        Assert.True(await browser.EvaluateAsync<bool>($$"""
            (() => {
              const pick = (selector, value) => {
                const select = document.querySelector('[data-branch-card] ' + selector);
                select.value = value;
                select.dispatchEvent(new Event('change', { bubbles: true }));
                return select.value === value;
              };
              return pick('[data-branch-close-reason]', '{{reason}}') && pick('[data-branch-close-duration]', '{{duration}}');
            })()
            """, ct), "The reason or the duration is not offered.");

    /// <summary>Presses Refresh, opens the Close confirmation while the answer is held, and lets the answer land behind it.</summary>
    private async Task RefreshBehindTheConfirmationAsync(HeadlessChromium browser, Action beforeAnswer, CancellationToken ct)
    {
        var hold = _host.HoldNextRequest("GET", await browser.EvaluateAsync<string>(
            "document.querySelector('[data-branch-card]').getAttribute('data-read-url')", ct));
        Assert.True(await browser.EvaluateAsync<bool>("""
            (() => {
              const card = document.querySelector('[data-branch-card]');
              card.querySelector('[data-branch-status]').setAttribute('data-test-old', '');
              card.querySelector('[data-branch-action="refresh"]').click();
              return true;
            })()
            """, ct));
        await hold.Reached.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.True(await browser.EvaluateAsync<bool>(
            "(() => { document.querySelector('[data-branch-card] [data-branch-action=\"close\"]').click(); return true; })()", ct));
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#waslaConfirmDialog.show')", TimeSpan.FromSeconds(5), ct), "The confirmation did not open.");
        beforeAnswer();
        hold.Release();
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-branch-status]') && !document.querySelector('[data-branch-status][data-test-old]')", TimeSpan.FromSeconds(15), ct),
            "The held read did not replace the card behind the dialog.");
    }

    private static IEnumerable<string> Strings(JsonElement element, string property) =>
        element.GetProperty(property).EnumerateArray().Select(e => e.GetString()!);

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

        Assert.True(await browser.WaitForAsync("!document.querySelector('#waslaConfirmDialog.show')", TimeSpan.FromSeconds(5), ct), "The confirmation did not close.");
    }

    private async Task<List<PlatformCommandStatus>> CommandStatusesAsync(CancellationToken ct)
    {
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        return await db.PlatformCommands.AsNoTracking().OrderBy(c => c.CreatedAt).Select(c => c.Status).ToListAsync(ct);
    }

    /// <summary>The mock branch client, whose reads can stop offering a close for a number of minutes.</summary>
    private sealed class NarrowingStoreClient : IPlatformStoreClient
    {
        private readonly MockYemeksepetiStoreClient _inner = new();

        public volatile bool OffersMinutes = true;

        public ProviderPlatform Platform => _inner.Platform;

        public bool ClosingTakesDetails => _inner.ClosingTakesDetails;

        public async Task<PlatformCallResult<PlatformBranch>> ReadBranchAsync(ProviderConnectionContext connection, CancellationToken ct)
        {
            var read = await _inner.ReadBranchAsync(connection, ct);
            if (OffersMinutes)
                return read;
            var branch = read.Value!;
            var closings = branch.Availability!.Closings.Where(c => c.Kind != PlatformBranchClosingKind.ForMinutes).ToList();
            return PlatformCallResult<PlatformBranch>.Success(
                branch with { Availability = branch.Availability with { Closings = closings } });
        }

        public Task<PlatformCallResult> SetBranchStatusAsync(ProviderConnectionContext connection, PlatformBranchStatus status, CancellationToken ct) =>
            _inner.SetBranchStatusAsync(connection, status, ct);

        public Task<PlatformCallResult> CloseBranchAsync(ProviderConnectionContext connection, PlatformBranchClose close, CancellationToken ct) =>
            _inner.CloseBranchAsync(connection, close, ct);
    }

    private static string Resource(string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{Culture}.resx"))
            .Root!.Elements("data").Single(e => e.Attribute("name")!.Value == key).Element("value")!.Value;
}
