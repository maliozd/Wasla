using System.Text.Json;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.GuidedSetup;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Security;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The Print Bridge setup page in a real headless browser against <see cref="TenantVisualWebHost"/>: however often a
/// button is pressed in one setup, the restaurant gets one device. Same browser and CDN prerequisites as the other
/// headless-browser tests. No Print Bridge app takes part.
/// </summary>
[Trait("Category", "Browser")]
public sealed class PrintBridgeSetupBrowserTests
{
    private const string Page = "/print-bridge/setup";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    // The first answers with a device token never arrive (the server has created the device by then), as many as the tab
    // still has in __lostAnswers; it also counts the automatic setups the page starts.
    private const string Network = """
        window.__sessions = 0;
        const realFetch = window.fetch.bind(window);
        window.fetch = async (url, options) => {
          const answer = await realFetch(url, options);
          const path = String((url && url.url) || url);
          if (path.endsWith('/setup/session')) window.__sessions++;
          if (path.endsWith('/setup/manual-device')) {
            const left = Number(sessionStorage.getItem('test.lostAnswers') ?? 2);
            if (left > 0) {
              sessionStorage.setItem('test.lostAnswers', String(left - 1));
              throw new TypeError('Failed to fetch');
            }
          }
          return answer;
        };
        """;

    [Fact]
    public async Task ATokenWhoseAnswerWasLost_IsAskedForAgain_AlsoAfterAReload_AndThereIsOneDevice()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        var before = await DevicesAsync(host, ct);
        await using var browser = await OpenAsync(host, ct);

        for (var press = 1; press <= 2; press++)
        {
            await PressTokenButtonAsync(browser, ct);
            Assert.True(await browser.WaitForAsync(
                $"document.getElementById('pbManualTokenError').textContent === {JsonSerializer.Serialize(Resource("PrintBridge.Manual.NoAnswer"))} && !document.getElementById('pbManualTokenActionBtn').disabled",
                Wait, ct), $"Press {press} did not say beside the button that no answer came. {host.ServerErrors}");
            if (press == 1)
                await LoadAsync(browser, host, ct);
        }

        await PressTokenButtonAsync(browser, ct);
        Assert.True(await browser.WaitForAsync("document.getElementById('pbManualTokenValue').value !== ''", Wait, ct), $"No token arrived. {host.ServerErrors}");

        var added = Assert.Single((await DevicesAsync(host, ct)).ExceptBy(before.Select(d => d.Id), d => d.Id));
        var token = await browser.EvaluateAsync<string>("document.getElementById('pbManualTokenValue').value", ct);
        Assert.True(added.TokenHash == PrintBridgeTokenHasher.HashToken(token!), "The token on the page is not the device's token.");
        Assert.Equal("", await browser.EvaluateAsync<string>("document.getElementById('pbManualTokenError').textContent", ct));
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task ADoubleClickOnOpenAndConnect_StartsOneSetup()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        await using var browser = await OpenAsync(host, ct);
        await browser.EvaluateAsync<bool>("""
            (() => {
              const button = document.getElementById('pbAutoOpenBtn');
              button.click();
              button.click();
              return true;
            })()
            """, ct);
        Assert.True(await browser.WaitForAsync("window.__sessions >= 1", Wait, ct), $"No setup was started. {host.ServerErrors}");
        // The slow second click of a double click, after the answer.
        await browser.EvaluateAsync<bool>("(() => { document.getElementById('pbAutoOpenBtn').click(); return true; })()", ct);
        Assert.False(await browser.WaitForAsync("window.__sessions > 1", TimeSpan.FromSeconds(1), ct), "A double click started more than one setup.");

