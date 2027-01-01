using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Wasla.PrintBridge.Localization;
using Wasla.PrintBridge.Models;
using Wasla.PrintBridge.Options;
using Wasla.PrintBridge.Services;

namespace Wasla.PrintBridge.WebShell;

/// <summary>
/// Projects engine, settings and host operation state into the page model, using the existing Print Bridge
/// resources and date formats so the window, the tray and the receipts say the same thing.
/// </summary>
public sealed class ShellSnapshotFactory
{
    /// <summary>Static page labels. Only keys without format placeholders; formatted values travel as fields.</summary>
    public static readonly IReadOnlyList<string> StringKeys =
    [
        "Common.AppTitle",
        "Settings.Language",
        "Shell.Nav.Label",
        "Shell.Tab.Receipts",
        "Tab.Settings",
        "Shell.Receipts.List",
        "Shell.Receipts.Last",
        "Shell.Receipts.Chosen",
        "Shell.Receipts.BackToLast",
        "Shell.Receipts.Back",
        "Shell.Receipts.DidItPrint",
        "Shell.Receipts.SearchClose",
        "JobStatus.Uncertain",
        "Shell.Action.Stop",
        "Shell.Action.TestReceipt",
        "Button.Refresh",
        "Button.OpenLogsFolder",
        "Button.ResetConnection",
        "Button.ResetConnectionConfirm",
        "Shell.Action.Reprint",
        "Shell.Action.Print",
        "Shell.Printer.ServiceScope",
        "Shell.History.Printed",
        "Shell.History.NotPrinted",
        "Shell.Action.Connect",
        "Shell.Setup.Page.Title",
        "Shell.Setup.Page.Help",
        "Shell.Setup.Page.Step1",
        "Shell.Setup.Page.Step2",
        "Shell.Setup.Page.ManualHint",
        "Shell.Setup.Printer.Title",
        "Shell.Setup.Printer.Help",
        "Shell.Setup.Finish",
        "Shell.Action.ChangeConnection",
        "Shell.Action.Reconnect",
        "Shell.Action.Working",
        "Shell.Action.Cancel",
        "Shell.Tile.Printer",
        "Shell.Printer.Title",
        "Shell.Printer.SavedOnChoice",
        "Shell.Printer.Placeholder",
        "Shell.Printer.NoneInstalled",
        "Shell.Printer.SavedNotInstalled",
        "Shell.Printer.AutoCut",
        "Shell.Printer.AutoCutHelp",
        "Shell.Printer.ReceiptForm",
        "Shell.Printer.ReceiptFormHelp",
        "Shell.Printer.ReceiptForm.Wide",
        "Shell.Printer.ReceiptForm.Narrow",
        "Shell.Printer.ReceiptForm.Text",
        "PrintHistory.Search",
        "PrintHistory.SearchPlaceholder",
        "Shell.History.ConfirmReprint",
        "Shell.History.Loading",
        "Shell.Settings.ConnectionSection",
        "Shell.Receipts.Content",
        "Shell.Tools",
        "Shell.ReceiptSettings.Title",
        "Shell.ReceiptSettings.Help",
        "Shell.ReceiptSettings.Loading",
        "Shell.ReceiptSettings.Retry",
        "Shell.SavedMark",
        "Shell.ReceiptPreview.Title",
        "Shell.ReceiptPreview.Wide",
        "Shell.ReceiptPreview.Narrow",
        "Shell.ReceiptPreview.Text",
        "Shell.ReceiptPreview.Failed",
        "Shell.ReceiptSettings.Always",
        "Shell.ReceiptSettings.Language",
        "Shell.ReceiptSettings.ArabicNote",
        "Shell.ReceiptSettings.TextSize",
        "Shell.ReceiptSettings.TextSizeHelp",
        "Shell.ReceiptSettings.TextSize.ExtraSmall",
        "Shell.ReceiptSettings.TextSize.Small",
        "Shell.ReceiptSettings.TextSize.Normal",
        "Shell.ReceiptSettings.TextSize.Large",
        "Shell.ReceiptSettings.TextSize.ExtraLarge",
        "Shell.ReceiptSettings.Header",
        "Shell.ReceiptSettings.HeaderHelp",
        "Shell.ReceiptSettings.Footer",
        "Shell.ReceiptSettings.Group.Order",
        "Shell.ReceiptSettings.Group.Customer",
        "Shell.ReceiptSettings.Group.Products",
        "Shell.ReceiptSettings.Group.Amounts",
        "Shell.ReceiptSettings.Field.WaslaLogo",
        "Shell.ReceiptSettings.Field.RestaurantName",
        "Shell.ReceiptSettings.Field.PlatformName",
        "Shell.ReceiptSettings.Field.ReceivedTime",
        "Shell.ReceiptSettings.Field.PaymentMethod",
        "Shell.ReceiptSettings.Field.CustomerName",
        "Shell.ReceiptSettings.Field.CustomerPhone",
        "Shell.ReceiptSettings.Field.DeliveryAddress",
        "Shell.ReceiptSettings.Field.ProductNotes",
        "Shell.ReceiptSettings.Field.ProductOptions",
        "Shell.ReceiptSettings.Field.Subtotal",
        "Shell.ReceiptSettings.Field.Discount",
        "Shell.ReceiptSettings.Field.DeliveryFee",
        "Shell.Settings.Application",
        "Shell.Settings.Theme",
        "Shell.Settings.Theme.System",
        "Shell.Settings.Theme.Light",
        "Shell.Settings.Theme.Dark",
        "Shell.Settings.Advanced",
        "Shell.Settings.AdvancedHelp",
        "Settings.ResetConnectionHelp",
        "Shell.Settings.On",
        "Shell.Settings.Off",
        "Shell.Settings.TestMode",
        "Shell.Settings.TestModeHelp",
        "Shell.Settings.Intervals",
        "Shell.Settings.IntervalsHelp",
        "Shell.Settings.Seconds",
        "Shell.Settings.IdlePoll",
        "Shell.Settings.BusyPoll",
        "Shell.Settings.ErrorPoll",
        "Shell.Settings.Unsaved",
        "Shell.Settings.Invalid",
        "Button.SaveSettings",
        "Shell.Diagnostics.Title",
        "Shell.Toast.Dismiss",
        "Shell.Update.Progress",
        "Shell.Update.Check",
        "Shell.Update.CheckAgain",
        "Shell.Update.Start",
        "Shell.Update.Retry",
        "Shell.Update.Cancel"
    ];

