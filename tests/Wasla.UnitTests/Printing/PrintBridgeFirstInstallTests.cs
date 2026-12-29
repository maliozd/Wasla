using System.Reflection;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.GuidedSetup;
using Wasla.Domain.Enums;
using Wasla.UnitTests.DevelopmentTools;
using Wasla.Web;
using Wasla.Web.Areas.Tenant.Controllers;
using Wasla.Web.GuidedSetup;
using Wasla.Web.Models.PrintBridge;
using Wasla.Web.Security;
using static Wasla.UnitTests.GuidedSetup.GuidedSetupCoordinatorTests;

namespace Wasla.UnitTests.Printing;

/// <summary>
/// The Print Bridge first install: a business without a device gets one linear path for a new one (download, install, open
/// and connect, test the printer) instead of the setup-type choice and reconnect. Until the guided setup is removed, a
/// user whose guided setup is at Print Bridge gets it too, followed by the device guide. The download is the existing same-origin package route and creates nothing; only "open and
/// connect" creates the hidden setup session. The ordinary page keeps its choice and reconnect.
/// </summary>
public sealed partial class PrintBridgeFirstInstallTests
{
    private static readonly string[] Cultures = ["", ".tr-TR", ".en-US", ".ar-SA", ".ru-RU"];
    private static readonly TenantNavigationPermissions Owner = new(true, true, true, true, true, true, true, true, true, true, true);

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _user = Guid.NewGuid();
    private readonly FakeGuidedSetup _state = new();
    private readonly FakeSetupStatus _readiness = new();
    private readonly FakePrintBridgeDevices _devices = new();

    // Server decision -------------------------------------------------------------------------------

    [Theory]
    [InlineData(GuidedSetupStatus.InProgress, GuidedSetupSections.PrintBridge, true, true, true)]
    [InlineData(GuidedSetupStatus.InProgress, GuidedSetupSections.PrintBridge, false, true, false)]
    [InlineData(GuidedSetupStatus.InProgress, GuidedSetupSections.PrintBridge, true, false, false)]
    [InlineData(GuidedSetupStatus.InProgress, GuidedSetupSections.PlatformConnections, true, true, false)]
    [InlineData(GuidedSetupStatus.NotStarted, null, true, true, false)]
    [InlineData(GuidedSetupStatus.Skipped, GuidedSetupSections.PrintBridge, true, true, false)]
    [InlineData(GuidedSetupStatus.Completed, GuidedSetupSections.PrintBridge, true, true, false)]
    public async Task WithADevice_OnlyTheGuidedSectionShowsTheFirstInstall(
        GuidedSetupStatus status, string? section, bool canManageDevices, bool canManageDeviceSecurity, bool expected)
    {
        _state.Set(_user, status, section);
        var permissions = Owner with { CanManagePrintBridgeDevices = canManageDevices, CanManageDeviceSecurity = canManageDeviceSecurity };

        _devices.Add(_tenant, "Kitchen", lastSeenAtUtc: DateTime.UtcNow.AddDays(-2));

        var model = await SetupModel(permissions);

        Assert.Equal(expected, model.IsFirstInstall);
        Assert.Equal(expected, model.GuidedSetup is not null);
    }

    [Fact]
    public async Task ABusinessWithoutADevice_GetsTheFirstInstall_WithoutTheGuide()
    {
        _devices.Add(Guid.NewGuid(), "Another business", lastSeenAtUtc: DateTime.UtcNow);

        var model = await SetupModel(Owner);

        Assert.True(model.IsFirstInstall);
        Assert.Null(model.GuidedSetup);
    }

    /// <summary>The device list leaves out removed devices only, so every other device counts, whatever its state.</summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, -3)]
    [InlineData(true, null)]
    [InlineData(false, -3)]
    public async Task ABusinessWithADevice_KeepsTheGeneralPage_AlsoWhenItIsOfflineOffOrNeverConnected(bool isActive, int? lastSeenDays)
    {
        _devices.Add(_tenant, "Kitchen", isActive, lastSeenDays is { } days ? DateTime.UtcNow.AddDays(days) : null);

        Assert.False((await SetupModel(Owner)).IsFirstInstall);
    }