        await using var scope = host.Services.CreateAsyncScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<CentralDbContext>().PrintBridgeSetupSessions.CountAsync(ct));
    }

    /// <summary>
    /// A business without a device gets the step-by-step page, inside the guided setup and outside it. A manual connection
    /// is reported only after the new device has reached Wasla, and each user is told how to go on.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutADevice_TheStepsLeadToAConfirmedConnection(bool inGuide)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, now) =>
        {
            if (inGuide)
                db.UserGuidedSetupStates.Where(s => s.UserId == TenantVisualWebHost.OwnerId).ExecuteUpdate(set => set
                    .SetProperty(s => s.Status, GuidedSetupStatus.InProgress)
                    .SetProperty(s => s.CurrentSectionKey, GuidedSetupSections.PrintBridge));
        });
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<CentralDbContext>().PrintBridgeDevices.ExecuteDeleteAsync(ct);
        await using var browser = await OpenAsync(host, ct);
        await browser.EvaluateAsync<bool>("(() => { sessionStorage.setItem('test.lostAnswers', '0'); return true; })()", ct);

        Assert.True(await browser.EvaluateAsync<bool>("""
            !!document.getElementById('pbStepDownload') && !document.getElementById('pbSetupModeGroup')
              && document.getElementById('pbStepConnect').hidden && document.getElementById('pbManualSetup').hidden
            """, ct), "The page does not start with the download step alone.");
        Assert.Equal(inGuide, await browser.EvaluateAsync<bool>("!!document.querySelector('[data-guided-setup-panel]')", ct));
        // The steps have their own look without the guide's stylesheet.
        Assert.Equal("16px", await browser.EvaluateAsync<string>("getComputedStyle(document.getElementById('pbStepDownloadTitle')).fontSize", ct));

        await browser.EvaluateAsync<bool>("(() => { document.getElementById('pbAlreadyInstalledBtn').click(); document.getElementById('pbChooseManualBtn').click(); return true; })()", ct);
        await PressTokenButtonAsync(browser, ct);
        Assert.True(await browser.WaitForAsync("document.getElementById('pbManualTokenValue').value !== ''", Wait, ct), $"No token arrived. {host.ServerErrors}");
        const string Connected = """
            (document.getElementById('pbFirstInstallDone')
              || document.querySelector('.wasla-guided-setup-panel__state[data-guided-setup-when="ready"]')).hidden === false
            """;
        Assert.False(await browser.WaitForAsync(Connected, TimeSpan.FromSeconds(3), ct), "A token alone was shown as a connection.");

        // The device's first request with its token, as the server records it.
        await using (var scope = host.Services.CreateAsyncScope())
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<CentralDbContext>().PrintBridgeDevices
                .ExecuteUpdateAsync(set => set.SetProperty(d => d.LastSeenAt, DateTime.UtcNow), ct));

        Assert.True(await browser.WaitForAsync(Connected, Wait, ct), $"The connection was not shown. {host.ServerErrors}");
        Assert.Equal(Resource("PrintBridge.Manual.Verified"), await browser.EvaluateAsync<string>("document.getElementById('pbManualConnectionStatus').textContent", ct));
        Assert.Null(host.ServerErrors);

        // Loaded again: the business has a device now. The guide keeps its page; everybody else gets the general one.
        await LoadAsync(browser, host, ct);
        Assert.Equal(!inGuide, await browser.EvaluateAsync<bool>("!!document.getElementById('pbSetupModeGroup')", ct));
    }

    private static async Task<HeadlessChromium> OpenAsync(TenantVisualWebHost host, CancellationToken ct)
    {
        var started = await host.BrowserAsync("tr-TR", 1366, 900, mobile: false, ct);
        if (started is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the Print Bridge setup checks.");
        var browser = await started.SetUpAsync(b => b.AddScriptBeforePageScriptsAsync(Network, ct));
        try
        {
            await LoadAsync(browser, host, ct);
            return browser;
        }
        catch
        {
            await browser.DisposeAsync();
            throw;
        }
    }

    private static async Task LoadAsync(HeadlessChromium browser, TenantVisualWebHost host, CancellationToken ct)
    {
        await browser.NavigateAsync(new Uri(host.BaseAddress, Page), ct);
        if (!await browser.WaitForAsync("!!window.bootstrap", Wait, ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
        Assert.True(await browser.WaitForAsync("document.readyState === 'complete' && !!document.getElementById('pbManualTokenActionBtn')", Wait, ct),
            $"The setup page did not load. {host.ServerErrors}");
    }

    private static Task PressTokenButtonAsync(HeadlessChromium browser, CancellationToken ct) =>
        browser.EvaluateAsync<bool>("(() => { document.getElementById('pbManualTokenActionBtn').click(); return true; })()", ct);

    private static async Task<List<(Guid Id, string TokenHash)>> DevicesAsync(TenantVisualWebHost host, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var rows = await scope.ServiceProvider.GetRequiredService<CentralDbContext>().PrintBridgeDevices.AsNoTracking()
            .Where(d => d.TenantId == TenantVisualWebHost.TenantId)
            .Select(d => new { d.Id, d.TokenHash })
            .ToListAsync(ct);
        return rows.Select(d => (d.Id, d.TokenHash)).ToList();
    }

    private static string Resource(string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", "SharedResource.tr-TR.resx"))
            .Root!.Elements("data").Single(e => e.Attribute("name")!.Value == key).Element("value")!.Value;
}
