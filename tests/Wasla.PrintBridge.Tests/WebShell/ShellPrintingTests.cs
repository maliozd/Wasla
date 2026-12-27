using Wasla.PrintBridge.Localization;
using Wasla.PrintBridge.Models;
using Wasla.PrintBridge.Services;
using Wasla.PrintBridge.WebShell;
using static Wasla.PrintBridge.Tests.WebShell.WebShellTestSupport;

namespace Wasla.PrintBridge.Tests.WebShell;

/// <summary>What the printer on the Receipts screen says in each state of the engine, and the one step it offers.</summary>
public sealed class ShellPrintingTests
{
    private static readonly PrintBridgeRuntimeIssue Unreachable = new(PrintBridgeRuntimeIssueCode.ServerUnreachable);

    private readonly PrintBridgeLocalizer _localizer = new(Culture());

    private ShellUpdateView NoUpdate => ShellUpdates.Unavailable(_localizer, ShellUpdateBusyView.Idle);

    /// <summary>Each case also carries what comes later in the order, so the order itself is what is tested.</summary>
    public static TheoryData<string, PrintBridgeRuntimeStatus, bool, bool> States => new()
    {
        { ShellPrintingStates.Service, With(PrintBridgeRuntimeIssueCode.ServiceUnavailable, PrinterHealthStatus.NotFound, running: false), false, true },
        { ShellPrintingStates.Updating, With(PrintBridgeRuntimeIssueCode.ReconnectRequired, PrinterHealthStatus.NotFound, running: false), false, true },
        { ShellPrintingStates.Reconnect, With(PrintBridgeRuntimeIssueCode.ReconnectRequired, PrinterHealthStatus.NotConfigured, running: false), false, false },
        { ShellPrintingStates.Reconnect, With(PrintBridgeRuntimeIssueCode.DuplicateInstallation, PrinterHealthStatus.NotConfigured, running: false), false, false },
        { ShellPrintingStates.Disabled, With(PrintBridgeRuntimeIssueCode.DisabledByAdmin, PrinterHealthStatus.NotFound, running: false), true, false },
        // The user reset the connection here: that is not a connection somebody took away.
        { ShellPrintingStates.NotConnected, Status(issue: new PrintBridgeRuntimeIssue(PrintBridgeRuntimeIssueCode.ReconnectRequired, "RuntimeIssue.ManualReset.Detail"), isRunning: false), false, false },
        { ShellPrintingStates.NotConnected, Status(printerHealth: PrinterHealthStatus.NotConfigured), false, false },
        { ShellPrintingStates.NotConnected, Status(BridgeServerConnectionStatus.NotConfigured, isRunning: false, printerHealth: PrinterHealthStatus.NotConfigured), true, false },
        { ShellPrintingStates.PrinterNotChosen, Status(BridgeServerConnectionStatus.Error, Unreachable, isRunning: false, printerHealth: PrinterHealthStatus.NotConfigured), true, false },
        { ShellPrintingStates.PrinterNotChosen, Status(isRunning: false, dryRun: true, printerName: string.Empty, printerHealth: PrinterHealthStatus.DryRun), true, false },
        { ShellPrintingStates.PrinterNotFound, Status(BridgeServerConnectionStatus.Error, Unreachable, isRunning: false, printerHealth: PrinterHealthStatus.NotFound), true, false },
        { ShellPrintingStates.Stopped, Status(BridgeServerConnectionStatus.Error, Unreachable, isRunning: false, dryRun: true, printerHealth: PrinterHealthStatus.Offline), true, false },
        { ShellPrintingStates.Unreachable, Status(BridgeServerConnectionStatus.Error, Unreachable, dryRun: true, printerHealth: PrinterHealthStatus.Offline), true, false },
        { ShellPrintingStates.Problem, Status(BridgeServerConnectionStatus.Error, PrintBridgeRuntimeIssue.FromRaw("boom"), dryRun: true), true, false },
        { ShellPrintingStates.TestMode, Status(dryRun: true, printerHealth: PrinterHealthStatus.Offline), true, false },
        { ShellPrintingStates.PrinterUnavailable, Status(BridgeServerConnectionStatus.Disconnected, printerHealth: PrinterHealthStatus.Offline), true, false },
        { ShellPrintingStates.PrinterUnavailable, Status(printerHealth: PrinterHealthStatus.Paused), true, false },
        { ShellPrintingStates.PrinterUnavailable, Status(printerHealth: PrinterHealthStatus.Error), true, false },
        { ShellPrintingStates.Connecting, Status(BridgeServerConnectionStatus.Disconnected), true, false },
        { ShellPrintingStates.On, Status(), true, false }
    };