    [Fact]
    public async Task TheConnectionCheck_AnswersForThisBusinesssDeviceOnly_AndWritesNothing()
    {
        var connected = _devices.Add(_tenant, "New", lastSeenAtUtc: DateTime.UtcNow);
        var waiting = _devices.Add(_tenant, "Waiting");
        var offline = _devices.Add(_tenant, "Offline", lastSeenAtUtc: DateTime.UtcNow.AddMinutes(-10));
        var off = _devices.Add(_tenant, "Off", isActive: false, lastSeenAtUtc: DateTime.UtcNow);
        var other = _devices.Add(Guid.NewGuid(), "Another business", lastSeenAtUtc: DateTime.UtcNow);

        foreach (var (id, expected) in new[] { (connected.Id, true), (waiting.Id, false), (offline.Id, false), (off.Id, false), (other.Id, false), (Guid.NewGuid(), false) })
        {
            var answer = Assert.IsType<OkObjectResult>(await Controller(Owner).SetupDeviceConnection(id, CancellationToken.None));
            Assert.Equal($"{{ connected = {expected} }}", answer.Value!.ToString());
        }

        var method = typeof(PrintBridgeController).GetMethod(nameof(PrintBridgeController.SetupDeviceConnection))!;
        Assert.Equal(TenantPolicies.CanManageDeviceSecurity, method.GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        Assert.True(method.GetCustomAttribute<ResponseCacheAttribute>()!.NoStore);
    }

    [Fact]
    public async Task OpeningTheSetupPage_CreatesNoSessionDeviceOrToken()
    {
        _state.Set(_user, GuidedSetupStatus.InProgress, GuidedSetupSections.PrintBridge);

        // The session fake and the device fake fail the test on any create, regenerate or session call.
        var model = await SetupModel(Owner);

        Assert.True(model.IsFirstInstall);
        Assert.All(_devices.ListedTenants, tenant => Assert.Equal(_tenant, tenant));
        Assert.Equal(0, _state.Writes);
    }

    [Fact]
    public async Task AConnectedUser_StillContinuesToTheDeviceGuide_AndSetUpLaterStillSkipsIt()
    {
        var device = _devices.Add(_tenant, "Kitchen", lastSeenAtUtc: DateTime.UtcNow);
        _readiness.PrintingReady = true;
        _state.Set(_user, GuidedSetupStatus.InProgress, GuidedSetupSections.PrintBridge);

        Assert.Equal($"{GuidedSetupCoordinator.DevicesUrl}/{device.Id}", (await Coordinator(Owner).ContinueAsync(_tenant, _user, Principal(), CancellationToken.None)).RedirectUrl);
        Assert.True((await SetupModel(Owner)).GuidedSetup!.IsReady);

        _readiness.PrintingReady = false;
        var later = await Coordinator(Owner).AdvanceAsync(_tenant, _user, Principal(), GuidedSetupSections.PrintBridge, CancellationToken.None);
        Assert.Equal(GuidedSetupCoordinator.LiveScreenUrl, later.RedirectUrl);
        Assert.False((await SetupModel(Owner)).IsFirstInstall);
    }

    // Download ---------------------------------------------------------------------------------------

    [Fact]
    public async Task TheDownload_IsTheExistingSameOriginPackageRoute_WithNoIdsTokensOrCodes()
    {
        var model = await SetupModel(Owner);
        var method = typeof(PrintBridgeController).GetMethod(nameof(PrintBridgeController.DownloadPackage))!;

        Assert.Equal("/print-bridge/download/package", model.PackageDownloadUrl);
        Assert.DoesNotMatch(new Regex(@"[?#]|tenant|user|token|code|[0-9a-f]{8}-", RegexOptions.IgnoreCase), model.PackageDownloadUrl);
        Assert.Equal("download/package", method.GetCustomAttribute<HttpGetAttribute>()!.Template);
        Assert.Empty(method.GetParameters());
        Assert.Equal(TenantPolicies.CanManageDeviceSecurity, method.GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        Assert.Equal(TenantPolicies.CanManageDeviceSecurity,
            typeof(PrintBridgeController).GetMethod(nameof(PrintBridgeController.Setup))!.GetCustomAttribute<AuthorizeAttribute>()!.Policy);
    }

    [Fact]
    public void TheDownload_ServesTheConfiguredPackageByName_AndCreatesNothing()
    {
        // A stand-in file created for this test only; no real binary is involved.
        var folder = Directory.CreateTempSubdirectory("wasla-print-bridge-download-");
        try
        {
            var package = Path.Combine(folder.FullName, "Wasla.PrintBridge-Setup-x64.exe");
            File.WriteAllText(package, "stand-in");

            var file = Assert.IsType<PhysicalFileResult>(Controller(Owner, packagePath: package).DownloadPackage());

            Assert.Equal(package, file.FileName);
            Assert.Equal("application/vnd.microsoft.portable-executable", file.ContentType);
            Assert.Equal("Wasla.PrintBridge-Setup-x64.exe", file.FileDownloadName);
            Assert.Empty(_devices.ListedTenants);
            Assert.IsType<NotFoundResult>(Controller(Owner, packagePath: Path.Combine(folder.FullName, "missing.exe")).DownloadPackage());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    // Views and script -------------------------------------------------------------------------------

    [Fact]
    public void SetupPage_KeepsTheChoiceAndReconnectOutsideTheFirstInstall()
    {
        var view = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "PrintBridge", "Setup.cshtml");

        Assert.Matches(new Regex(@"@if \(Model\.IsFirstInstall\)\s*\{\s*@await Html\.PartialAsync\(""_PrintBridgeFirstInstall"", Model\)\s*\}\s*else\s*\{\s*<fieldset class=""mb-4"" id=""pbSetupModeGroup"">"), view);
        foreach (var ordinary in new[] { "id=\"pbSetupModeNew\"", "id=\"pbSetupModeReconnect\"", "id=\"pbReconnectDeviceSelect\"", "PrintBridge.Auto.ReconnectModeTitle" })
            Assert.Contains(ordinary, view, StringComparison.Ordinal);
        Assert.Contains("id=\"pbManualSetup\" hidden=\"@Model.IsFirstInstall\"", view, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"@if \(!Model\.IsFirstInstall\)\s*\{\s*<section class=""mb-4 wasla-print-bridge-package-card"" id=""pbPackageSection"">"), view);
        Assert.Contains("firstInstall = Model.IsFirstInstall,", view, StringComparison.Ordinal);
        Assert.Contains("@L[Model.IsFirstInstall ? \"PrintBridge.Manual.TokenIntroNewDevice\" : \"PrintBridge.Manual.TokenIntro\"]", view, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(view, @"PartialAsync\(""_PrintBridgeAutoStatus"""));
    }

    [Fact]
    public void FirstInstall_HasNoChoiceOrReconnect_AndStartsWithAnExplicitDownload()
    {
        var steps = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "PrintBridge", "_PrintBridgeFirstInstall.cshtml");
        var markup = Regex.Replace(steps, @"@\*.*?\*@", string.Empty, RegexOptions.Singleline);

        foreach (var forbidden in new[]
                 {
                     "pbSetupMode", "pbReconnect", "Reconnect", "type=\"radio\"", "<fieldset", "setup/session", "regenerate",
                     "SetupCode", "autoplay", "<iframe", "http-equiv", "location", "<script"
                 })
            Assert.DoesNotContain(forbidden, markup, StringComparison.OrdinalIgnoreCase);

        // Four ordered steps with fixed numbers; only the download step shows at first.
        Assert.Contains("<ol class=\"wasla-print-bridge-first-install\" id=\"pbFirstInstallSteps\">", markup, StringComparison.Ordinal);
        string[] ids = ["pbStepDownload", "pbStepPrepare", "pbStepConnect", "pbStepPrinter"];
        for (var i = 0; i < ids.Length; i++)
        {
            var item = Tag(markup, $"id=\"{ids[i]}\"");
            Assert.StartsWith($"<li value=\"{i + 1}\"", item, StringComparison.Ordinal);
            Assert.Equal(i > 0, item.Contains(" hidden", StringComparison.Ordinal));
        }
        Assert.Equal(4, Regex.Matches(markup, "<li value=").Count);

        // Step 1: a plain download link to the package route, only when the package exists.
        var download = Tag(markup, "id=\"pbDownloadBtn\"");
        Assert.Contains("href=\"@Model.PackageDownloadUrl\"", download, StringComparison.Ordinal);
        Assert.Contains("download=\"@Model.PackageFileName\"", download, StringComparison.Ordinal);
        Assert.Contains("class=\"btn btn-primary\"", download, StringComparison.Ordinal);
        Assert.Contains("@L[\"PrintBridge.FirstInstall.Download.Button\"]", markup, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"@if \(Model\.PackageAvailable\)\s*\{\s*<div class=""wasla-print-bridge-first-install__actions"">\s*<a class=""btn btn-primary"" id=""pbDownloadBtn"""), markup);
        // Missing package: an honest notice, no download control, and "already installed" still there.
        var missing = Section(markup, "else", "</li>");
        Assert.Contains("id=\"pbPackageMissingNotice\" role=\"note\"", missing, StringComparison.Ordinal);
        Assert.Contains("@L[\"PrintBridge.FirstInstall.Download.Missing\"]", missing, StringComparison.Ordinal);
        Assert.Contains("id=\"pbAlreadyInstalledBtn\"", missing, StringComparison.Ordinal);
        foreach (var fake in new[] { "pbDownloadBtn", "disabled", "PackageDownloadUrl", "<a " })
            Assert.DoesNotContain(fake, missing, StringComparison.Ordinal);

        // Step 2 runs the setup (WAS-62) and confirms it; step 3 holds both connection choices and nothing earlier does.
        var prepare = Section(markup, "id=\"pbStepPrepare\"", "</li>\n\n");
        Assert.Equal(
            ["@L[\"PrintBridge.FirstInstall.Prepare.RunSetup\", Model.PackageFileName]", "@L[\"PrintBridge.FirstInstall.Prepare.Runtime\"]", "@L[\"PrintBridge.FirstInstall.Prepare.Run\"]"],
            Regex.Matches(prepare, @"<li>(@L\[[^<]+)</li>").Select(m => m.Groups[1].Value));
        Assert.Contains("<button type=\"button\" class=\"btn btn-primary\" id=\"pbPreparedBtn\" aria-controls=\"pbStepConnect\">@L[\"PrintBridge.FirstInstall.Prepare.Done\"]</button>", prepare, StringComparison.Ordinal);
        var connect = Section(markup, "id=\"pbStepConnect\"", "id=\"pbStepPrinter\"");
        foreach (var control in new[] { "id=\"pbAutoOpenBtn\"", "id=\"pbChooseManualBtn\"", "_PrintBridgeAutoStatus" })
        {
            Assert.Contains(control, connect, StringComparison.Ordinal);
            Assert.Single(Regex.Matches(markup, Regex.Escape(control)));
        }
        Assert.Contains("class=\"btn btn-primary\"", Tag(connect, "id=\"pbAutoOpenBtn\""), StringComparison.Ordinal);
        Assert.Contains("@L[\"PrintBridge.FirstInstall.Connect.Automatic.Button\"]", connect, StringComparison.Ordinal);
        Assert.Contains("@L[\"PrintBridge.Auto.RecommendedBadge\"]", connect, StringComparison.Ordinal);
        Assert.Contains("<button type=\"button\" class=\"btn btn-outline-secondary\" id=\"pbChooseManualBtn\" aria-controls=\"pbManualSetup\">", connect, StringComparison.Ordinal);
        Assert.True(markup.IndexOf("id=\"pbDownloadBtn\"", StringComparison.Ordinal) < markup.IndexOf("id=\"pbPreparedBtn\"", StringComparison.Ordinal));
        Assert.True(markup.IndexOf("id=\"pbPreparedBtn\"", StringComparison.Ordinal) < markup.IndexOf("id=\"pbAutoOpenBtn\"", StringComparison.Ordinal));

        // Accessibility: focus targets for explicit moves, a polite status, real buttons.
        foreach (var title in new[] { "pbStepDownloadTitle", "pbStepPrepareTitle", "pbStepConnectTitle" })
            Assert.Contains("tabindex=\"-1\"", Tag(markup, $"id=\"{title}\""), StringComparison.Ordinal);
        Assert.Contains("id=\"pbDownloadStatus\" role=\"status\" aria-live=\"polite\"", markup, StringComparison.Ordinal);
        Assert.Contains("<button type=\"button\" class=\"btn btn-link\" id=\"pbAlreadyInstalledBtn\" aria-controls=\"pbStepConnect\">", markup, StringComparison.Ordinal);
        Assert.Contains("id=\"pbNotWindowsNotice\" role=\"note\"", markup, StringComparison.Ordinal);

        // No dead download link in the shared fallback, in the first install or on the ordinary page (WAS-128).
        var status = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "PrintBridge", "_PrintBridgeAutoStatus.cshtml");
        Assert.Matches(new Regex(@"@if \(Model\.PackageAvailable\)\s*\{\s*<a class=""btn btn-outline-secondary btn-sm"" href=""@Model\.PackageDownloadUrl"">"), status);

