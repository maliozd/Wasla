using Wasla.PrintBridge.Localization;
using Wasla.PrintBridge.Models;
using Wasla.PrintBridge.Services;

namespace Wasla.PrintBridge.WebShell;

/// <summary>
/// The printer on the Receipts screen: whether receipts are being printed now, and if not, why and what the user can do.
/// The host decides all of it; the page only draws it.
/// </summary>
/// <param name="State">One of <see cref="ShellPrintingStates"/>.</param>
/// <param name="Tone">One of <see cref="ShellPrintingTones"/>.</param>
/// <param name="Title">What is happening, in a few words.</param>
/// <param name="Line">The saved printer, with what Windows says about it where that matters; null when none is saved.</param>
/// <param name="Message">What it means and what to do, or null when the latest receipt is shown instead.</param>
/// <param name="Action">The one step offered under the message, or null.</param>
/// <param name="PaperEdge">The paper sticks out empty: the printer itself holds the receipts up.</param>
/// <param name="ShowTest">Whether the test receipt button belongs to this state.</param>
/// <param name="ShowStop">Whether the stop button belongs to this state.</param>
public sealed record ShellPrintingView(
    string State,
    string Tone,
    string Title,
    string? Line,
    string? Message,
    ShellPrintingAction? Action,
    bool PaperEdge,
    bool ShowTest,
    bool ShowStop);

/// <param name="Id">One of <see cref="ShellPrintingActions"/>.</param>
/// <param name="Primary">Nothing prints until the user takes this step.</param>
public sealed record ShellPrintingAction(string Id, string Label, bool Primary);

public static class ShellPrintingStates
{
    public const string On = "on";
    public const string Connecting = "connecting";
    public const string Stopped = "stopped";
    public const string TestMode = "testMode";

    /// <summary>Wasla cannot be reached or does not answer as it should; the engine keeps trying.</summary>
    public const string Unreachable = "unreachable";

    /// <summary>Another problem the engine reports; it keeps trying.</summary>
    public const string Problem = "problem";

    /// <summary>No connection is saved on this computer.</summary>
    public const string NotConnected = "notConnected";

    /// <summary>The saved connection is no longer valid.</summary>
    public const string Reconnect = "reconnect";

    /// <summary>The device is switched off in the Wasla panel.</summary>
    public const string Disabled = "disabled";

    public const string PrinterNotChosen = "printerNotChosen";
    public const string PrinterNotFound = "printerNotFound";

    /// <summary>Windows reports the printer offline, paused or failing (WAS-216).</summary>
    public const string PrinterUnavailable = "printerUnavailable";

    /// <summary>Printing is paused while a new version is installed (WAS-63).</summary>
    public const string Updating = "updating";

    /// <summary>The service cannot be used at all (WAS-61).</summary>
    public const string Service = "service";

    public static readonly IReadOnlyList<string> All =
    [
        On, Connecting, Stopped, TestMode, Unreachable, Problem, NotConnected, Reconnect, Disabled, PrinterNotChosen,
        PrinterNotFound, PrinterUnavailable, Updating, Service
    ];
}

public static class ShellPrintingTones
{
    public const string Ok = "ok";

    /// <summary>Something is expected from the user.</summary>
    public const string Attention = "attention";

    /// <summary>Printing rests on purpose.</summary>
    public const string Paused = "paused";

    /// <summary>Nothing to report yet.</summary>
    public const string Quiet = "quiet";

    public static readonly IReadOnlyList<string> All = [Ok, Attention, Paused, Quiet];
}

/// <summary>The steps the printer may offer. Each one maps to a command of the message contract or to the Settings section.</summary>
public static class ShellPrintingActions
{
    public const string Start = "start";
    public const string Connect = "connect";
    public const string Reconnect = "reconnect";
    public const string ChoosePrinter = "choosePrinter";
    public const string Retry = "retry";
    public const string TestModeOff = "testModeOff";
    public const string ShowUpdate = "showUpdate";

    public static readonly IReadOnlyList<string> All = [Start, Connect, Reconnect, ChoosePrinter, Retry, TestModeOff, ShowUpdate];
}

