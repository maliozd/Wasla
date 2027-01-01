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
using Wasla.Domain.Enums;
using Wasla.UnitTests.DevelopmentTools;
using Wasla.Web;
using Wasla.Web.Areas.Tenant.Controllers;
using Wasla.Web.Models.PrintBridge;
using Wasla.Web.Security;
using static Wasla.UnitTests.Web.TenantWebFakes;

namespace Wasla.UnitTests.Printing;

/// <summary>
/// The Print Bridge first install: a business without a device gets one linear path for a new one (download, install, open
/// and connect, test the printer) instead of the setup-type choice and reconnect. The download is the existing same-origin package route and creates nothing; only "open and
/// connect" creates the hidden setup session. The ordinary page keeps its choice and reconnect. The page as it is drawn is in
/// <c>Web/PrintBridgeFirstInstallWebTests</c> and <c>Web/PrintBridgeFirstInstallBrowserTests</c>.
/// </summary>
public sealed partial class PrintBridgeFirstInstallTests
{
    private static readonly string[] Cultures = ["", ".tr-TR", ".en-US", ".ar-SA", ".ru-RU"];
    private static readonly TenantNavigationPermissions Owner = new(true, true, true, true, true, true, true, true, true, true, true);

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _user = Guid.NewGuid();
    private readonly FakePrintBridgeDevices _devices = new();

    // Server decision -------------------------------------------------------------------------------

    [Fact]
    public async Task ABusinessWithoutADevice_GetsTheFirstInstall()
    {
        _devices.Add(Guid.NewGuid(), "Another business", lastSeenAtUtc: DateTime.UtcNow);

        var model = await SetupModel(Owner);

        Assert.True(model.IsFirstInstall);
        Assert.False(model.ContinuesManually);
    }

    /// <summary>Beside a device that was used, one that waits for its first connection changes nothing.</summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, -3)]
    [InlineData(false, -3)]
    public async Task ABusinessWithAUsedDevice_KeepsTheGeneralPage_AlsoWhenItIsOfflineOrOff(bool isActive, int lastSeenDays)
    {
        _devices.Add(_tenant, "Kitchen", isActive, DateTime.UtcNow.AddDays(lastSeenDays));
        _devices.Add(_tenant, "Waiting");

        var model = await SetupModel(Owner);

        Assert.Equal((false, false), (model.IsFirstInstall, model.ContinuesManually));
    }

    /// <summary>A token that was made and never used leaves the first install unfinished: it goes on at that step (WAS-400).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABusinessWhoseDevicesWereNeverUsed_IsStillInTheFirstInstall(bool isActive)
    {
        _devices.Add(_tenant, "Waiting", isActive);

        var model = await SetupModel(Owner);

        // One that was switched off is not taken again, so the setup starts at its beginning.
        Assert.Equal((true, isActive), (model.IsFirstInstall, model.ContinuesManually));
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
        // The session fake and the device fake fail the test on any create, regenerate or session call.
        var model = await SetupModel(Owner);

        Assert.True(model.IsFirstInstall);
        Assert.All(_devices.ListedTenants, tenant => Assert.Equal(_tenant, tenant));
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

    // The page itself is checked over HTTP and in a browser: Web/PrintBridgeFirstInstallWebTests and
    // Web/PrintBridgeFirstInstallBrowserTests.

    [Fact]
    public void TheSharedFallback_HasNoDeadDownloadLink()
    {
        // In the first install and on the general page (WAS-128).
        var status = Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "PrintBridge", "_PrintBridgeAutoStatus.cshtml");
        Assert.Matches(new Regex(@"@if \(Model\.PackageAvailable\)\s*\{\s*<a class=""btn btn-outline-secondary btn-sm"" href=""@Model\.PackageDownloadUrl"">"), status);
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
        var article = Section(help, "case \"help-print-bridge\":", "break;");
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
            Read("src", "Wasla.Web", "Areas", "Tenant", "Views", "PrintBridge", "_PrintBridgeCableScene.cshtml"),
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

        Assert.Equal("Download Print Bridge", Load(".en-US")["PrintBridge.FirstInstall.Download.Title"]);
    }

    // Localization -----------------------------------------------------------------------------------

    [Fact]
    public void FirstInstallCopy_ExistsInAllFiveCultures_WithMatchingPlaceholders()
    {
        var english = Load(".en-US");
        var keys = english.Keys
            .Where(k => k.StartsWith("PrintBridge.FirstInstall.", StringComparison.Ordinal) || Regex.IsMatch(k, @"^Help\.PrintBridge\.Step\d$"))
            .ToArray();
        Assert.Equal(46 + 6, keys.Length);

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

        foreach (var key in new[] { "PrintBridge.FirstInstall.Done.Body", "Help.PrintBridge.Step5" })
        foreach (var label in new[] { desktop["Shell.Action.TestReceipt"], desktop["Shell.Setup.Finish"] })
            Assert.Contains(label, copy[key], StringComparison.Ordinal);
        foreach (var key in new[] { "Help.TestPrint.Body" })
            Assert.Contains(desktop["Shell.Action.TestReceipt"], copy[key], StringComparison.Ordinal);
        // The setup step names the runtime it installs and setup's own Launch button, which is in English (the setup's
        // window is not localized yet).
        Assert.Contains("Microsoft Edge WebView2 Runtime", copy["PrintBridge.FirstInstall.Prepare.Runtime"], StringComparison.Ordinal);
        Assert.Contains("Launch", copy["PrintBridge.FirstInstall.Prepare.Body"], StringComparison.Ordinal);
        Assert.Contains("Windows 10", copy["PrintBridge.FirstInstall.Download.Requirement"], StringComparison.Ordinal);
    }

    // Helpers ----------------------------------------------------------------------------------------

    private ClaimsPrincipal Principal() =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, _user.ToString())], "Tenant"));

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