    /// <summary>Resource keys this projection may emit as labels or details, in addition to <see cref="StringKeys"/>.</summary>
    public static readonly IReadOnlyList<string> StateKeys =
    [
        "Shell.Detail.Connecting",
        "Shell.Detail.Stopped",
        "Shell.Detail.NotConfigured",
        "Shell.Detail.UnexpectedError",
        "Shell.Settings.Connection",
        "Shell.Settings.Connected",
        "Shell.Settings.ConnectedAs",
        "Shell.Settings.Range",
        "Shell.Diagnostics.Summary",
        "Shell.Diagnostics.SummaryWithError",
        "Shell.Diagnostics.Unavailable",
        "Shell.ReceiptSettings.Saved",
        "Shell.ReceiptSettings.Changed",
        "Shell.ReceiptSettings.Unknown",
        "Shell.ReceiptSettings.OldServer",
        .. ShellPrinting.ResourceKeys,
        .. ShellReceipts.ResourceKeys,
        .. ShellHistory.ResourceKeys,
        .. ShellUpdates.ResourceKeys
    ];

    private readonly PrintBridgeLocalizer _localizer;
    private readonly PrintBridgeCultureService _cultureService;
    private readonly IPrintBridgeSettingsView? _settings;
    private readonly IPrinterCatalog? _printers;
    private readonly Func<ShellBusyState> _busy;
    private readonly string? _webView2Version;
    private readonly Func<string?, bool> _installedForThisUserOnly;
    private readonly Func<ShellUpdateView> _update;
    private readonly ShellReceipts _receipts;
    private readonly ShellPrinting _printing;