    [Theory]
    [MemberData(nameof(States))]
    public void TheMostImportantState_Wins(string expected, PrintBridgeRuntimeStatus status, bool hasSavedToken, bool updating) =>
        Assert.Equal(expected, ShellPrinting.Resolve(status, hasSavedToken, updating));

    [Theory]
    [InlineData(ShellPrintingStates.On, ShellPrintingTones.Ok)]
    [InlineData(ShellPrintingStates.Connecting, ShellPrintingTones.Quiet)]
    [InlineData(ShellPrintingStates.Stopped, ShellPrintingTones.Paused)]
    [InlineData(ShellPrintingStates.Updating, ShellPrintingTones.Paused)]
    [InlineData(ShellPrintingStates.PrinterUnavailable, ShellPrintingTones.Attention)]
    [InlineData(ShellPrintingStates.TestMode, ShellPrintingTones.Attention)]
    [InlineData(ShellPrintingStates.NotConnected, ShellPrintingTones.Attention)]
    public void OnlyWhatWaitsForTheUser_AsksForAttention(string state, string tone) =>
        Assert.Equal(tone, ShellPrinting.ToneOf(state));

    [Fact]
    public void WhilePrintingWorks_ThereIsNothingToDo()
    {
        var view = View(Status(), hasReceipt: true);

        Assert.Equal((ShellPrintingStates.On, ShellPrintingTones.Ok), (view.State, view.Tone));
        Assert.Equal(_localizer["Shell.Printing.On.Title"], view.Title);
        Assert.Equal($"\u2068POS-58\u2069 · {_localizer["PrinterStatus.Ready"]}", view.Line);
        Assert.Null(view.Message);
        Assert.Null(view.Action);
        Assert.Equal((false, true, true), (view.PaperEdge, view.ShowTest, view.ShowStop));

        Assert.Equal(_localizer["Shell.Printing.On.NoReceipt"], View(Status(), hasReceipt: false).Message);
    }

    [Fact]
    public void AStoppedPrinter_SaysWhetherSomebodyStoppedIt_AndOffersOnlyTheStart()
    {
        var stopped = Status(BridgeServerConnectionStatus.Stopped, isRunning: false);

        var byUser = View(stopped, stoppedByUser: true);
        var notStarted = View(stopped, stoppedByUser: false);

        Assert.Equal(_localizer["Shell.Printing.Stopped.Message"], byUser.Message);
        Assert.Equal(_localizer["Shell.Printing.Stopped.NotStarted"], notStarted.Message);
        Assert.Equal(new ShellPrintingAction(ShellPrintingActions.Start, _localizer["Shell.Action.Start"], Primary: true), byUser.Action);
        Assert.Equal((true, false), (byUser.ShowTest, byUser.ShowStop));
    }

    [Theory]
    [InlineData(PrinterHealthStatus.Offline, "Shell.Printing.PrinterOffline")]
    [InlineData(PrinterHealthStatus.Paused, "Shell.Printing.PrinterPaused")]
    [InlineData(PrinterHealthStatus.Error, "Shell.Printing.PrinterError")]
    public void APrinterWindowsReportsUnavailable_NamesTheReason_AndHoldsAnEmptyPaper(PrinterHealthStatus health, string key)
    {
        var view = View(Status(printerHealth: health));

        Assert.Equal((_localizer[key + ".Title"], _localizer[key + ".Message"]), (view.Title, view.Message));
        Assert.Equal("\u2068POS-58\u2069", view.Line);
        Assert.True(view.PaperEdge);
        // Another printer is only a way out, not the expected next step.
        Assert.Equal((ShellPrintingActions.ChoosePrinter, false), (view.Action!.Id, view.Action.Primary));
        Assert.True(view.ShowStop);
    }

    [Fact]
    public void APrinterTheServiceCannotSee_SaysWhy()
    {
        var notFound = Status(printerHealth: PrinterHealthStatus.NotFound);

        Assert.Equal(_localizer["Shell.Printing.PrinterNotFound.Message"], View(notFound).Message);
        Assert.Equal(_localizer["Shell.Printer.UserOnly"], View(notFound, userOnlyPrinter: true).Message);
    }