/// <summary>Turns the engine's status into a <see cref="ShellPrintingView"/>. The tray shows the same title.</summary>
public sealed class ShellPrinting(PrintBridgeLocalizer localizer)
{
    /// <summary>Every resource key the printer may show, besides those of the runtime issues.</summary>
    public static readonly IReadOnlyList<string> ResourceKeys =
    [
        "Shell.Printing.On.Title",
        "Shell.Printing.On.NoReceipt",
        "Shell.Printing.Connecting.Title",
        "Shell.Printing.Connecting.Message",
        "Shell.Printing.Stopped.Title",
        "Shell.Printing.Stopped.Message",
        "Shell.Printing.Stopped.NotStarted",
        "Shell.Printing.TestMode.Title",
        "Shell.Printing.TestMode.Message",
        "Shell.Printing.Unreachable.Title",
        "Shell.Printing.Unreachable.Message",
        "Shell.Printing.Problem.Title",
        "Shell.Printing.NotConnected.Title",
        "Shell.Printing.NotConnected.Message",
        "Shell.Printing.Reconnect.Title",
        "Shell.Printing.Reconnect.Message",
        "Shell.Printing.PrinterNotChosen.Title",
        "Shell.Printing.PrinterNotChosen.Message",
        "Shell.Printing.PrinterNotFound.Title",
        "Shell.Printing.PrinterNotFound.Message",
        "Shell.Printing.PrinterOffline.Title",
        "Shell.Printing.PrinterOffline.Message",
        "Shell.Printing.PrinterPaused.Title",
        "Shell.Printing.PrinterPaused.Message",
        "Shell.Printing.PrinterError.Title",
        "Shell.Printing.PrinterError.Message",
        "Shell.Printing.Updating.Title",
        "Shell.Printing.Updating.Message",
        "Shell.Printer.UserOnly",
        "Shell.Action.Start",
        "Shell.Action.Connect",
        "Shell.Action.Reconnect",
        "Shell.Action.ConfigurePrinter",
        "Shell.Action.ChooseOtherPrinter",
        "Shell.Action.Retry",
        "Shell.Action.TestModeOff",
        "Shell.Action.ShowUpdate"
    ];

    private static readonly IReadOnlyList<string> UpdatePauses =
    [
        ShellUpdateStages.Ready, ShellUpdateStages.Opening, ShellUpdateStages.SetupOpen, ShellUpdateStages.Installing
    ];

    /// <summary>
    /// What matters most right now. What stops every receipt comes before what holds one up, and what the user has to do
    /// comes before what resolves itself.
    /// </summary>
    /// <param name="updating">Printing is paused for an update (see <see cref="IsPausedForUpdate"/>).</param>
    public static string Resolve(PrintBridgeRuntimeStatus status, bool hasSavedToken, bool updating)
    {
        var issue = status.LastIssue;
        if (issue is { IsServiceIssue: true })
            return ShellPrintingStates.Service;
        if (updating)
            return ShellPrintingStates.Updating;

        switch (issue?.Code)
        {
            // Resetting the connection here is not a connection somebody took away.
            case PrintBridgeRuntimeIssueCode.ReconnectRequired when issue.ResourceKey != "RuntimeIssue.ManualReset.Detail":
            case PrintBridgeRuntimeIssueCode.DuplicateInstallation:
                return ShellPrintingStates.Reconnect;
            case PrintBridgeRuntimeIssueCode.DisabledByAdmin:
                return ShellPrintingStates.Disabled;
        }

        if (!hasSavedToken || status.ServerConnectionStatus == BridgeServerConnectionStatus.NotConfigured)
            return ShellPrintingStates.NotConnected;
        // In test mode the health says only that, so a printer nobody chose shows by its missing name.
        if (IsPrinterNotChosen(status))
            return ShellPrintingStates.PrinterNotChosen;
        if (status.PrinterHealthStatus == PrinterHealthStatus.NotFound)
            return ShellPrintingStates.PrinterNotFound;
        if (!status.IsRunning)
            return ShellPrintingStates.Stopped;

        if (issue is not null)
            return issue.Code is PrintBridgeRuntimeIssueCode.Localized or PrintBridgeRuntimeIssueCode.Unexpected
                ? ShellPrintingStates.Problem
                : ShellPrintingStates.Unreachable;
        if (status.DryRun)
            return ShellPrintingStates.TestMode;
        if (status.PrinterHealthStatus is PrinterHealthStatus.Offline or PrinterHealthStatus.Paused or PrinterHealthStatus.Error)
            return ShellPrintingStates.PrinterUnavailable;

        return status.ServerConnectionStatus == BridgeServerConnectionStatus.Connected
            ? ShellPrintingStates.On
            : ShellPrintingStates.Connecting;
    }

