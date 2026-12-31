using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Security;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The first printer setup as the server sends it, with the real page and role policies: the download step alone, no choice
/// and no reconnect, no token, and an honest page without a published setup file. A business with a device gets the general
/// page, unchanged.
/// </summary>
public sealed class PrintBridgeFirstInstallWebTests
{
    private static readonly string[] Steps = ["pbStepDownload", "pbStepPrepare", "pbStepConnect", "pbManualSetup", "pbFirstInstallDone"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WithoutADevice_TheDownloadStepStandsAlone_AndNothingIsCreated()
    {
        await using var host = await StartAsync(withDevice: false, withPackage: true);

        var page = await PageAsync(host);

        Assert.Equal(["pbStepDownload"], Steps.Where(id => !Tag(page, id).Contains(" hidden", StringComparison.Ordinal)));
        Assert.Contains("data-stage=\"0\"", Tag(page, "pbFirstInstallScene"), StringComparison.Ordinal);
        Assert.Contains("aria-hidden=\"true\"", Regex.Match(page, "id=\"pbFirstInstallScene\".*?<svg[^>]*>", RegexOptions.Singleline).Value, StringComparison.Ordinal);
        Assert.Contains("aria-current=\"step\"", Tag(page, "pbStop1"), StringComparison.Ordinal);

        // A plain same-origin link to the package route.
        var download = Tag(page, "pbDownloadBtn");
        Assert.StartsWith("<a class=\"btn btn-primary\"", download, StringComparison.Ordinal);
        Assert.Contains("href=\"/print-bridge/download/package\"", download, StringComparison.Ordinal);
        Assert.DoesNotContain("pbPackageMissingNotice", page, StringComparison.Ordinal);

        // No setup-type choice and no reconnect; the token field is empty, masked and cannot be written in.
        foreach (var general in new[] { "pbSetupMode", "pbReconnect", "type=\"radio\"" })
            Assert.DoesNotContain(general, Body(page), StringComparison.Ordinal);
        var token = Tag(page, "pbManualTokenValue");
        Assert.StartsWith("<input type=\"password\"", token, StringComparison.Ordinal);
        Assert.DoesNotContain("value=", token, StringComparison.Ordinal);
        Assert.Contains("readonly", token, StringComparison.Ordinal);
        Assert.Contains("autocomplete=\"off\"", token, StringComparison.Ordinal);

        // Each control once, and every step that gets the focus can take it.
        foreach (var id in new[] { "pbAutoOpenBtn", "pbChooseManualBtn", "pbManualTokenActionBtn", "pbAutoStatus", "printBridgeSetupMessageHost", "pbTroubleshootingSection" })
            Assert.Single(Regex.Matches(page, $"id=\"{id}\""));
        foreach (var id in new[] { "pbStepDownloadTitle", "pbStepPrepareTitle", "pbStepConnectTitle", "pbManualSetupTitle", "pbFirstInstallDoneTitle" })
            Assert.Contains("tabindex=\"-1\"", Tag(page, id), StringComparison.Ordinal);

        await using var scope = host.Services.CreateAsyncScope();
        var central = scope.ServiceProvider.GetRequiredService<CentralDbContext>();
        Assert.Equal((0, 0), (await central.PrintBridgeDevices.CountAsync(Ct), await central.PrintBridgeSetupSessions.CountAsync(Ct)));
        Assert.Null(host.ServerErrors);
    }

    /// <summary>One main way: each step has one filled button. The manual way and the troubleshooting wait for a click.</summary>
    [Fact]
    public async Task EachStep_HasOneMainButton_AndTheTechnicalPartsStartClosed()
    {
        await using var host = await StartAsync(withDevice: false, withPackage: true);

        var page = await PageAsync(host);

        var main = Steps.Select(id => Assert.Single(Regex.Matches(Section(page, id), "<(?:a|button)[^>]*class=\"btn btn-primary\"[^>]*>")).Value).ToArray();
        foreach (var (button, target) in main.Zip(["id=\"pbDownloadBtn\"", "id=\"pbPreparedBtn\"", "id=\"pbAutoOpenBtn\"", "id=\"pbManualTokenActionBtn\"", "href=\"/dashboard\""]))
            Assert.Contains(target, button, StringComparison.Ordinal);
        Assert.Contains("class=\"wasla-pb-link\"", Tag(page, "pbChooseManualBtn"), StringComparison.Ordinal);
        Assert.Contains(" hidden", Tag(page, "pbManualSetup"), StringComparison.Ordinal);
        AssertClosed(page, "pbTroubleshootingCollapse");
    }

    /// <summary>The last step asks and offers; it never says that a test receipt printed or that receipts print by themselves.</summary>
    [Fact]
    public async Task TheLastStep_LeadsOn_AndClaimsNoReceipt()
    {
        await using var host = await StartAsync(withDevice: false, withPackage: true);

        var page = await PageAsync(host);
        var done = Section(page, "pbFirstInstallDone");

        Assert.Equal(["/dashboard", "/print-bridge/devices", "/settings/orders#autoReceiptTitle"], Regex.Matches(done, "href=\"([^\"]+)\"").Select(m => m.Groups[1].Value));
        Assert.Contains("Fiş elinizdeyse", done, StringComparison.Ordinal);
        Assert.Contains("Otomatik fiş, siz açana kadar kapalıdır.", done, StringComparison.Ordinal);

        // The setting it names is on that page.
        using var client = await SignInAsync(host);
        Assert.Contains("id=\"autoReceiptTitle\"", await client.GetStringAsync("/settings/orders", Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutAPublishedSetup_NoDownloadIsOffered_AndAnInstalledAppCanStillConnect()
    {
        await using var host = await StartAsync(withDevice: false, withPackage: false);

        var page = await PageAsync(host);

        Assert.Contains("role=\"note\"", Tag(page, "pbPackageMissingNotice"), StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"pbDownloadBtn\"", page, StringComparison.Ordinal);
        Assert.StartsWith("<button type=\"button\"", Tag(page, "pbAlreadyInstalledBtn"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABusinessWithADevice_KeepsTheGeneralPage()
    {
        await using var host = await StartAsync(withDevice: true, withPackage: true);

        var page = await PageAsync(host);

        foreach (var id in new[] { "pbSetupModeNew", "pbSetupModeReconnect", "pbReconnectDeviceSelect", "pbPackageSection", "pbManualConnection", "pbTroubleshootingSection", "pbAutoOpenBtn", "printBridgeSetupMessageHost" })
            Assert.Single(Regex.Matches(page, $"id=\"{id}\""));
        Assert.DoesNotContain(" hidden", Tag(page, "pbManualSetup"), StringComparison.Ordinal);
        AssertClosed(page, "pbManualSetupCollapse");
        AssertClosed(page, "pbTroubleshootingCollapse");
        foreach (var first in new[] { "pbFirstInstall", "wasla-print-bridge-first-install.css" })
            Assert.DoesNotContain(first, Body(page), StringComparison.Ordinal);
        Assert.Null(host.ServerErrors);
    }

    /// <summary>
    /// A token was made, and the page is reloaded or opened in another tab before it was used (WAS-400): the setup goes on
    /// with the same device and a new token. Once the device has connected it is left alone, and a further one is a new one.
    /// </summary>
    [Fact]
    public async Task AReloadBeforeTheTokenIsUsed_GoesOnWithTheSameDevice_UntilItHasConnected()
    {
        await using var host = await StartAsync(withDevice: false, withPackage: true);
        using var owner = await SignInAsync(host);
        Assert.Contains("\"continuesManually\":false", await SetupAsync(), StringComparison.Ordinal);

        var first = await NewTokenAsync();
        Assert.Contains("\"firstInstall\":true,\"continuesManually\":true", await SetupAsync(), StringComparison.Ordinal);
        var second = await NewTokenAsync();

        Assert.Equal(first.Device, second.Device);
        Assert.NotEqual(first.Token, second.Token);
        Assert.Equal([(second.Device, PrintBridgeTokenHasher.HashToken(second.Token))], await StoredAsync());

        // Print Bridge connects with it.
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<CentralDbContext>().PrintBridgeDevices.ExecuteUpdateAsync(set => set.SetProperty(d => d.LastSeenAt, DateTime.UtcNow), Ct);
        Assert.Contains("\"firstInstall\":false,\"continuesManually\":false", await SetupAsync(), StringComparison.Ordinal);
        var other = await NewTokenAsync();

        Assert.NotEqual(second.Device, other.Device);
        Assert.Equal(2, (await StoredAsync()).Length);
        Assert.Contains((second.Device, PrintBridgeTokenHasher.HashToken(second.Token)), await StoredAsync());
        Assert.Null(host.ServerErrors);

        async Task<string> SetupAsync() => WebUtility.HtmlDecode(await owner.GetStringAsync("/print-bridge/setup", Ct));

        // Every page view is a new attempt, as in the browser once a token has arrived.
        async Task<(Guid Device, string Token)> NewTokenAsync()
        {
            var antiforgery = Regex.Match(await SetupAsync(), "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
            using var answer = await owner.PostAsync("/print-bridge/setup/manual-device", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = antiforgery,
                ["setupAttemptId"] = Guid.NewGuid().ToString()
            }), Ct);
            Assert.True(answer.IsSuccessStatusCode, $"{(int)answer.StatusCode} {host.ServerErrors}");
            using var body = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(Ct));
            return (body.RootElement.GetProperty("deviceId").GetGuid(), body.RootElement.GetProperty("token").GetString()!);
        }

        async Task<(Guid, string)[]> StoredAsync()
        {
            await using var scope = host.Services.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<CentralDbContext>().PrintBridgeDevices.AsNoTracking().ToListAsync(Ct)).Select(d => (d.Id, d.TokenHash)).ToArray();
        }
    }

    /// <summary>The page without its script configuration, which names every setting for both pages.</summary>
    private static string Body(string page) => page[..page.IndexOf("id=\"printBridgeSetupConfig\"", StringComparison.Ordinal)];

    private static string Section(string page, string id)
    {
        var from = page[page.IndexOf($"id=\"{id}\"", StringComparison.Ordinal)..];
        return from[..from.IndexOf("</section>", StringComparison.Ordinal)];
    }

    private static void AssertClosed(string page, string id)
    {
        Assert.Contains("class=\"accordion-collapse collapse\"", Tag(page, id), StringComparison.Ordinal);
        Assert.Contains("aria-expanded=\"false\"", Regex.Match(page, $"<button[^>]*data-bs-target=\"#{id}\"[^>]*>").Value, StringComparison.Ordinal);
    }

    private static string Tag(string page, string id)
    {
        var at = page.IndexOf($"id=\"{id}\"", StringComparison.Ordinal);
        Assert.True(at >= 0, $"The page has no {id}.");
        return page[page.LastIndexOf('<', at)..(page.IndexOf('>', at) + 1)];
    }

    private static async Task<TenantVisualWebHost> StartAsync(bool withDevice, bool withPackage)
    {
        // A stand-in for the setup file; without one the path names nothing.
        var package = Path.Combine(Path.GetTempPath(), withPackage ? "wasla-first-install-web-stand-in.exe" : "wasla-no-such-setup.exe");
        if (withPackage)
            await File.WriteAllTextAsync(package, "stand-in", Ct);
        var host = await TenantVisualWebHost.StartAsync(configuration: new Dictionary<string, string?> { ["Wasla:PrintBridgeDownload:PackagePath"] = package });
        if (!withDevice)
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<CentralDbContext>().PrintBridgeDevices.ExecuteDeleteAsync(Ct);
        }
        return host;
    }

    private static async Task<HttpClient> SignInAsync(TenantVisualWebHost host)
    {
        var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = host.BaseAddress };
        (await client.GetAsync(TenantVisualWebHost.SignInPath, Ct)).EnsureSuccessStatusCode();
        return client;
    }

    private static async Task<string> PageAsync(TenantVisualWebHost host)
    {
        using var client = await SignInAsync(host);
        using var response = await client.GetAsync("/print-bridge/setup", Ct);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {host.ServerErrors}");
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
    }
}
