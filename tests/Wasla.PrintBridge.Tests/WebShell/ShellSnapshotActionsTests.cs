using Wasla.PrintBridge.Localization;
using Wasla.PrintBridge.Models;
using Wasla.PrintBridge.Services;
using Wasla.PrintBridge.WebShell;
using static Wasla.PrintBridge.Tests.WebShell.WebShellTestSupport;

namespace Wasla.PrintBridge.Tests.WebShell;

/// <summary>Which actions the app offers, and what the printer, the connection and Diagnostics show, all from host truth.</summary>
[Collection(ProcessCultureCollection.Name)]
public sealed class ShellSnapshotActionsTests : IDisposable
{
    private readonly CultureScope _cultureScope = new();
    private readonly ShellTestRig _rig;
    private readonly PrintBridgeLocalizer _localizer;

    public ShellSnapshotActionsTests()
    {
        _rig = new ShellTestRig(Culture());
        _localizer = new PrintBridgeLocalizer(_rig.Culture);
    }

    public void Dispose()
    {
        _rig.Dispose();
        _cultureScope.Dispose();
    }

    [Fact]
    public void RunningAndConnected_OffersStopTestPrintAndChecks()
    {
        var actions = _rig.Factory.Create(Status()).Actions;

        Assert.Equal(new ShellActionsView(
            Start: false,
            Stop: true,
            TestPrint: true,
            CheckConnection: true,
            Reconnect: false,
            ConfigurePrinter: false,
            ResetConnection: true), actions);
    }

    [Fact]
    public void Stopped_OffersStart()
    {
        var snapshot = _rig.Factory.Create(Status(BridgeServerConnectionStatus.Stopped, isRunning: false));

        Assert.True(snapshot.Actions.Start);
        Assert.False(snapshot.Actions.Stop);
        Assert.Equal(ShellPrintingStates.Stopped, snapshot.Printing.State);
        Assert.Equal((ShellPrintingActions.Start, true), (snapshot.Printing.Action!.Id, snapshot.Printing.Action.Primary));
    }

    [Theory]
    [InlineData(PrintBridgeRuntimeIssueCode.ReconnectRequired)]
    [InlineData(PrintBridgeRuntimeIssueCode.DuplicateInstallation)]
    public void BlockingIssues_WithholdStartAndOfferReconnect(PrintBridgeRuntimeIssueCode code)
    {
        var actions = _rig.Factory.Create(Status(BridgeServerConnectionStatus.Error, new PrintBridgeRuntimeIssue(code), isRunning: false)).Actions;

        Assert.False(actions.Start);
        Assert.False(actions.CheckConnection);
        Assert.True(actions.Reconnect);
    }

    [Fact]
    public void MissingToken_WithholdsStartAndReset_AndOffersReconnect()
    {
        using var rig = new ShellTestRig(Culture(), ShellTestRig.NewSettings("  "));

        var actions = rig.Factory.Create(Status(BridgeServerConnectionStatus.NotConfigured, isRunning: false)).Actions;

        Assert.False(actions.Start);
        Assert.False(actions.ResetConnection);
        Assert.False(actions.CheckConnection);
        Assert.True(actions.Reconnect);
    }

    [Theory]
    [InlineData(PrinterHealthStatus.Ready, "ready", true, false)]
    [InlineData(PrinterHealthStatus.NotFound, "notFound", false, true)]
    [InlineData(PrinterHealthStatus.NotConfigured, "notConfigured", false, true)]
    [InlineData(PrinterHealthStatus.DryRun, "dryRun", false, false)]
    public void PrinterHealth_DecidesTestPrintAndPrinterSetup(PrinterHealthStatus health, string state, bool testPrint, bool configure)
    {
        var status = Status(dryRun: health == PrinterHealthStatus.DryRun, printerHealth: health);

        var snapshot = _rig.Factory.Create(status);

        Assert.Equal(state, snapshot.Printer.State);
        Assert.Equal(_localizer.GetPrinterHealthStatus(health), snapshot.Printer.Label);
        Assert.Equal(testPrint, snapshot.Actions.TestPrint);
        Assert.Equal(configure, snapshot.Actions.ConfigurePrinter);
        Assert.Equal(health == PrinterHealthStatus.DryRun, snapshot.DryRun);
    }