    /// <param name="receipts">Projects the receipts with the list's handles (<see cref="ShellHistory.Receipts"/>).</param>
    /// <param name="update">The update section (WAS-63); without it the section says updates are unavailable.</param>
    public ShellSnapshotFactory(
        PrintBridgeLocalizer localizer,
        PrintBridgeCultureService cultureService,
        ShellReceipts receipts,
        IPrintBridgeSettingsView? settings = null,
        IPrinterCatalog? printers = null,
        Func<ShellBusyState>? busy = null,
        string? webView2Version = null,
        Func<string?, bool>? installedForThisUser = null,
        Func<ShellUpdateView>? update = null)
    {
        _localizer = localizer;
        _cultureService = cultureService;
        _receipts = receipts;
        _printing = new ShellPrinting(localizer);
        _settings = settings;
        _printers = printers;
        _busy = busy ?? (() => ShellBusyState.Idle);
        _webView2Version = webView2Version;
        _installedForThisUserOnly = installedForThisUser ?? (_ => false);
        _update = update ?? (() => ShellUpdates.Unavailable(localizer, ShellUpdateBusyView.Idle));
    }

    public ShellSnapshot Create(PrintBridgeRuntimeStatus status)
    {
        var culture = _cultureService.CurrentCulture;
        var connection = CreateConnection(status);
        var printerName = string.IsNullOrWhiteSpace(status.PrinterName) ? null : status.PrinterName.Trim();
        // WAS-61: the service cannot see a printer installed only in this user's profile; say so, with the fix.
        var userOnlyPrinter = status.PrinterHealthStatus == PrinterHealthStatus.NotFound && _installedForThisUserOnly(status.PrinterName);
        var printerLabel = userOnlyPrinter
            ? _localizer["Shell.Printer.UserOnly"]
            : _localizer.GetPrinterHealthStatus(status.PrinterHealthStatus);
        var update = _update();
        var lastReceipt = status.LastReceipt is { } last ? _receipts.Create(last) : null;

        return new ShellSnapshot(
            Culture: culture.Name,
            Direction: _cultureService.IsRightToLeft ? "rtl" : "ltr",
            Connection: connection,
            Printing: _printing.Create(
                status,
                hasSavedToken: _settings?.HasSavedToken ?? false,
                update,
                hasReceipt: lastReceipt is not null,
                stoppedByUser: _settings?.Bridge.PrintingStoppedByUser ?? false,
                userOnlyPrinter),
            Printer: new ShellPrinterView(
                printerName,
                ToPrinterState(status.PrinterHealthStatus),
                printerLabel,
                _printers?.Installed ?? Array.Empty<string>(),
                _settings?.Bridge is { } saved && saved.CutsAfterEachCopy(printerName),
                _settings?.Bridge.ReceiptFormFor(printerName) ?? ReceiptForms.Text,
                userOnlyPrinter),
            LastReceipt: lastReceipt,
            ReceiptToCheck: status.ReceiptToCheck is { } check ? _receipts.Create(check) : null,
            ReceiptsVersion: DescribeReceiptsVersion(status),
            Actions: CreateActions(status, connection.State),
            Busy: _busy(),
            Diagnostics: new ShellDiagnosticsView(DescribeDiagnostics(status)),
            DryRun: status.DryRun,
            Operational: CreateOperational(status),
            Update: update,
            Theme: UiThemes.Normalize(_settings?.Ui.Theme),
            Languages: SupportedCultures.All
                .Select(c => new ShellLanguageOption(c, SupportedCultures.GetNativeName(c)))
                .ToArray(),
            Strings: StringKeys.ToDictionary(key => key, key => _localizer[key], StringComparer.Ordinal));
    }