    /// <summary>Whether no printer is saved. The engine does not start without one, in test mode either.</summary>
    public static bool IsPrinterNotChosen(PrintBridgeRuntimeStatus status) =>
        status.PrinterHealthStatus == PrinterHealthStatus.NotConfigured || string.IsNullOrWhiteSpace(status.PrinterName);

    /// <summary>Whether printing is paused at this stage of an update.</summary>
    public static bool IsPausedForUpdate(ShellUpdateView update) => UpdatePauses.Contains(update.Stage);

    /// <summary>The few words the printer and the tray both show.</summary>
    public string Title(PrintBridgeRuntimeStatus status, string state) => state switch
    {
        ShellPrintingStates.Service or ShellPrintingStates.Disabled => localizer.GetRuntimeIssueTitle(status.LastIssue!),
        ShellPrintingStates.Reconnect when status.LastIssue!.Code == PrintBridgeRuntimeIssueCode.DuplicateInstallation
            => localizer.GetRuntimeIssueTitle(status.LastIssue),
        ShellPrintingStates.PrinterUnavailable => localizer[UnavailableKey(status) + ".Title"],
        _ => localizer[Key(state) + ".Title"]
    };

    /// <param name="hasReceipt">There is a receipt to show on the paper.</param>
    /// <param name="stoppedByUser">The user stopped printing (WAS-61), so a restart does not start it again.</param>
    /// <param name="userOnlyPrinter">The saved printer exists only for this Windows user, so the service cannot use it.</param>
    public ShellPrintingView Create(
        PrintBridgeRuntimeStatus status,
        bool hasSavedToken,
        ShellUpdateView update,
        bool hasReceipt,
        bool stoppedByUser,
        bool userOnlyPrinter)
    {
        var state = Resolve(status, hasSavedToken, IsPausedForUpdate(update));
        // First strong isolate and its end: a name like "HP (USB)" keeps its own reading direction in an Arabic line.
        var printer = string.IsNullOrWhiteSpace(status.PrinterName) ? null : $"\u2068{status.PrinterName.Trim()}\u2069";
        var withHealth = state is ShellPrintingStates.On or ShellPrintingStates.Unreachable or ShellPrintingStates.Problem;

        return new ShellPrintingView(
            State: state,
            Tone: ToneOf(state),
            Title: Title(status, state),
            Line: printer is not null && withHealth
                ? $"{printer} · {localizer.GetPrinterHealthStatus(status.PrinterHealthStatus)}"
                : printer,
            Message: Message(status, state, update, hasReceipt, stoppedByUser, userOnlyPrinter),
            Action: Action(status, state),
            PaperEdge: state == ShellPrintingStates.PrinterUnavailable,
            ShowTest: state is ShellPrintingStates.On or ShellPrintingStates.Connecting or ShellPrintingStates.Stopped
                or ShellPrintingStates.TestMode or ShellPrintingStates.Unreachable or ShellPrintingStates.Problem
                or ShellPrintingStates.PrinterUnavailable,
            ShowStop: status.IsRunning && state is ShellPrintingStates.On or ShellPrintingStates.Connecting
                or ShellPrintingStates.TestMode or ShellPrintingStates.Unreachable or ShellPrintingStates.Problem
                or ShellPrintingStates.PrinterUnavailable);
    }

    /// <summary>Whether this state is fine, rests on purpose or waits for the user.</summary>
    public static string ToneOf(string state) => state switch
    {
        ShellPrintingStates.On => ShellPrintingTones.Ok,
        ShellPrintingStates.Connecting => ShellPrintingTones.Quiet,
        ShellPrintingStates.Stopped or ShellPrintingStates.Updating => ShellPrintingTones.Paused,
        _ => ShellPrintingTones.Attention
    };