    [Theory]
    [InlineData(PrintBridgeRuntimeIssueCode.ServiceUnavailable)]
    [InlineData(PrintBridgeRuntimeIssueCode.DisabledByAdmin)]
    [InlineData(PrintBridgeRuntimeIssueCode.DuplicateInstallation)]
    public void AnIssueWithItsOwnExplanation_KeepsIt(PrintBridgeRuntimeIssueCode code)
    {
        var issue = new PrintBridgeRuntimeIssue(code);

        var view = View(Status(BridgeServerConnectionStatus.Error, issue, isRunning: false));

        Assert.Equal((_localizer.GetRuntimeIssueTitle(issue), _localizer.GetRuntimeIssueDetail(issue)), (view.Title, view.Message));
        Assert.Equal((false, false), (view.ShowTest, view.ShowStop));
    }

    [Theory]
    [InlineData(ShellUpdateStages.Ready, true)]
    [InlineData(ShellUpdateStages.Opening, true)]
    [InlineData(ShellUpdateStages.SetupOpen, true)]
    [InlineData(ShellUpdateStages.Installing, true)]
    [InlineData(ShellUpdateStages.Downloading, false)]
    [InlineData(ShellUpdateStages.Available, false)]
    [InlineData(ShellUpdateStages.Failed, false)]
    public void AnUpdate_PausesPrintingOnlyWhileItIsInstalled(string stage, bool pauses)
    {
        var update = NoUpdate with { Stage = stage, TargetVersion = "1.1.0", Detail = "the update's own text" };

        var view = View(Status(), hasReceipt: true, update: update);

        Assert.Equal(pauses ? ShellPrintingStates.Updating : ShellPrintingStates.On, view.State);
        if (!pauses)
            return;
        // An update that is only prepared waits for somebody, so its own text explains it.
        Assert.Equal(stage == ShellUpdateStages.Ready ? update.Detail : _localizer.GetString("Shell.Printing.Updating.Message", "1.1.0"), view.Message);
        Assert.Equal(ShellPrintingActions.ShowUpdate, view.Action!.Id);
        Assert.False(view.ShowStop);
    }

    [Fact]
    public void EveryStateHasItsTexts_InEveryLanguage_AndAtMostOnePrimaryStep()
    {
        foreach (var culture in new[] { SupportedCultures.Turkish, SupportedCultures.English, SupportedCultures.Arabic, SupportedCultures.Russian })
        {
            var printing = new ShellPrinting(new PrintBridgeLocalizer(Culture(culture)));
            var reached = new List<string>();
            foreach (var row in States)
            {
                var (state, status, token, updating) = row.Data;
                var update = NoUpdate with { Stage = updating ? ShellUpdateStages.Installing : ShellUpdateStages.Idle, TargetVersion = "1.1.0" };
                var view = printing.Create(status, token, update, hasReceipt: false, stoppedByUser: false, userOnlyPrinter: false);

                Assert.Equal(state, view.State);
                foreach (var text in new[] { view.Title, view.Message, view.Action?.Label ?? "-" })
                {
                    Assert.False(string.IsNullOrWhiteSpace(text), $"{culture} {state}");
                    Assert.DoesNotMatch(@"^(Shell|RuntimeIssue|Connection)\.|\{0\}", text!);
                }

                reached.Add(state);
            }

            Assert.Equal(ShellPrintingStates.All.Order(StringComparer.Ordinal), reached.Distinct().Order(StringComparer.Ordinal));
        }
    }

    private static PrintBridgeRuntimeStatus With(PrintBridgeRuntimeIssueCode code, PrinterHealthStatus health, bool running) =>
        Status(BridgeServerConnectionStatus.Error, new PrintBridgeRuntimeIssue(code), isRunning: running, printerHealth: health);

    private ShellPrintingView View(
        PrintBridgeRuntimeStatus status,
        bool hasReceipt = false,
        bool stoppedByUser = false,
        bool userOnlyPrinter = false,
        ShellUpdateView? update = null) =>
        new ShellPrinting(_localizer).Create(status, hasSavedToken: true, update ?? NoUpdate, hasReceipt, stoppedByUser, userOnlyPrinter);
}