    /// <summary>
    /// Maps engine state to the page's connection state. Blocking lifecycle issues (reconnect required,
    /// disabled by admin, duplicate installation) are errors; an unreachable server is offline.
    /// </summary>
    public static string MapConnectionState(PrintBridgeRuntimeStatus status)
    {
        if (status.LastIssue is { IsBlockingLifecycleIssue: true })
            return ShellConnectionStates.Error;

        return status.ServerConnectionStatus switch
        {
            BridgeServerConnectionStatus.NotConfigured => ShellConnectionStates.NotConfigured,
            BridgeServerConnectionStatus.Connected => ShellConnectionStates.Online,
            BridgeServerConnectionStatus.Disconnected => ShellConnectionStates.Connecting,
            BridgeServerConnectionStatus.Stopped => ShellConnectionStates.Stopped,
            BridgeServerConnectionStatus.Error when status.LastIssue?.Code == PrintBridgeRuntimeIssueCode.ServerUnreachable
                => ShellConnectionStates.Offline,
            _ => ShellConnectionStates.Error
        };
    }

    /// <summary>
    /// The actions the page may offer. Start is withheld while a reconnect is required
    /// (<see cref="PrintBridgePollingGate"/>); test print needs a ready printer outside test mode.
    /// </summary>
    internal ShellActionsView CreateActions(PrintBridgeRuntimeStatus status, string connectionState)
    {
        // While the app cannot use the engine (WAS-61: the service is not reachable, or cannot print), nothing is offered.
        if (status.LastIssue is { IsServiceIssue: true })
            return new ShellActionsView(false, false, false, false, false, false, false);

        var hasToken = _settings?.HasSavedToken ?? false;
        var requiresReconnect = PrintBridgePollingGate.RequiresReconnectBeforeStart(hasToken, status.LastIssue)
                                || status.LastIssue?.Code == PrintBridgeRuntimeIssueCode.DuplicateInstallation
                                || connectionState == ShellConnectionStates.NotConfigured;
        var configured = connectionState != ShellConnectionStates.NotConfigured;

        return new ShellActionsView(
            Start: !status.IsRunning && !requiresReconnect,
            Stop: status.IsRunning,
            TestPrint: status.PrinterHealthStatus == PrinterHealthStatus.Ready,
            CheckConnection: configured && !requiresReconnect,
            Reconnect: requiresReconnect,
            ConfigurePrinter: ShellPrinting.IsPrinterNotChosen(status) || status.PrinterHealthStatus == PrinterHealthStatus.NotFound,
            ResetConnection: hasToken);
    }

    private ShellConnectionView CreateConnection(PrintBridgeRuntimeStatus status)
    {
        var state = MapConnectionState(status);
        var issue = status.LastIssue;

        // The restaurant's name and the name this computer has in the panel, both from the server. No other tenant data.
        var title = string.IsNullOrWhiteSpace(status.TenantName) || state == ShellConnectionStates.NotConfigured
            ? _localizer["Shell.Settings.Connection"]
            : status.TenantName.Trim();
        return new ShellConnectionView(state, title, Summary());

        string Summary() => state switch
        {
            ShellConnectionStates.Online when string.IsNullOrWhiteSpace(status.DisplayName) => _localizer["Shell.Settings.Connected"],
            ShellConnectionStates.Online => _localizer.GetString("Shell.Settings.ConnectedAs", status.DisplayName.Trim()),
            ShellConnectionStates.Connecting => _localizer["Shell.Detail.Connecting"],
            ShellConnectionStates.NotConfigured => _localizer["Shell.Detail.NotConfigured"],
            ShellConnectionStates.Stopped => _localizer["Shell.Detail.Stopped"],
            _ => DescribeIssue(issue)
        };
    }