    private string? Message(
        PrintBridgeRuntimeStatus status,
        string state,
        ShellUpdateView update,
        bool hasReceipt,
        bool stoppedByUser,
        bool userOnlyPrinter)
    {
        var issue = status.LastIssue;
        return state switch
        {
            ShellPrintingStates.On => hasReceipt ? null : localizer["Shell.Printing.On.NoReceipt"],
            ShellPrintingStates.Service or ShellPrintingStates.Disabled => localizer.GetRuntimeIssueDetail(issue!),
            ShellPrintingStates.Reconnect when issue!.Code == PrintBridgeRuntimeIssueCode.DuplicateInstallation
                => localizer.GetRuntimeIssueDetail(issue),
            ShellPrintingStates.Unreachable when issue!.Code != PrintBridgeRuntimeIssueCode.ServerUnreachable
                => localizer.GetRuntimeIssueDetail(issue),
            // Raw exception text is never shown: it is technical and may echo request details.
            ShellPrintingStates.Problem => issue!.Code == PrintBridgeRuntimeIssueCode.Unexpected
                ? localizer["Shell.Detail.UnexpectedError"]
                : localizer.GetRuntimeIssueDetail(issue),
            ShellPrintingStates.Stopped => localizer[stoppedByUser ? "Shell.Printing.Stopped.Message" : "Shell.Printing.Stopped.NotStarted"],
            ShellPrintingStates.PrinterNotFound when userOnlyPrinter => localizer["Shell.Printer.UserOnly"],
            ShellPrintingStates.PrinterUnavailable => localizer[UnavailableKey(status) + ".Message"],
            // Another app may have prepared the update: it waits until somebody runs or cancels it.
            ShellPrintingStates.Updating => update.Stage == ShellUpdateStages.Ready
                ? update.Detail
                : localizer.GetString("Shell.Printing.Updating.Message", update.TargetVersion ?? string.Empty),
            _ => localizer[Key(state) + ".Message"]
        };
    }

    private ShellPrintingAction? Action(PrintBridgeRuntimeStatus status, string state) => state switch
    {
        ShellPrintingStates.Stopped => Create(ShellPrintingActions.Start, "Shell.Action.Start", primary: true),
        ShellPrintingStates.NotConnected => Create(ShellPrintingActions.Connect, "Shell.Action.Connect", primary: true),
        ShellPrintingStates.Reconnect => Create(ShellPrintingActions.Reconnect, "Shell.Action.Reconnect", primary: true),
        ShellPrintingStates.PrinterNotChosen => Create(ShellPrintingActions.ChoosePrinter, "Shell.Action.ConfigurePrinter", primary: true),
        ShellPrintingStates.PrinterNotFound or ShellPrintingStates.PrinterUnavailable
            => Create(ShellPrintingActions.ChoosePrinter, "Shell.Action.ChooseOtherPrinter", primary: false),
        ShellPrintingStates.Unreachable or ShellPrintingStates.Problem or ShellPrintingStates.Disabled
            => Create(ShellPrintingActions.Retry, "Shell.Action.Retry", primary: false),
        ShellPrintingStates.TestMode => Create(ShellPrintingActions.TestModeOff, "Shell.Action.TestModeOff", primary: false),
        ShellPrintingStates.Updating => Create(ShellPrintingActions.ShowUpdate, "Shell.Action.ShowUpdate", primary: false),
        _ => null
    };

    private ShellPrintingAction Create(string id, string labelKey, bool primary) => new(id, localizer[labelKey], primary);

    private static string UnavailableKey(PrintBridgeRuntimeStatus status) => status.PrinterHealthStatus switch
    {
        PrinterHealthStatus.Paused => "Shell.Printing.PrinterPaused",
        PrinterHealthStatus.Error => "Shell.Printing.PrinterError",
        _ => "Shell.Printing.PrinterOffline"
    };

    private static string Key(string state) => "Shell.Printing." + char.ToUpperInvariant(state[0]) + state[1..];
}