        // The guided panel has no Print Bridge top action any more; "set up later" and the next-section line stay.
        var panel = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_GuidedSetupSectionPanel.cshtml");
        foreach (var removed in new[] { "SetUpNow", "#pbStepDownload", "pbSetupModeGroup" })
            Assert.DoesNotContain(removed, panel, StringComparison.Ordinal);
        Assert.Contains("@L[prefix + \".SetUpLater\"]", panel, StringComparison.Ordinal);
        Assert.Contains("@L[\"GuidedSetup.Panel.Next\"", panel, StringComparison.Ordinal);
        Assert.Contains("@L[\"GuidedSetup.PrintBridge.Install\", L[\"PrintBridge.FirstInstall.Connect.Automatic.Button\"].Value]", panel, StringComparison.Ordinal);
    }

    [Fact]
    public void TheLocalPackage_StaysOutOfGit()
    {
        var ignore = File.ReadAllLines(Path.Combine(Root(), ".gitignore")).Select(line => line.Trim()).ToArray();

        // The release script's output folder and the Web app's default download folder are both ignored (WAS-62: the
        // setup EXE, the MSI and the support ZIP).
        Assert.Contains("artifacts/", ignore);
        foreach (var extension in new[] { "exe", "msi", "zip" })
            Assert.Contains($"src/Wasla.Web/wwwroot/downloads/wasla-print-bridge/*.{extension}", ignore);
        Assert.Equal("downloads/wasla-print-bridge", Wasla.Web.PrintBridge.PrintBridgePackagePaths.DefaultRelativeFolder);
        var script = Read("scripts", "release", "package-print-bridge.ps1");
        Assert.Contains("'artifacts\\print-bridge'", script, StringComparison.Ordinal);
        Assert.Contains("$setupName = 'Wasla.PrintBridge-Setup-x64.exe'", script, StringComparison.Ordinal);
        Assert.Contains("'src\\Wasla.Web\\wwwroot\\downloads\\wasla-print-bridge'", script, StringComparison.Ordinal);
    }

    [Fact]
    public void SetupScript_CreatesTheSessionAndOpensTheApp_OnlyFromOpenAndConnect()
    {
        var script = Read("src", "Wasla.Web", "wwwroot", "js", "print-bridge", "print-bridge-setup.js");
        var automatic = Section(script, "function startAutomaticSetup(ev)", "function stopSpinnerReset()");
        var firstInstall = Section(script, "// --- First install", "function bindManualSectionLinks()");
        var onLoad = Section(script, "document.addEventListener(\"DOMContentLoaded\"", "})();");

        Assert.Single(Regex.Matches(script, @"WaslaRequests\.send\(cfg\.sessionCreateUrl"));
        Assert.Contains("WaslaRequests.send(cfg.sessionCreateUrl", automatic, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(script, @"window\.location\.href = "));
        Assert.Contains("window.location.href = res.body.protocolUrl;", automatic, StringComparison.Ordinal);
        Assert.Contains("openBtn.addEventListener(\"click\", startAutomaticSetup)", script, StringComparison.Ordinal);
        foreach (var forbidden in new[] { "fetch(", "WaslaRequests", "postForm(", "startAutomaticSetup", "location.href", "manualDeviceCreateUrl", "regenerate" })
            Assert.DoesNotContain(forbidden, firstInstall, StringComparison.Ordinal);
        foreach (var forbidden in new[] { "fetch(", "WaslaRequests", "postForm(", "startAutomaticSetup()", "location" })
            Assert.DoesNotContain(forbidden, onLoad, StringComparison.Ordinal);
        Assert.Contains("if (!cfg.firstInstall) return;", firstInstall, StringComparison.Ordinal);
    }

    [Fact]
    public void Help_FollowsDownloadInstallOpenChooseConnectionThenTest()
    {
        var help = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Help", "Index.cshtml");
        var article = Section(help, "<article id=\"help-print-bridge\"", "</article>");
        var english = Load(".en-US");

        var steps = Regex.Matches(article, @"<li>@L\[""(Help\.PrintBridge\.Step\d)""").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(new[] { "Help.PrintBridge.Step1", "Help.PrintBridge.Step2", "Help.PrintBridge.Step3", "Help.PrintBridge.Step4", "Help.PrintBridge.Step5", "Help.PrintBridge.Step6" }, steps);
        Assert.Contains("<li>@L[\"Help.PrintBridge.Step3\"]</li>", article, StringComparison.Ordinal);
        Assert.Contains("@L[\"Help.PrintBridge.Step4\", L[\"PrintBridge.FirstInstall.Connect.Automatic.Button\"].Value]", article, StringComparison.Ordinal);
        Assert.Contains("@L[\"Help.PrintBridge.Step6\", L[\"Help.PrintBridgeDevices.Title\"].Value]", article, StringComparison.Ordinal);

        // WAS-62: download the setup, run it (administrator permission; it installs the WebView2 Runtime if missing), open
        // the app. Nothing to extract, no separate .NET runtime.
        Assert.Contains("download Print Bridge setup", english["Help.PrintBridge.Step1"], StringComparison.Ordinal);
        Assert.Contains("Run the setup file", english["Help.PrintBridge.Step2"], StringComparison.Ordinal);
        Assert.Contains("administrator permission", english["Help.PrintBridge.Step2"], StringComparison.Ordinal);
        Assert.Contains("Microsoft Edge WebView2 Runtime", english["Help.PrintBridge.Step2"], StringComparison.Ordinal);
        Assert.Contains("open Wasla Print Bridge", english["Help.PrintBridge.Step3"], StringComparison.Ordinal);
        Assert.Contains("Start menu", english["Help.PrintBridge.Step3"], StringComparison.Ordinal);
        Assert.Contains("choose how to connect: \"{0}\"", english["Help.PrintBridge.Step4"], StringComparison.Ordinal);
        Assert.Contains("connect manually", english["Help.PrintBridge.Step4"], StringComparison.Ordinal);
        Assert.Contains("\"Print test receipt\"", english["Help.PrintBridge.Step5"], StringComparison.Ordinal);
        Assert.Contains("get to know your device", english["Help.PrintBridge.Step6"], StringComparison.Ordinal);
    }

    [Fact]
    public void SetupCopy_OffersTheSetup_NotAPortablePackage()
    {
        var sources = new[]
        {
            Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "PrintBridge", "Setup.cshtml"),
            Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "PrintBridge", "_PrintBridgeFirstInstall.cshtml"),
            Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Shared", "_GuidedSetupSectionPanel.cshtml"),
            Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "Help", "Index.cshtml")
        };
        var used = sources.SelectMany(s => Regex.Matches(s, "L\\[\"([A-Za-z0-9_.]+)\"").Select(m => m.Groups[1].Value)).Distinct().ToArray();

        // WAS-62: the restaurant flow is the setup EXE. The ZIP, extracting it and a separate .NET runtime are gone from
        // every text these pages show, in every language.
        foreach (var culture in Cultures)
        {
            var resources = Load(culture);
            foreach (var key in used.Where(resources.ContainsKey))
            {
                Assert.DoesNotMatch(new Regex("portable|taşınabilir|المحمولة|портатив", RegexOptions.IgnoreCase), resources[key]);
                Assert.DoesNotContain("ZIP", resources[key], StringComparison.Ordinal);
                Assert.DoesNotContain(".NET 8", resources[key], StringComparison.Ordinal);
            }

            Assert.Equal("Wasla.PrintBridge-Setup-x64.exe", resources["PrintBridge.PackagePlaceholderFileName"]);
        }

        Assert.Equal("Download Print Bridge setup", Load(".en-US")["PrintBridge.FirstInstall.Download.Title"]);
    }

    // Localization -----------------------------------------------------------------------------------

    [Fact]
    public void FirstInstallCopy_ExistsInAllFiveCultures_WithMatchingPlaceholders()
    {
        var english = Load(".en-US");
        var keys = english.Keys
            .Where(k => k.StartsWith("PrintBridge.FirstInstall.", StringComparison.Ordinal) || Regex.IsMatch(k, @"^Help\.PrintBridge\.Step\d$"))
            .Append("PrintBridge.Manual.TokenIntroNewDevice")
            .ToArray();
        Assert.Equal(24 + 6 + 1, keys.Length);

        foreach (var culture in Cultures)
        {
            var resources = Load(culture);
            foreach (var key in keys)
            {
                Assert.False(string.IsNullOrWhiteSpace(resources.GetValueOrDefault(key)), $"{key} is missing in '{culture}'.");
                Assert.Equal(Placeholders(english[key]), Placeholders(resources[key]));
                Assert.DoesNotMatch(new Regex("setup code|one-time code|kurulum kod", RegexOptions.IgnoreCase), resources[key]);
            }
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(".tr-TR")]
    [InlineData(".en-US")]
    [InlineData(".ar-SA")]
    [InlineData(".ru-RU")]
    public void PrinterSteps_NameTheDesktopAppsRealControls(string culture)
    {
        var copy = Load(culture);
        var desktop = LoadResx(Path.Combine(Root(), "src", "Wasla.PrintBridge", "Resources", $"PrintBridgeResources{culture}.resx"));

        foreach (var key in new[] { "PrintBridge.FirstInstall.Printer.Body", "Help.PrintBridge.Step5" })
        foreach (var label in new[] { desktop["Shell.Action.TestReceipt"], desktop["Shell.Setup.Finish"] })
            Assert.Contains(label, copy[key], StringComparison.Ordinal);
        foreach (var key in new[] { "GuidedSetup.PrintBridge.Printer", "Help.TestPrint.Body" })
            Assert.Contains(desktop["Shell.Action.TestReceipt"], copy[key], StringComparison.Ordinal);
        // The setup step names the downloaded file ({0}) and the runtime it installs; the last step names setup's own
        // Launch button, which is in English (the setup's window is not localized yet).
        Assert.Contains("{0}", copy["PrintBridge.FirstInstall.Prepare.RunSetup"], StringComparison.Ordinal);
        Assert.Contains("Microsoft Edge WebView2 Runtime", copy["PrintBridge.FirstInstall.Prepare.Runtime"], StringComparison.Ordinal);
        Assert.Contains("Launch", copy["PrintBridge.FirstInstall.Prepare.Run"], StringComparison.Ordinal);
        Assert.Contains("Windows 10", copy["PrintBridge.FirstInstall.Download.Requirement"], StringComparison.Ordinal);
    }

    // Helpers ----------------------------------------------------------------------------------------

    private ClaimsPrincipal Principal() =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, _user.ToString())], "Tenant"));

    private GuidedSetupCoordinator Coordinator(TenantNavigationPermissions permissions) =>
        new(_state, new FixedNavigation(permissions), _readiness, new FakeDemos(), _devices, new CapturingLogger());

    private async Task<PrintBridgeSetupViewModel> SetupModel(TenantNavigationPermissions permissions) =>
        Assert.IsType<PrintBridgeSetupViewModel>(Assert.IsType<ViewResult>(await Controller(permissions).Setup(CancellationToken.None)).Model);

    private PrintBridgeController Controller(TenantNavigationPermissions permissions, string? packagePath = null)
    {
        var settings = new Dictionary<string, string?> { ["Wasla:TenantWebBaseUrl"] = "https://tenant.app.wasla.local/" };
        if (packagePath is not null)
            settings["Wasla:PrintBridgeDownload:PackagePath"] = packagePath;

        var httpContext = new DefaultHttpContext { User = Principal() };
        return new PrintBridgeController(
            new FixedTenant(_tenant),
            _devices,
            new NoSetupSessions(),
            null!,
            new TestHostEnvironment("Production"),
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
            new KeyLocalizer(),
            Coordinator(permissions),
            new AllowAll())
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
            TempData = new TempDataDictionary(httpContext, new NullTempDataProvider()),
            Url = new NoRouteUrlHelper()
        };
    }

    private static string[] Placeholders(string value) =>
        PlaceholderPattern().Matches(value).Select(m => m.Value).Order(StringComparer.Ordinal).ToArray();

    /// <summary>The text from <paramref name="start"/> up to the next <paramref name="end"/>.</summary>
    private static string Section(string source, string start, string end)
    {
        var from = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"'{start}' not found");
        var to = source.IndexOf(end, from + start.Length, StringComparison.Ordinal);
        Assert.True(to > from, $"'{end}' not found after '{start}'");
        return source[from..to];
    }

    /// <summary>The whole start tag that contains <paramref name="marker"/>.</summary>
    private static string Tag(string source, string marker)
    {
        var at = source.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(at >= 0, $"'{marker}' not found.");
        var open = source.LastIndexOf('<', at);
        var close = source.IndexOf('>', at);
        return source[open..(close + 1)];
    }

    private static Dictionary<string, string> Load(string culture) =>
        LoadResx(Path.Combine(Root(), "src", "Wasla.Web", "Resources", $"SharedResource{culture}.resx"));

    private static Dictionary<string, string> LoadResx(string path) =>
        XDocument.Load(path)
            .Root!
            .Elements("data")
            .Where(element => element.Attribute("name") is not null)
            .ToDictionary(element => element.Attribute("name")!.Value, element => element.Element("value")?.Value.Trim() ?? string.Empty, StringComparer.Ordinal);

    // Normalized so the contract does not depend on the checkout's line endings (CRLF on Windows with autocrlf).
    private static string Read(params string[] segments) =>
        File.ReadAllText(Path.Combine([Root(), .. segments])).ReplaceLineEndings("\n");

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Wasla.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root was not found.");
    }

    [GeneratedRegex(@"\{\d+\}")]
    private static partial Regex PlaceholderPattern();

    /// <summary>Opening the page or downloading must never touch setup sessions.</summary>
    private sealed class NoSetupSessions : IPrintBridgeSetupSessionService
    {
        public Task<PrintBridgeSetupSessionCreated> CreateSessionAsync(Guid tenantId, PrintBridgeSetupMode setupMode, Guid? deviceId, string serverUrl, string? defaultDeviceName, bool confirmReplaceActiveToken, CancellationToken ct) => throw new InvalidOperationException("No setup session may be created here.");
        public Task<PrintBridgeSetupExchangeResult?> ExchangeAsync(string rawCode, PrintBridgeSetupClientInfo clientInfo, CancellationToken ct) => throw new InvalidOperationException();
        public Task<bool> CompleteAsync(Guid sessionId, string completionCredential, bool connectionVerified, CancellationToken ct) => throw new InvalidOperationException();
        public Task<PrintBridgeSetupStatusDto?> GetStatusAsync(Guid tenantId, Guid sessionId, CancellationToken ct) => throw new InvalidOperationException();
        public Task<PrintBridgeTransferPreview> PreviewTransferAsync(PrintBridgeTransferRequest request, CancellationToken ct) => throw new InvalidOperationException();
        public Task<PrintBridgeTransferResult> TransferAsync(PrintBridgeTransferRequest request, CancellationToken ct) => throw new InvalidOperationException();
    }

    private sealed class AllowAll : IAuthorizationService
    {
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements) =>
            Task.FromResult(AuthorizationResult.Success());

        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName) =>
            Task.FromResult(AuthorizationResult.Success());
    }

    private sealed class NoRouteUrlHelper : IUrlHelper
    {
        public ActionContext ActionContext { get; } = new();
        public string? Action(UrlActionContext actionContext) => null;
        public string? Content(string? contentPath) => contentPath;
        public bool IsLocalUrl(string? url) => true;
        public string? Link(string? routeName, object? values) => null;
        public string? RouteUrl(UrlRouteContext routeContext) => null;
    }

    private sealed class KeyLocalizer : IStringLocalizer<SharedResource>
    {
        public LocalizedString this[string name] => new(name, name);
        public LocalizedString this[string name, params object[] arguments] => new(name, name);
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }

    private sealed class NullTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