    /// <summary>
    /// A short fingerprint of everything the list shows that can change on its own, so the page reads the list again only
    /// when something happened. It also changes at midnight: "today" is another day then.
    /// </summary>
    private static string DescribeReceiptsVersion(PrintBridgeRuntimeStatus status)
    {
        var text = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"{DateTime.Now:yyyyMMdd}|{status.JobsTodayCount}|{status.FailedTodayCount}|")
            .Append(CultureInfo.InvariantCulture, $"{status.UncertainJobsCount}|{status.LastPrintTimeUtc?.Ticks}");
        foreach (var job in status.RecentJobs.Append(status.LastReceipt).Append(status.ReceiptToCheck).OfType<LocalPrintJobRecord>())
            text.Append(CultureInfo.InvariantCulture, $"|{job.JobId:N}{job.Status}{job.StatusNote}{job.DisplayTimeUtc.Ticks}");

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())), 0, 8);
    }

    private string DescribeDiagnostics(PrintBridgeRuntimeStatus status)
    {
        var contact = status.LastSuccessfulContactUtc is { } utc
            ? PrintBridgeDateTimeFormatter.FormatDashboardUtc(_cultureService.CurrentCulture, utc)
            : _localizer["Common.Dash"];
        var webView2 = string.IsNullOrWhiteSpace(_webView2Version) ? _localizer["Shell.Diagnostics.Unavailable"] : _webView2Version;
        return status.LastIssue is null
            ? _localizer.GetString("Shell.Diagnostics.Summary", contact, webView2)
            : _localizer.GetString("Shell.Diagnostics.SummaryWithError", contact, webView2, DescribeIssue(status.LastIssue));
    }

    // Raw exception text is never shown: it is technical and may echo request details.
    private string DescribeIssue(PrintBridgeRuntimeIssue? issue) =>
        issue is null || issue.Code == PrintBridgeRuntimeIssueCode.Unexpected
            ? _localizer["Shell.Detail.UnexpectedError"]
            : _localizer.GetRuntimeIssueDetail(issue);

    /// <summary>The saved values the engine uses, with the validator's ranges. No other setting is exposed.</summary>
    private ShellOperationalView CreateOperational(PrintBridgeRuntimeStatus status)
    {
        var bridge = _settings?.Bridge ?? new PrintBridgeOptions { DryRun = status.DryRun };
        return new ShellOperationalView(
            bridge.DryRun,
            Seconds(
                bridge.IdlePollIntervalSeconds,
                PrintBridgeSettingsValidator.MinIdlePollIntervalSeconds,
                PrintBridgeSettingsValidator.MaxIdlePollIntervalSeconds),
            Seconds(
                bridge.BusyPollIntervalSeconds,
                PrintBridgeSettingsValidator.MinBusyPollIntervalSeconds,
                PrintBridgeSettingsValidator.MaxBusyPollIntervalSeconds),
            Seconds(
                bridge.ErrorPollIntervalSeconds,
                PrintBridgeSettingsValidator.MinErrorPollIntervalSeconds,
                PrintBridgeSettingsValidator.MaxErrorPollIntervalSeconds));
    }

    private ShellSecondsSetting Seconds(int value, int min, int max) =>
        new(value, min, max, _localizer.GetString("Shell.Settings.Range", min, max));

    private static string ToPrinterState(PrinterHealthStatus status) => status switch
    {
        PrinterHealthStatus.Ready => "ready",
        PrinterHealthStatus.NotFound => "notFound",
        PrinterHealthStatus.DryRun => "dryRun",
        // WAS-216: Windows reports the printer offline, paused or failing; the label says which.
        PrinterHealthStatus.Offline or PrinterHealthStatus.Paused or PrinterHealthStatus.Error => "unavailable",
        _ => "notConfigured"
    };
}