    [Fact]
    public async Task InstalledPrinters_ComeFromTheHostCatalog()
    {
        Assert.Empty(_rig.Factory.Create(Status()).Printer.Installed);

        await _rig.Catalog.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["Microsoft Print to PDF", "POS-58"], _rig.Factory.Create(Status()).Printer.Installed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void WithoutAServerDeviceName_TheConnectionNamesNoComputer_NeverTheMachineName(string displayName)
    {
        var snapshot = _rig.Factory.Create(Status(displayName: displayName));

        Assert.Equal(_localizer["Shell.Settings.Connected"], snapshot.Connection.Summary);
        Assert.DoesNotContain("QA-MACHINE", ShellMessageSerializer.SerializePayload(snapshot), StringComparison.Ordinal);
    }

    [Fact]
    public void Connection_NamesTheRestaurant_AndThisComputersNameInThePanel()
    {
        var connection = _rig.Factory.Create(Status()).Connection;

        Assert.Equal(TenantName, connection.Title);
        Assert.Equal(_localizer.GetString("Shell.Settings.ConnectedAs", "Kasa 1"), connection.Summary);
        Assert.Equal(_localizer["Shell.Settings.Connected"], _rig.Factory.Create(Status(displayName: " ")).Connection.Summary);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Connection_WithoutAKnownRestaurant_HasANeutralTitle(string tenantName)
    {
        Assert.Equal(_localizer["Shell.Settings.Connection"], _rig.Factory.Create(Status(tenantName: tenantName)).Connection.Title);
    }

    [Fact]
    public void Connection_WhenItIsNotWorking_SaysWhy_AndNeverClaimsToBeConnected()
    {
        var offline = _rig.Factory.Create(Status(BridgeServerConnectionStatus.Error, new PrintBridgeRuntimeIssue(PrintBridgeRuntimeIssueCode.ServerUnreachable))).Connection;
        var stopped = _rig.Factory.Create(Status(BridgeServerConnectionStatus.Stopped, isRunning: false)).Connection;
        var none = _rig.Factory.Create(Status(BridgeServerConnectionStatus.NotConfigured, isRunning: false)).Connection;

        // The restaurant stays named while its connection is interrupted; without a connection there is no restaurant.
        var unreachable = _localizer.GetRuntimeIssueDetail(new PrintBridgeRuntimeIssue(PrintBridgeRuntimeIssueCode.ServerUnreachable));
        Assert.Equal((TenantName, unreachable), (offline.Title, offline.Summary));
        Assert.Equal((TenantName, _localizer["Shell.Detail.Stopped"]), (stopped.Title, stopped.Summary));
        Assert.Equal((_localizer["Shell.Settings.Connection"], _localizer["Shell.Detail.NotConfigured"]), (none.Title, none.Summary));
        foreach (var connection in new[] { offline, stopped, none })
        {
            Assert.NotEqual(_localizer.GetString("Shell.Settings.ConnectedAs", "Kasa 1"), connection.Summary);
            Assert.NotEqual(string.Empty, connection.Summary);
        }
    }

    [Fact]
    public void Diagnostics_AreOneLine_WithTheLastContactTheLastErrorAndTheWebView2Version()
    {
        var contactUtc = new DateTime(2026, 10, 4, 17, 20, 0, DateTimeKind.Utc);
        var snapshot = _rig.Factory.Create(Status(lastContactUtc: contactUtc));

        var contact = PrintBridgeDateTimeFormatter.FormatDashboardUtc(_rig.Culture.CurrentCulture, contactUtc);
        Assert.Equal(
            _localizer.GetString("Shell.Diagnostics.Summary", contact, "154.0.4258.53"),
            snapshot.Diagnostics.Summary);
    }

    [Fact]
    public void Diagnostics_WithoutAWebView2Version_SaysUnavailable()
    {
        var factory = new ShellSnapshotFactory(_localizer, _rig.Culture, _rig.History.Receipts, _rig.Settings, _rig.Catalog, () => ShellBusyState.Idle, webView2Version: null);

        Assert.EndsWith("WebView2 " + _localizer["Shell.Diagnostics.Unavailable"], factory.Create(Status()).Diagnostics.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Diagnostics_ShowTheErrorCategory_NeverRawExceptionText()
    {
        const string raw = "System.Net.Http.HttpRequestException: secret-host.internal:4431 refused";
        var unexpected = _rig.Factory.Create(Status(BridgeServerConnectionStatus.Error, PrintBridgeRuntimeIssue.FromRaw(raw)));
        var offline = _rig.Factory.Create(Status(BridgeServerConnectionStatus.Error, new PrintBridgeRuntimeIssue(PrintBridgeRuntimeIssueCode.ServerUnreachable)));

        Assert.EndsWith(_localizer["Shell.Detail.UnexpectedError"], unexpected.Diagnostics.Summary, StringComparison.Ordinal);
        Assert.EndsWith(
            _localizer.GetRuntimeIssueDetail(new PrintBridgeRuntimeIssue(PrintBridgeRuntimeIssueCode.ServerUnreachable)),
            offline.Diagnostics.Summary,
            StringComparison.Ordinal);
        Assert.DoesNotContain("secret-host", ShellMessageSerializer.SerializePayload(unexpected), StringComparison.Ordinal);
    }

    [Fact]
    public void BusyFlags_AreTheHostOperationState()
    {
        var busy = new ShellBusyState(
            Engine: false, ConnectionTest: true, ConnectionReset: false, PrintersRefresh: false, PrinterSave: false,
            TestPrint: true, Reprint: false, ConnectionSetup: true, SettingsSave: false);
        var factory = new ShellSnapshotFactory(_localizer, _rig.Culture, _rig.History.Receipts, _rig.Settings, _rig.Catalog, () => busy, "154.0.4258.53");

        Assert.Same(busy, factory.Create(Status()).Busy);
        Assert.Equal(ShellBusyState.Idle, _rig.Factory.Create(Status()).Busy);
    }

    [Theory]
    [InlineData("POS-58", true)]
    [InlineData("pos-58", true)]
    [InlineData("Microsoft Print to PDF", false)]
    [InlineData("", false)]
    public void Printer_ShowsAutoCut_OnlyWhenItWasChosenForTheSavedPrinter(string autoCutPrinter, bool expected)
    {
        _rig.Settings.Replace(
            _rig.Settings.Connection,
            new Wasla.PrintBridge.Options.PrintBridgeOptions { PrinterName = "POS-58", AutoCutPrinterName = autoCutPrinter });

        var printer = _rig.Factory.Create(Status()).Printer;

        Assert.Equal("POS-58", printer.Name);
        Assert.Equal(expected, printer.AutoCut);
    }

    [Fact]
    public void Operational_ShowsTheSavedValuesTheEngineUses_WithTheValidatorRanges()
    {
        _rig.Settings.Replace(
            _rig.Settings.Connection,
            new Wasla.PrintBridge.Options.PrintBridgeOptions
            {
                PrinterName = "POS-58",
                DryRun = true,
                IdlePollIntervalSeconds = 9,
                BusyPollIntervalSeconds = 2,
                ErrorPollIntervalSeconds = 40
            });

        var operational = _rig.Factory.Create(Status(dryRun: true)).Operational;

        Assert.True(operational.TestMode);
        Assert.Equal(new ShellSecondsSetting(9, 1, 300, _localizer.GetString("Shell.Settings.Range", 1, 300)), operational.IdlePoll);
        Assert.Equal(new ShellSecondsSetting(2, 1, 60, _localizer.GetString("Shell.Settings.Range", 1, 60)), operational.BusyPoll);
        Assert.Equal(new ShellSecondsSetting(40, 1, 300, _localizer.GetString("Shell.Settings.Range", 1, 300)), operational.ErrorPoll);
        Assert.Equal(PrintBridgeSettingsValidator.MaxIdlePollIntervalSeconds, operational.IdlePoll.Max);
        Assert.Equal(PrintBridgeSettingsValidator.MaxBusyPollIntervalSeconds, operational.BusyPoll.Max);
    }

    [Fact]
    public void Strings_DoNotIncludeThePreviewNotice()
    {
        Assert.DoesNotContain("Shell.Preview.Notice", ShellSnapshotFactory.StringKeys);
        Assert.DoesNotContain("Shell.Preview.Notice", File.ReadAllText(Path.Combine(AssetsDirectory(), "index.html")), StringComparison.Ordinal);
    }
}
