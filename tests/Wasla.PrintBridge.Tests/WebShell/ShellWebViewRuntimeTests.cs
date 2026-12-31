using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Web.WebView2.Core;
using Wasla.PrintBridge.Configuration;
using Wasla.PrintBridge.Localization;
using Wasla.PrintBridge.Models;
using Wasla.PrintBridge.Services;
using Wasla.PrintBridge.Updates;
using Wasla.PrintBridge.WebShell;
using static Wasla.PrintBridge.Tests.WebShell.WebShellTestSupport;

namespace Wasla.PrintBridge.Tests.WebShell;

/// <summary>
/// Runs the real <see cref="PrintBridgeShellForm"/> with the installed WebView2 Runtime against a fake
/// engine. The window is placed off-screen and uses a WebView2 profile inside a temporary data root.
/// Skipped when no usable runtime is installed (WAS-55 owns runtime delivery).
/// </summary>
[Collection(PrintBridgeDataRootCollection.Name)]
[Trait("Category", "WebView2Runtime")]
public sealed class ShellWebViewRuntimeTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(45);

    // Anything the window still saves while closing lands here; the data root waits for the UI thread.
    private readonly IsolatedDataRoot _dataRoot = new("wasla-pb-webview-tests");
    private readonly CultureScope _cultureScope = new();

    public void Dispose()
    {
        _dataRoot.Dispose();
        _cultureScope.Dispose();
    }

    [Fact]
    public Task AppliesTheBuildSecurityProfileToTheRealWebView() =>
        RunShellAsync(async (_, core, _) =>
        {
            var expected = ShellSecurityProfile.ForCurrentBuild;
            var settings = core.Settings;

            Assert.Equal(expected.AreDevToolsEnabled, settings.AreDevToolsEnabled);
            Assert.Equal(expected.AreBrowserAcceleratorKeysEnabled, settings.AreBrowserAcceleratorKeysEnabled);
            Assert.False(settings.AreDefaultContextMenusEnabled);
            Assert.False(settings.AreHostObjectsAllowed);
            Assert.False(settings.IsPasswordAutosaveEnabled);
            Assert.False(settings.IsGeneralAutofillEnabled);
            Assert.False(settings.AreDefaultScriptDialogsEnabled);
            Assert.False(settings.IsStatusBarEnabled);
            Assert.False(settings.IsSwipeNavigationEnabled);
            Assert.True(settings.IsWebMessageEnabled);
#if !DEBUG
            Assert.False(settings.AreDevToolsEnabled);
#endif
            Assert.Equal(ShellNavigationPolicy.StartUri.AbsoluteUri, core.Source);
            Assert.StartsWith(_dataRoot.Path, ShellPaths.UserDataDirectory, StringComparison.OrdinalIgnoreCase);
            await Task.CompletedTask;
        });

    [Fact]
    public Task RendersHostStateAndFollowsEngineChanges() =>
        RunShellAsync(async (form, core, source) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);

            Assert.Equal(localizer["Shell.Printing.On.Title"], await EvalAsync(core, "document.getElementById('printing-title').textContent"));
            Assert.Contains("POS-58", await EvalAsync(core, "document.getElementById('printing-line').textContent"));
            Assert.Equal(localizer["Shell.Printing.On.NoReceipt"], await EvalAsync(core, "document.getElementById('now-message').textContent"));
            Assert.Equal("tr-TR", await EvalAsync(core, "document.documentElement.lang"));

            source.Set(Status(BridgeServerConnectionStatus.Error, new PrintBridgeRuntimeIssue(PrintBridgeRuntimeIssueCode.ServerUnreachable)));
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('printing').dataset.state") == "unreachable");

            Assert.Equal(localizer["Shell.Printing.Unreachable.Title"], await EvalAsync(core, "document.getElementById('printing-title').textContent"));
            Assert.Equal(localizer["Shell.Printing.Unreachable.Message"], await EvalAsync(core, "document.getElementById('now-message').textContent"));
            Assert.Equal(localizer["Shell.Action.Retry"], await EvalAsync(core, "document.getElementById('now-actions').textContent"));
            Assert.Equal("false", await EvalAsync(core, "String(document.documentElement.outerHTML.includes('" + SentinelServerUrl + "'))"));
            Assert.Equal("false", await EvalAsync(core, "String(document.documentElement.outerHTML.includes('" + SentinelToken + "'))"));
        });

    [Fact]
    public Task BlocksPopupsNavigationRemoteRequestsAndPermissions() =>
        RunShellAsync(async (_, core, _) =>
        {
            var popupHandled = new List<bool>();
            core.NewWindowRequested += (_, e) => popupHandled.Add(e.Handled);

            Assert.Equal("null", await EvalAsync(core, "String(window.open('https://example.com/', '_blank'))"));
            Assert.Equal([true], popupHandled);

            Assert.StartsWith("blocked", await EvalAsync(core, "fetch('https://example.com/').then(() => 'loaded', e => 'blocked ' + e.name)"));
            Assert.Equal("blocked", await EvalAsync(core,
                "new Promise(r => { const i = new Image(); i.onload = () => r('loaded'); i.onerror = () => r('blocked'); i.src = 'https://example.com/p.png'; })"));
            Assert.Equal("denied", await EvalAsync(core, "Notification.requestPermission()"));
            Assert.Equal("denied", await EvalAsync(core,
                "new Promise(r => navigator.geolocation.getCurrentPosition(() => r('granted'), () => r('denied')))"));
            // With allowUnsafeEvalBlockedByCSP = false the page CSP governs every form of dynamic code.
            Assert.StartsWith("blocked", await EvalAsync(core, "(() => { try { return String(eval('1+1')); } catch (e) { return 'blocked ' + e.name; } })()"));
            Assert.StartsWith("blocked", await EvalAsync(core, "(() => { try { return String(new Function('return 2')()); } catch (e) { return 'blocked ' + e.name; } })()"));
            Assert.StartsWith("blocked", await EvalAsync(core, "(() => { try { document.body.insertAdjacentHTML('beforeend', '<b>x</b>'); return 'inserted'; } catch (e) { return 'blocked ' + e.name; } })()"));

            await EvalAsync(core, "location.href = 'https://example.com/'; 'navigating'");
            await EvalAsync(core, "new Promise(r => setTimeout(() => r('waited'), 1500))");
            Assert.Equal(ShellNavigationPolicy.StartUri.AbsoluteUri, core.Source);

            await EvalAsync(core, "location.href = 'file:///C:/Windows/win.ini'; 'navigating'");
            await EvalAsync(core, "new Promise(r => setTimeout(() => r('waited'), 1500))");
            Assert.Equal(ShellNavigationPolicy.StartUri.AbsoluteUri, core.Source);
        });

    [Fact]
    public Task AcceptsOnlyContractMessagesFromThePage() =>
        RunShellAsync(async (form, core, _) =>
        {
            var culture = CurrentCultureService!;
            var sentBefore = form.BridgeForTests.SentSnapshotCount;

            // An unknown field, a non-string message, an unknown type and an oversized message change nothing.
            await EvalAsync(core, """
                chrome.webview.postMessage('{"version":9,"type":"language.change","payload":{"culture":"en-US","tab":"settings"}}');
                chrome.webview.postMessage('{"version":9,"type":"host.exec","payload":{"method":"Exit"}}');
                chrome.webview.postMessage({ version: 9, type: 'language.change', payload: { culture: 'en-US' } });
                chrome.webview.postMessage('x'.repeat(5000));
                'sent'
                """);
            await EvalAsync(core, "new Promise(r => setTimeout(() => r('waited'), 500))");
            Assert.Equal(SupportedCultures.Turkish, culture.CurrentCulture.Name);

            await EvalAsync(core, """chrome.webview.postMessage('{"version":9,"type":"language.change","payload":{"culture":"en-US"}}'); 'sent'""");
            await WaitUntilAsync(() => Task.FromResult(culture.CurrentCulture.Name == "en-US"));

            await EvalAsync(core, """chrome.webview.postMessage('{"version":9,"type":"ui.ready","payload":{}}'); 'sent'""");
            await WaitUntilAsync(() => Task.FromResult(form.BridgeForTests.SentSnapshotCount > sentBefore));
            Assert.Equal("0", await EvalAsync(core, "String(localStorage.length + sessionStorage.length + document.cookie.length)"));
        });

    [Fact]
    public Task TabsFollowTheKeyboard_InBothReadingDirections() =>
        RunShellAsync(async (_, core, _) =>
        {
            await EvalAsync(core, "document.getElementById('tab-receipts').focus(); 'focused'");

            await PressAsync(core, "ArrowRight");
            Assert.Equal("""["tab-settings","true",false,true,-1]""", await EvalAsync(core, TabStateScript("settings", "receipts")));

            await PressAsync(core, "Home");
            Assert.Equal("""["tab-receipts","true",false,true,-1]""", await EvalAsync(core, TabStateScript("receipts", "settings")));

            await PressAsync(core, "End");
            Assert.Equal("""["tab-settings","true",false,true,-1]""", await EvalAsync(core, TabStateScript("settings", "receipts")));

            await EvalAsync(core, "const s = document.getElementById('settings-language'); s.value = 'ar-SA'; s.dispatchEvent(new Event('change')); 'changed'");
            await WaitUntilAsync(async () => await EvalAsync(core, "document.documentElement.dir") == "rtl");
            Assert.Equal("ar-SA", await EvalAsync(core, "document.documentElement.lang"));

            // In right-to-left the left arrow moves forward: Settings wraps to Receipts.
            await EvalAsync(core, "document.getElementById('tab-settings').focus(); 'focused'");
            await PressAsync(core, "ArrowLeft");
            Assert.Equal("""["tab-receipts","true",false,true,-1]""", await EvalAsync(core, TabStateScript("receipts", "settings")));
            // The Gregorian year, also in Arabic.
            Assert.Contains("2026", await EvalAsync(core, "document.getElementById('diagnostics-summary').textContent"));
        });

    [Fact]
    public Task TestPrintFromThePage_RunsOnceWhileBusy_AndShowsTheHostResult() =>
        RunShellAsync(async (_, core, source) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            source.TestPrintGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            await EvalAsync(core, "document.getElementById('tool-test').click(); 'clicked'");
            await WaitUntilAsync(() => Task.FromResult(source.TestPrintCalls == 1));
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('tool-test').getAttribute('aria-busy')") == "true");
            Assert.Equal("busy-hint", await EvalAsync(core, "document.getElementById('tool-test').getAttribute('aria-describedby')"));

            await EvalAsync(core, "document.getElementById('tool-test').click(); document.getElementById('printer-test').click(); 'clicked'");
            await EvalAsync(core, "new Promise(r => setTimeout(() => r('waited'), 300))");
            Assert.Equal(1, source.TestPrintCalls);

            source.TestPrintGate.SetResult();
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('toast').hidden") == "false");
            Assert.Equal(localizer["Message.TestPrintSent"], await EvalAsync(core, "document.getElementById('toast-text').textContent"));
            Assert.Equal(localizer["Message.TestPrintSent"], await EvalAsync(core, "document.getElementById('announcer').textContent"));
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('tool-test').getAttribute('aria-busy'))") == "null");
            Assert.Equal(1, source.TestPrintCalls);
        });

    /// <summary>
    /// Settings in the real page: a printer is saved as soon as it is chosen. "Saved" is then seen beside it, the row offers a
    /// test receipt, nothing covers the page, the result is still announced, and keyboard focus stays on the list. A choice
    /// the host could not save is taken back and explained.
    /// </summary>
    [Fact]
    public Task APrinter_IsSavedAsSoonAsItIsChosen_AndTheRowSaysSo() =>
        RunShellAsync(async (_, core, source) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            var saves = CurrentPrinterSettings!;
            await EvalAsync(core, "document.getElementById('tab-settings').click(); 'opened'");
            // Opening Settings reads the Windows printer list again, without a message.
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('printer-select').options.length)") == "3");
            Assert.Equal(PrinterRow("POS-58", localizer["Shell.Printer.SavedOnChoice"], tested: false, listHelp: false), await EvalAsync(core, PrinterRowScript));
            Assert.Equal("true", await EvalAsync(core, "String(document.getElementById('toast').hidden)"));

            await EvalAsync(core, "document.getElementById('printer-select').focus(); 'focused'");
            // Passing over a printer with the arrow keys does not save it; only the one the user stops at is saved.
            await EvalAsync(core, SelectPrinterScript("Microsoft Print to PDF") + ";" + SelectPrinterScript("POS-58") + ";" + SelectPrinterScript("Microsoft Print to PDF"));
            saves.OnSaved = (name, cut) => SavePrinter(source, name, cut);
            await WaitUntilAsync(async () => await EvalAsync(core, PrinterRowScript) == PrinterRow("Microsoft Print to PDF", localizer["Shell.Printer.SavedOnChoice"], tested: true, listHelp: false));
            Assert.Equal(["Microsoft Print to PDF"], saves.Saved);
            Assert.Equal([false], saves.SavedAutoCuts);
            Assert.Equal("true", await EvalAsync(core, SavedMarkBeside("printer-select")));
            Assert.Equal(localizer["Shell.Op.PrinterSaved"], await EvalAsync(core, "document.getElementById('announcer').textContent"));
            Assert.Equal("true", await EvalAsync(core, "String(document.getElementById('toast').hidden)"));
            Assert.Equal("printer-select", await EvalAsync(core, "document.activeElement.id"));

            await EvalAsync(core, "document.getElementById('printer-test').click(); 'printed'");
            await WaitUntilAsync(() => Task.FromResult(source.TestPrintCalls == 1));

            // The host could not save: the saved printer is shown again, with the reason.
            saves.FailWithKey = "Shell.Printer.NotInstalled";
            await EvalAsync(core, SelectPrinterScript("POS-58"));
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('toast-text').textContent") == localizer["Shell.Printer.NotInstalled"]);
            await WaitUntilAsync(async () => await EvalAsync(core, PrinterRowScript) == PrinterRow("Microsoft Print to PDF", localizer["Shell.Printer.SavedOnChoice"], tested: false, listHelp: false));
            Assert.Equal("false", await EvalAsync(core, SavedMarkSeen));
            Assert.Equal(["Microsoft Print to PDF"], saves.Saved);
        });

    [Fact]
    public Task WithoutAPrinter_SettingsHelpToFindOne() =>
        RunShellAsync(async (_, core, source) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            source.Set(WebShellTestSupport.Status(printerName: string.Empty, printerHealth: PrinterHealthStatus.NotConfigured));
            await EvalAsync(core, "document.getElementById('tab-settings').click(); 'opened'");
            await WaitUntilAsync(async () => await EvalAsync(core, PrinterRowScript) == PrinterRow(string.Empty, localizer["Shell.Printer.SavedOnChoice"], tested: false, listHelp: true));

            // Without a printer there is nothing to cut on: the switch says so and does not move.
            Assert.Equal("true", await EvalAsync(core, "document.getElementById('printer-auto-cut').getAttribute('aria-disabled')"));
            await EvalAsync(core, "document.getElementById('printer-auto-cut').click(); 'clicked'");
            Assert.Equal("false", await EvalAsync(core, "String(document.getElementById('printer-auto-cut').checked)"));
            Assert.Empty(CurrentPrinterSettings!.Saved);

            // A saved printer Windows no longer lists stays the chosen one, with the reason.
            source.Set(WebShellTestSupport.Status(printerName: "Gone", printerHealth: PrinterHealthStatus.NotFound));
            await WaitUntilAsync(async () => await EvalAsync(core, PrinterRowScript) == PrinterRow("Gone", localizer["Shell.Printer.SavedNotInstalled"], tested: false, listHelp: true));
        });

    /// <summary>
    /// How receipts go to the printer (WAS-332): the list shows the saved printer's form, plain text while none is saved, and
    /// a choice is saved at once with that printer. A printer just chosen sends none, so the host asks its driver.
    /// </summary>
    [Fact]
    public Task TheReceiptsForm_IsSavedAsSoonAsItIsChosen_WithItsPrinter() =>
        RunShellAsync(async (_, core, source) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            var saves = CurrentPrinterSettings!;
            saves.OnSaved = (name, cut) => SavePrinter(source, name, cut, saves.SavedReceiptForms[^1] ?? "80mm");
            const string State = "JSON.stringify([document.getElementById('printer-select').value, document.getElementById('printer-receipt-form').value, document.getElementById('printer-receipt-form').selectedOptions[0]?.textContent ?? ''])";
            string Row(string printer, string form, string key) => JsonSerializer.Serialize(new[] { printer, form, localizer[key] }, PlainJson);
            await EvalAsync(core, "document.getElementById('tab-settings').click(); 'opened'");
            await WaitUntilAsync(async () => await EvalAsync(core, State) == Row("POS-58", "text", "Shell.Printer.ReceiptForm.Text"));

            await EvalAsync(core, "(() => { const s = document.getElementById('printer-receipt-form'); s.value = '58mm'; s.dispatchEvent(new Event('change', { bubbles: true })); return 'chosen'; })()");
            await WaitUntilAsync(() => Task.FromResult(saves.Saved.Count == 1));
            Assert.Equal((("POS-58", false), "58mm"), ((saves.Saved[0], saves.SavedAutoCuts[0]), saves.SavedReceiptForms[0]));
            await WaitUntilAsync(async () => await EvalAsync(core, State) == Row("POS-58", "58mm", "Shell.Printer.ReceiptForm.Narrow"));
            // The three choices of the group share one save: "saved" is seen beside the one that was changed.
            await WaitUntilAsync(async () => await EvalAsync(core, SavedMarkBeside("printer-receipt-form")) == "true");

            await EvalAsync(core, SelectPrinterScript("Microsoft Print to PDF"));
            await WaitUntilAsync(() => Task.FromResult(saves.Saved.Count == 2));
            Assert.Null(saves.SavedReceiptForms[1]);
            await WaitUntilAsync(async () => await EvalAsync(core, State) == Row("Microsoft Print to PDF", "80mm", "Shell.Printer.ReceiptForm.Wide"));

            // The switch beside it changes only the cut.
            await EvalAsync(core, "document.getElementById('printer-auto-cut').click(); 'on'");
            await WaitUntilAsync(() => Task.FromResult(saves.Saved.Count == 3));
            Assert.Equal((true, (string?)null), (saves.SavedAutoCuts[2], saves.SavedReceiptForms[2]));
            await WaitUntilAsync(async () => await EvalAsync(core, SavedMarkBeside("printer-auto-cut")) == "true");

            // Not saved: it is not said beside the choice that was taken back, nor left standing.
            saves.FailWithKey = "Shell.Printer.NotInstalled";
            await EvalAsync(core, "(() => { const s = document.getElementById('printer-receipt-form'); s.value = '58mm'; s.dispatchEvent(new Event('change', { bubbles: true })); return 'chosen'; })()");
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('toast-text').textContent") == localizer["Shell.Printer.NotInstalled"]);
            Assert.Equal("false", await EvalAsync(core, SavedMarkSeen));
        });

    /// <summary>
    /// Automatic cutting in the real page belongs to one printer queue. The switch shows the saved printer's own choice and
    /// is saved at once, together with that printer. Another printer starts with it off, and a different printer saved
    /// elsewhere shows its own choice.
    /// </summary>
    [Fact]
    public Task AutoCut_BelongsToThePrinterItWasChosenFor() =>
        RunShellAsync(async (_, core, source) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            var saves = CurrentPrinterSettings!;
            saves.OnSaved = (name, cut) => SavePrinter(source, name, cut);
            await EvalAsync(core, "document.getElementById('tab-settings').click(); 'opened'");
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('printer-select').options.length)") == "3");
            Assert.Equal(AutoCut("POS-58", false, localizer), await EvalAsync(core, AutoCutStateScript));

            await EvalAsync(core, "document.getElementById('printer-auto-cut').click(); 'on'");
            await WaitUntilAsync(() => Task.FromResult(saves.Saved.Count == 1));
            Assert.Equal(["POS-58"], saves.Saved);
            Assert.Equal([true], saves.SavedAutoCuts);
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('announcer').textContent") == localizer["Shell.Op.PrinterSaved"]);
            Assert.Equal(AutoCut("POS-58", true, localizer), await EvalAsync(core, AutoCutStateScript));

            // The other queue starts off, on the page and in what is saved.
            await EvalAsync(core, SelectPrinterScript("Microsoft Print to PDF"));
            Assert.Equal(AutoCut("Microsoft Print to PDF", false, localizer), await EvalAsync(core, AutoCutStateScript));
            await WaitUntilAsync(() => Task.FromResult(saves.Saved.Count == 2));
            Assert.Equal(["POS-58", "Microsoft Print to PDF"], saves.Saved);
            Assert.Equal([true, false], saves.SavedAutoCuts);
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('printer-test').hidden)") == "false");

            // Another window saves POS-58 with cutting on: the page shows that printer's own choice and saves nothing.
            SavePrinter(source, "POS-58", autoCut: true);
            await WaitUntilAsync(async () => await EvalAsync(core, AutoCutStateScript) == AutoCut("POS-58", true, localizer));
            Assert.Equal(2, saves.Saved.Count);

            // Not saved: the switch goes back.
            saves.FailWithKey = "Shell.Printer.NotInstalled";
            await EvalAsync(core, "document.getElementById('printer-auto-cut').click(); 'off'");
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('toast-text').textContent") == localizer["Shell.Printer.NotInstalled"]);
            Assert.Equal(AutoCut("POS-58", true, localizer), await EvalAsync(core, AutoCutStateScript));
        });

    /// <summary>
    /// A choice made while the previous one is still being saved is sent after it, so the last choice is the saved one.
    /// </summary>
    [Fact]
    public Task AChoiceMadeWhileSaving_IsSavedNext() =>
        RunShellAsync(async (_, core, source) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            var saves = CurrentPrinterSettings!;
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            saves.OnSaved = (name, cut) => SavePrinter(source, name, cut);
            saves.Gate = gate;
            await EvalAsync(core, "document.getElementById('tab-settings').click(); 'opened'");
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('printer-select').options.length)") == "3");

            await EvalAsync(core, "document.getElementById('printer-auto-cut').click(); 'on'");
            await WaitUntilAsync(() => Task.FromResult(saves.Calls == 1));
            await EvalAsync(core, "document.getElementById('printer-auto-cut').click(); 'off again'");
            Assert.Equal(AutoCut("POS-58", false, localizer), await EvalAsync(core, AutoCutStateScript));
            saves.Gate = null;
            gate.SetResult();

            await WaitUntilAsync(() => Task.FromResult(saves.Saved.Count == 2));
            Assert.Equal([true, false], saves.SavedAutoCuts);
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('announcer').textContent") == localizer["Shell.Op.PrinterSaved"]);
            Assert.Equal(AutoCut("POS-58", false, localizer), await EvalAsync(core, AutoCutStateScript));
        });

    /// <summary>What a printer save does in the service: the new settings, then the state event that carries them.</summary>
    private static void SavePrinter(FakeStatusSource source, string name, bool autoCut, string? receiptForm = null)
    {
        var (connection, bridge, ui) = CurrentSettings!.Snapshot();
        var saved = bridge.Clone();
        saved.PrinterName = name;
        saved.AutoCutPrinterName = autoCut ? name : string.Empty;
        (saved.ReceiptForm, saved.ReceiptFormPrinterName) = receiptForm is null ? (string.Empty, string.Empty) : (receiptForm, name);
        CurrentSettings.Replace(connection, saved, ui);
        source.Set(WebShellTestSupport.Status(printerName: name));
    }

    private static string AutoCut(string printer, bool on, PrintBridgeLocalizer localizer) =>
        JsonSerializer.Serialize(new object[] { printer, on, localizer[on ? "Shell.Settings.On" : "Shell.Settings.Off"] }, PlainJson);

    private static string PrinterRow(string printer, string help, bool tested, bool listHelp) =>
        JsonSerializer.Serialize(new object[] { printer, help, tested, listHelp, listHelp }, PlainJson);

    private static readonly JsonSerializerOptions PlainJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The selected printer, whether the automatic-cut switch is on, and the word next to it.</summary>
    private const string AutoCutStateScript =
        "JSON.stringify([document.getElementById('printer-select').value, document.getElementById('printer-auto-cut').checked, document.getElementById('printer-auto-cut-state').textContent])";

    /// <summary>The selected printer, the line under it, and whether the test receipt, Refresh and the note about the list are shown.</summary>
    private const string PrinterRowScript =
        "JSON.stringify([document.getElementById('printer-select').value, document.getElementById('printer-help').textContent].concat(['printer-test', 'printers-refresh', 'printer-scope'].map(id => !document.getElementById(id).hidden)))";

    private static string SelectPrinterScript(string name) =>
        $"(() => {{ const s = document.getElementById('printer-select'); s.value = {JsonSerializer.Serialize(name)}; s.dispatchEvent(new Event('change')); return 'selected'; }})()";

    [Fact]
    public Task StopAndStart_GoThroughTheHost_AndKeyboardFocusStaysAtThePrinter() =>
        RunShellAsync(async (_, core, source) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            Assert.Equal(localizer["Shell.Action.Stop"], await EvalAsync(core, "document.getElementById('tool-stop').textContent"));

            // The keyboard opens the printer's menu, moves in it and closes it again without choosing anything.
            const string menu = "JSON.stringify([document.getElementById('tools-menu').hidden, document.getElementById('tools-toggle').getAttribute('aria-expanded'), document.activeElement.id])";
            await EvalAsync(core, "document.getElementById('tools-toggle').focus(); document.getElementById('tools-toggle').click(); 'opened'");
            Assert.Equal("""[false,"true","tool-test"]""", await EvalAsync(core, menu));
            await PressAsync(core, "ArrowDown");
            Assert.Equal("""[false,"true","tool-stop"]""", await EvalAsync(core, menu));
            await PressAsync(core, "Escape");
            Assert.Equal("""[true,"false","tools-toggle"]""", await EvalAsync(core, menu));
            Assert.Equal(0, source.StopCalls);

            await EvalAsync(core, "document.getElementById('tools-toggle').click(); document.getElementById('tool-stop').click(); 'clicked'");
            Assert.Equal("""[true,"false","tools-toggle"]""", await EvalAsync(core, menu));
            await WaitUntilAsync(() => Task.FromResult(source.StopCalls == 1));
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('printing').dataset.state") == "stopped");
            Assert.Equal("true", await EvalAsync(core, "String(document.getElementById('tool-stop').hidden)"));
            // The one step that prints again is the filled button; the focus stays on the menu's button, which is still there.
            Assert.Equal($"""["{localizer["Shell.Action.Start"]}",true,"tools-toggle"]""", await EvalAsync(core,
                "(b => JSON.stringify([b.textContent, b.classList.contains('pb-button--primary'), document.activeElement.id]))(document.querySelector('#now-actions button'))"));

            await EvalAsync(core, "(b => { b.focus(); b.click(); })(document.querySelector('#now-actions button')); 'clicked'");
            await WaitUntilAsync(() => Task.FromResult(source.StartCalls == 1));
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('printing').dataset.state") == "on");
            Assert.Equal("false", await EvalAsync(core, "String(document.getElementById('tool-stop').hidden)"));
            Assert.Equal("printing-title", await EvalAsync(core, "document.activeElement.id"));
            Assert.Equal(1, source.StopCalls);
        });

    [Fact]
    public Task Reprint_NeedsAnExplicitConfirmationInThePage() =>
        RunShellAsync(async (_, core, source) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            var receipt = LongReceipt(LocalPrintJobStatus.Printed, "47 · 10482213907 · 2K7");
            source.History = [receipt];
            source.Set(Status(lastReceipt: receipt));
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('paper-number').textContent") == "47");
            Assert.Equal(localizer["Shell.Receipts.Last"], await EvalAsync(core, "document.getElementById('paper-heading').textContent"));

            await EvalAsync(core, NowClick("reprint"));
            Assert.Equal("confirmReprint", await EvalAsync(core, "document.activeElement.dataset.now"));
            Assert.Equal(localizer["Shell.History.ConfirmReprint"], await EvalAsync(core, "document.getElementById('now-message').textContent"));
            Assert.Equal(0, source.ReprintCalls);

            await EvalAsync(core, NowClick("cancelReprint"));
            Assert.Equal("reprint", await EvalAsync(core, "document.activeElement.dataset.now"));
            Assert.Equal(0, source.ReprintCalls);

            await EvalAsync(core, NowClick("reprint"));
            await EvalAsync(core, NowClick("confirmReprint"));
            await WaitUntilAsync(() => Task.FromResult(source.ReprintCalls == 1));

            Assert.Equal([receipt.JobId], source.ReprintedJobs);
            var html = await EvalAsync(core, "document.documentElement.outerHTML");
            Assert.DoesNotContain(receipt.JobId.ToString("D"), html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(receipt.JobId.ToString("N"), html, StringComparison.OrdinalIgnoreCase);
        });

    /// <summary>The reprinted receipt stays on the paper: after the server's answer and when the new job tops the list.</summary>
    [Fact]
    public Task Reprint_KeepsTheChosenReceiptOnThePaper() =>
        RunShellAsync(async (_, core, source) =>
        {
            source.History = [.. Enumerable.Range(0, 5).Select(i => LongReceipt(LocalPrintJobStatus.Printed, $"{47 - i} · x7kd-{2600 - i}", minutesAgo: i))];
            source.Set(Status(lastReceipt: source.History[0]));
            await WaitUntilAsync(async () => await EvalAsync(core, RowCountScript) == "5");
            await EvalAsync(core, "document.querySelectorAll('#receipts-rows [role=\"option\"]')[4].click(); 'chosen'");
            Assert.Equal("""["43","4",1]""", await EvalAsync(core, SelectedRowScript));

            await EvalAsync(core, NowClick("reprint"));
            await EvalAsync(core, NowClick("confirmReprint"));
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('toast').hidden)") == "false");
            Assert.Equal([source.History[4].JobId], source.ReprintedJobs);
            Assert.Equal("43", await EvalAsync(core, "document.getElementById('paper-number').textContent"));
            Assert.Equal("""["43","4",1]""", await EvalAsync(core, SelectedRowScript));

            source.History = [LongReceipt(LocalPrintJobStatus.Printed, "43 · x7kd-2596"), .. source.History];
            source.Set(Status(lastReceipt: source.History[0]));
            await WaitUntilAsync(async () => await EvalAsync(core, RowCountScript) == "6");
            Assert.Equal("""["43","5",1]""", await EvalAsync(core, SelectedRowScript));
        });

    /// <summary>
    /// The list with the keyboard and the mouse: a row puts its receipt on the paper, the way back returns to the latest
    /// one, and the list reads on by itself when its end comes near.
    /// </summary>
    [Fact]
    public Task TheReceiptList_PutsTheChosenReceiptOnThePaper_AndReadsOnAtItsEnd() =>
        RunShellAsync(async (form, core, source) =>
        {
            // Low enough for the list's end to be far from the visible part, whatever the screen gives a new window.
            await ResizeAsync(form, core, new Size(760, 580));
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            source.History = [.. Enumerable.Range(0, 45).Select(i => LongReceipt(LocalPrintJobStatus.Printed, $"{100 - i} · x7kd-{2600 - i}", minutesAgo: i))];
            source.Set(Status(lastReceipt: source.History[0]));
            await WaitUntilAsync(async () => await EvalAsync(core, RowCountScript) == "20");
            Assert.Equal("""["100","0",1]""", await EvalAsync(core, SelectedRowScript));

            // The arrow keys move along the list and show each receipt; there is one Tab stop, on the shown one.
            await EvalAsync(core, "document.querySelector('#receipts-rows [tabindex=\"0\"]').focus(); 'focused'");
            await PressAsync(core, "ArrowDown");
            Assert.Equal("""["99","1",1]""", await EvalAsync(core, SelectedRowScript));
            Assert.Equal(localizer["Shell.Receipts.Chosen"], await EvalAsync(core, "document.getElementById('paper-heading').textContent"));
            Assert.Equal("option", await EvalAsync(core, "document.activeElement.getAttribute('role')"));
            await PressAsync(core, "Enter");
            Assert.Equal("reprint", await EvalAsync(core, "document.activeElement.dataset.now"));

            // A new receipt comes in: the chosen one stays on the paper.
            source.History = [LongReceipt(LocalPrintJobStatus.Printed, "101 · x7kd-2601"), .. source.History];
            source.Set(Status(lastReceipt: source.History[0]));
            await WaitUntilAsync(async () => await EvalAsync(core, "document.querySelector('#receipts-rows .pb-receipt-number').textContent") == "101");
            Assert.Equal("""["99","2",1]""", await EvalAsync(core, SelectedRowScript));

            await PressAsync(core, "Escape");
            Assert.Equal("""["101","0",1]""", await EvalAsync(core, SelectedRowScript));
            Assert.Equal("option", await EvalAsync(core, "document.activeElement.getAttribute('role')"));

            await PressAsync(core, "End");
            await WaitUntilAsync(async () => await EvalAsync(core, RowCountScript) == "40");
            await PressAsync(core, "End");
            await WaitUntilAsync(async () => await EvalAsync(core, RowCountScript) == "46");

            // The search opens on demand, is sent to the host and is gone again when it is closed.
            await EvalAsync(core, "document.getElementById('receipts-search-toggle').click(); 'opened'");
            Assert.Equal("receipts-search", await EvalAsync(core, "document.activeElement.id"));
            await SetInputAsync(core, "receipts-search", "99");
            await WaitUntilAsync(() => Task.FromResult(source.LastHistoryQuery == (true, "99")));
            await PressAsync(core, "Escape");
            await WaitUntilAsync(() => Task.FromResult(source.LastHistoryQuery == (true, null)));
            Assert.Equal("receipts-search-toggle", await EvalAsync(core, "document.activeElement.id"));
        });

    /// <summary>
    /// The list goes back day by day without a choice of days, so nothing disappears at midnight: each day has its heading
    /// with the number of its receipts, the heading stays in sight while its receipts scroll, and the latest receipt stays
    /// on the paper with the day it is from.
    /// </summary>
    [Fact]
    public Task TheReceiptList_GoesBackDayByDay_AndTheLatestReceiptOutlivesMidnight() =>
        RunShellAsync(async (form, core, source) =>
        {
            await ResizeAsync(form, core, new Size(760, 580));
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            const string headings = "JSON.stringify([...document.querySelectorAll('#receipts-rows .pb-day')].map(d => [...d.children].map(c => c.textContent)))";
            source.History = [.. Enumerable.Range(0, 30).Select(i => LongReceipt(LocalPrintJobStatus.Printed, $"{100 - i} · x7kd-{2600 - i}", minutesAgo: 1440 + (i < 15 ? 0 : 1440)))];
            source.Set(Status(lastReceipt: source.History[0]));
            await WaitUntilAsync(async () => await EvalAsync(core, RowCountScript) == "20");

            // Nothing today yet: yesterday is the first day, with its date and all its receipts counted.
            var days = System.Text.Json.JsonDocument.Parse((await EvalAsync(core, headings))!).RootElement;
            Assert.Equal(2, days.GetArrayLength());
            Assert.Equal(localizer["Shell.History.Yesterday"], days[0][0].GetString());
            Assert.EndsWith(" · " + localizer.GetPlural("Shell.History.Count", 15), days[0][1].GetString(), StringComparison.Ordinal);
            Assert.Equal(localizer.GetPlural("Shell.History.Count", 15), days[1][1].GetString());
            Assert.Equal("100", await EvalAsync(core, "document.getElementById('paper-number').textContent"));
            Assert.Equal(
                $"{localizer["Shell.Receipts.Last"]} · {localizer["Shell.History.Yesterday"]}",
                await EvalAsync(core, "document.getElementById('paper-heading').textContent"));

            // The first receipt of today comes on top, under its own heading.
            source.History = [LongReceipt(LocalPrintJobStatus.Printed, "101 · x7kd-2601"), .. source.History];
            source.Set(Status(lastReceipt: source.History[0]));
            await WaitUntilAsync(async () => await EvalAsync(core, "document.querySelector('#receipts-rows .pb-day-name').textContent") == localizer["Shell.History.Today"]);
            Assert.Equal(localizer["Shell.Receipts.Last"], await EvalAsync(core, "document.getElementById('paper-heading').textContent"));

            Assert.Equal("true true", await EvalAsync(core, """
                (() => {
                  const body = document.getElementById('receipts-body'), days = [...document.querySelectorAll('#receipts-rows .pb-day')];
                  body.scrollTop = 300;
                  const top = body.getBoundingClientRect().top;
                  return [Math.abs(days[1].getBoundingClientRect().top - top) < 1, days[0].getBoundingClientRect().bottom <= top + 1].join(' ');
                })()
                """));
        });

    /// <summary>
    /// The list shows the platforms' logos, with the name as the logo's text, one below the other; a platform without a
    /// logo keeps its name. Neither reaches into the codes beside it.
    /// </summary>
    [Fact]
    public Task TheReceiptList_ShowsThePlatformsLogos_AndTheNameOfAPlatformWithoutOne() =>
        RunShellAsync(async (_, core, source) =>
        {
            source.History = [.. new[] { "TrendyolYemek", "Yemeksepeti", "AnotherPlatform" }.Select((platform, i) =>
            {
                var receipt = LongReceipt(LocalPrintJobStatus.Printed, $"{47 - i} · x7kd-261{i}", minutesAgo: i);
                receipt.Platform = platform;
                return receipt;
            })];
            source.Set(Status(lastReceipt: source.History[0]));
            await WaitUntilAsync(async () => await EvalAsync(core,
                "String([...document.querySelectorAll('#receipts-rows .pb-platform-logo')].filter(logo => logo.complete && logo.naturalWidth > 0).length)") == "2");

            Assert.Equal(
                """[["Trendyol Go",26,true,true],["Yemeksepeti",16,true,true],["AnotherPlatform",0,true,true]]""",
                await EvalAsync(core, """
                    JSON.stringify([...document.querySelectorAll('#receipts-rows .pb-receipt-platform')].map((cell, i, cells) => {
                      const logo = cell.querySelector('img');
                      const column = cell.getBoundingClientRect();
                      const shown = (logo || cell.firstElementChild).getBoundingClientRect();
                      return [
                        logo ? logo.alt : cell.textContent,
                        logo ? Math.round(shown.height) : 0,
                        (!logo || shown.right <= column.right + 0.5)
                          && !cell.contains(document.elementFromPoint(column.right + 3, column.top + column.height / 2)),
                        Math.abs(shown.left - cells[0].getBoundingClientRect().left) < 1
                      ];
                    }))
                    """));
            Assert.Contains("Yemeksepeti", await EvalAsync(core, "document.querySelectorAll('#receipts-rows [role=\"option\"]')[1].getAttribute('aria-label')"));
        });

    /// <summary>WAS-61: the user says whether an unclear receipt printed. A click right after it appeared answers nothing.</summary>
    [Fact]
    public Task AReceiptToCheck_ComesFirst_AndTheUsersAnswerGoesToTheHost() =>
        RunShellAsync(async (_, core, source) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            var latest = LongReceipt(LocalPrintJobStatus.Printed, "47 · 10482213907 · 2K7");
            var unclear = LongReceipt(LocalPrintJobStatus.Uncertain, "45 · 10482209355 · 8F1", minutesAgo: 12);
            source.History = [latest, unclear];
            source.Set(Status(lastReceipt: latest, receiptToCheck: unclear));
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('paper-number').textContent") == "45");

            Assert.Equal(localizer["JobStatus.Uncertain"], await EvalAsync(core, "document.getElementById('paper-heading').textContent"));
            Assert.Equal(localizer["Shell.Receipts.DidItPrint"], await EvalAsync(core, "document.getElementById('paper-status').textContent"));
            Assert.Equal(localizer["Shell.History.NotPrinted"] + localizer["Shell.History.Printed"], await EvalAsync(core, "document.getElementById('now-actions').textContent"));

            await EvalAsync(core, "new Promise(r => setTimeout(() => r('seen'), 700))");
            source.OnResolved = () => source.Set(Status(lastReceipt: latest));
            await EvalAsync(core, NowClick("printed"));
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('paper-number').textContent") == "47");
            Assert.Equal([(unclear.JobId, true)], source.Resolved);
        });

    private static string NowClick(string id) => $"document.querySelector('#now-actions [data-now=\"{id}\"]').click(); 'clicked'";

    private const string RowCountScript = "String(document.querySelectorAll('#receipts-rows [role=\"option\"]').length)";

    /// <summary>The number on the paper, the position of the marked row, and how many rows Tab reaches.</summary>
    private const string SelectedRowScript =
        "(() => { const rows = [...document.querySelectorAll('#receipts-rows [role=\"option\"]')]; " +
        "return JSON.stringify([document.getElementById('paper-number').textContent, String(rows.findIndex(r => r.getAttribute('aria-selected') === 'true')), rows.filter(r => r.tabIndex === 0).length]); })()";

    /// <summary>How many other colours than the background there are beside the logo, in the window as it is drawn.</summary>
    private static async Task<int> ColoursOutsideTheLogoAsync(CoreWebView2 core)
    {
        var box = System.Text.Json.JsonDocument.Parse((await EvalAsync(core, """
            (() => { const r = document.querySelector('.pb-brand-logo').getBoundingClientRect(); return JSON.stringify([r.left / innerWidth, r.top / innerHeight, r.right / innerWidth, r.bottom / innerHeight]); })()
            """))!).RootElement.EnumerateArray().Select(v => v.GetDouble()).ToArray();
        using var stream = new MemoryStream();
        await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
        using var picture = new Bitmap(stream);
        var logo = Rectangle.FromLTRB(
            (int)(box[0] * picture.Width) - 4, (int)(box[1] * picture.Height) - 4, (int)(box[2] * picture.Width) + 4, (int)(box[3] * picture.Height) + 4);
        var background = picture.GetPixel(2, 2);
        var colours = new HashSet<Color>();
        for (var y = 0; y < picture.Height; y++)
        {
            for (var x = 0; x < picture.Width; x++)
            {
                if (!logo.Contains(x, y) && picture.GetPixel(x, y) is var pixel && pixel != background)
                    colours.Add(pixel);
            }
        }

        return colours.Count;
    }

    private static string SampleReceipt(string customer = "Deneme Müşterisi") =>
        string.Join("\n", Enumerable.Range(1, 40).Select(i => i == 1 ? "Musteri: " + customer : $"Satir {i}")) + "\n\n\n";

    private const string PaperScript =
        "JSON.stringify([document.getElementById('paper-number').textContent, document.getElementById('paper-text').hidden ? null : document.getElementById('paper-words').textContent.split('\\n')[0], getComputedStyle(document.getElementById('paper-platform')).display])";

    /// <summary>
    /// WAS-362: the paper carries the receipt as it was printed. A long one scrolls inside the paper, so the buttons under it
    /// stay in the window; a receipt the server does not have is shown as before, and choosing it again asks again.
    /// </summary>
    [Fact]
    public Task ThePaper_ShowsTheReceiptsContent_AndTheButtonsStayInTheWindow() =>
        RunShellAsync(async (_, core, source) =>
        {
            source.History = [.. Enumerable.Range(0, 3).Select(i => LongReceipt(LocalPrintJobStatus.Printed, $"{47 - i} · x7kd-{2600 - i}", minutesAgo: i))];
            source.ReceiptTexts[source.History[0].JobId] = SampleReceipt("Bir");
            source.ReceiptTexts[source.History[1].JobId] = SampleReceipt("Iki");
            // The second one is drawn (WAS-332): a black dot, then white, on 8 by 1000 dots.
            source.ReceiptPictures[source.History[1].JobId] = new(8, 1000, [.. Enumerable.Repeat((byte)0x80, 1000)]);
            source.Set(Status(lastReceipt: source.History[0]));

            await WaitUntilAsync(async () => await EvalAsync(core, PaperScript) == """["47","Musteri: Bir","none"]""");
            Assert.Equal(
                "true true true",
                await EvalAsync(core, """
                    (() => {
                      const text = document.getElementById('paper-text'), main = document.getElementById('main');
                      const button = document.querySelector('#now-actions [data-now="reprint"]').getBoundingClientRect();
                      return [text.scrollHeight > text.clientHeight + 50, main.scrollHeight === main.clientHeight, button.bottom < innerHeight].join(' ');
                    })()
                    """));
            // Trailing empty lines are paper feed, not content.
            Assert.EndsWith("Satir 40", await EvalAsync(core, "document.getElementById('paper-words').textContent"), StringComparison.Ordinal);

            await EvalAsync(core, "document.querySelectorAll('#receipts-rows [role=\"option\"]')[1].click(); 'chosen'");
            await WaitUntilAsync(async () => await EvalAsync(core, PaperScript) == """["46","Musteri: Iki","none"]""");
            // The picture is on the paper in the ink of the text, which only screen readers read now.
            Assert.Equal(
                "true 8x1000 true true 1px",
                await EvalAsync(core, """
                    (() => {
                      const canvas = document.getElementById('paper-picture'), words = document.getElementById('paper-words'), region = document.getElementById('paper-text');
                      const dots = canvas.getContext('2d').getImageData(0, 500, 2, 1).data;
                      const ink = getComputedStyle(region).color.match(/\d+/g).map(Number);
                      return [!canvas.hidden && canvas.getBoundingClientRect().width > 100, canvas.width + 'x' + canvas.height,
                        [0, 1, 2].every(i => dots[i] === ink[i]) && dots[3] === 255 && dots[7] === 0,
                        region.scrollHeight > region.clientHeight, getComputedStyle(words).width].join(' ');
                    })()
                    """));

            await EvalAsync(core, "document.querySelectorAll('#receipts-rows [role=\"option\"]')[2].click(); 'chosen'");
            await WaitUntilAsync(async () => await EvalAsync(core, PaperScript) == """["45",null,"block"]""");

            // Read once: going back asks nothing. The one without content is asked for again when it is chosen again.
            await EvalAsync(core, "document.querySelectorAll('#receipts-rows [role=\"option\"]')[1].click(); 'chosen'");
            Assert.Equal("""["46","Musteri: Iki","none"]""", await EvalAsync(core, PaperScript));
            source.ReceiptTexts[source.History[2].JobId] = SampleReceipt("Uc");
            await EvalAsync(core, "document.querySelectorAll('#receipts-rows [role=\"option\"]')[2].click(); 'chosen'");
            await WaitUntilAsync(async () => await EvalAsync(core, PaperScript) == """["45","Musteri: Uc","none"]""");
            Assert.Equal(
                [source.History[0].JobId, source.History[1].JobId, source.History[2].JobId, source.History[2].JobId],
                source.RequestedReceipts);
        });

    /// <summary>
    /// A drawn receipt with room on the paper does not scroll. The picture's own white margins are cut, and neither they nor
    /// the text kept for screen readers may count as content that does not fit.
    /// </summary>
    [Fact]
    public Task AShortDrawnReceipt_FitsThePaper_WithoutScrolling() =>
        RunShellAsync(async (_, core, source) =>
        {
            source.History = [LongReceipt(LocalPrintJobStatus.Printed, "47 · x7kd-2600")];
            source.ReceiptTexts[source.History[0].JobId] = SampleReceipt("Bir");
            source.ReceiptPictures[source.History[0].JobId] = new(8, 9, [.. Enumerable.Repeat((byte)0x80, 9)]);
            source.Set(Status(lastReceipt: source.History[0]));
            await WaitUntilAsync(async () => await EvalAsync(core, PaperScript) == """["47","Musteri: Bir","none"]""");

            Assert.Equal(
                "true 0 0 24",
                await EvalAsync(core, """
                    (() => {
                      const region = document.getElementById('paper-text'), canvas = document.getElementById('paper-picture');
                      return [!canvas.hidden, region.scrollHeight - region.clientHeight, region.offsetWidth - region.clientWidth,
                        Math.round(canvas.getBoundingClientRect().height - canvas.parentElement.getBoundingClientRect().height)].join(' ');
                    })()
                    """));
        });

    /// <summary>
    /// A new receipt slides out of the printer, and so does the reprint of the receipt the user looks at. Nothing moves when
    /// another receipt than the one on the paper comes in, or while the receipts are not on the screen.
    /// </summary>
    [Fact]
    public Task ANewReceipt_SlidesOutOfThePrinter_OnlyWhenItIsTheOneOnThePaper() =>
        RunShellAsync(async (_, core, source) =>
        {
            // A computer whose Windows animations are off, as a CI runner's may be, would show no movement at all.
            await EmulateAsync(core, "prefers-reduced-motion", "no-preference");
            async Task<string?> ArrivesAsync(string display)
            {
                var before = await EvalAsync(core, "String(window.arrivals)");
                source.History = [LongReceipt(LocalPrintJobStatus.Printed, display), .. source.History];
                source.Set(Status(lastReceipt: source.History[0]));
                // The list is read after the paper was drawn, so the new row means that the paper is up to date.
                var sent = source.History.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                await WaitUntilAsync(async () =>
                    await EvalAsync(core, RowCountScript) == sent || await EvalAsync(core, "String(document.getElementById('panel-receipts').hidden)") == "true");
                return await EvalAsync(core, "String(window.arrivals)") == before ? "false" : "true";
            }

            source.History = [LongReceipt(LocalPrintJobStatus.Printed, "46 · x7kd-2599", minutesAgo: 1), LongReceipt(LocalPrintJobStatus.Printed, "45 · x7kd-2598", minutesAgo: 2)];
            source.Set(Status(lastReceipt: source.History[0]));
            await WaitUntilAsync(async () => await EvalAsync(core, RowCountScript) == "2");
            // The very first receipt has come out of the printer too, and is at rest.
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('paper').hasAttribute('data-arriving'))") == "false");
            // Counted in the page as they happen, so that a slow computer cannot look too late.
            await EvalAsync(core, """
                window.arrivals = 0;
                window.movements = 0;
                new MutationObserver(records => { window.arrivals += records.filter(r => r.oldValue === null).length; })
                  .observe(document.getElementById('paper'), { attributes: true, attributeFilter: ['data-arriving'], attributeOldValue: true });
                document.getElementById('paper').addEventListener('animationstart', e => { if (e.animationName === 'pb-feed') { window.movements += 1; } });
                'counting'
                """);

            Assert.True(
                await ArrivesAsync("47 · x7kd-2600") == "true",
                "The new receipt did not arrive on the paper. visibility=" + await EvalAsync(core, "document.visibilityState"));
            await WaitUntilAsync(async () => await EvalAsync(core, "String(window.movements)") == "1");

            await EvalAsync(core, "document.querySelectorAll('#receipts-rows [role=\"option\"]')[2].click(); 'chosen'");
            Assert.Equal("false", await ArrivesAsync("48 · x7kd-2601"));
            Assert.Equal("45", await EvalAsync(core, "document.getElementById('paper-number').textContent"));
            Assert.Equal("true", await ArrivesAsync("45 · x7kd-2598"));

            await EvalAsync(core, "document.getElementById('tab-settings').click(); 'settings'");
            Assert.Equal("false", await ArrivesAsync("49 · x7kd-2602"));
            // Settings is on the screen: when the page has shown the next state too, the one before is certainly handled.
            source.Set(Status(displayName: "Kasa 9", lastReceipt: source.History[0]));
            await WaitUntilAsync(async () => (await EvalAsync(core, "document.getElementById('connection-summary').textContent"))!.Contains("Kasa 9", StringComparison.Ordinal));
            Assert.Equal("2", await EvalAsync(core, "String(window.arrivals)"));
        });

    /// <summary>Going through the list while an answer is on its way: the content shown is always the one of the receipt on the paper.</summary>
    [Fact]
    public Task ThePaper_NeverShowsAnotherReceiptsContent() =>
        RunShellAsync(async (_, core, source) =>
        {
            source.ReceiptGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.History = [.. Enumerable.Range(0, 3).Select(i => LongReceipt(LocalPrintJobStatus.Printed, $"{47 - i} · x7kd-{2600 - i}", minutesAgo: i))];
            source.ReceiptTexts[source.History[0].JobId] = SampleReceipt("Bir");
            source.ReceiptTexts[source.History[2].JobId] = SampleReceipt("Uc");
            source.Set(Status(lastReceipt: source.History[0]));
            await WaitUntilAsync(async () => await EvalAsync(core, RowCountScript) == "3");
            await WaitUntilAsync(() => Task.FromResult(source.RequestedReceipts.Count == 1));

            await EvalAsync(core, "const rows = document.querySelectorAll('#receipts-rows [role=\"option\"]'); rows[1].click(); rows[2].click(); 'chosen'");
            Assert.Equal("""["45",null,"block"]""", await EvalAsync(core, PaperScript));
            source.ReceiptGate.SetResult();

            await WaitUntilAsync(async () => await EvalAsync(core, PaperScript) == """["45","Musteri: Uc","none"]""");
            Assert.Equal([source.History[0].JobId, source.History[2].JobId], source.RequestedReceipts);
        });

    private const string OpenReceiptSettings =
        "document.getElementById('tab-settings').click(); document.getElementById('receipt-settings-toggle').click(); 'opened'";

    private static string Tick(string field) => $"document.querySelector('[data-receipt-field=\"{field}\"]').click(); 'clicked'";

    /// <summary>
    /// WAS-363: a tick is saved at once and one made while a save runs follows it, from the version the server gave. The
    /// texts wait for their button, and another language brings its own message only when the restaurant has not written one.
    /// </summary>
    [Fact]
    public Task ReceiptSettings_SaveEachChoice_AndTheTextsWithTheirButton() =>
        RunShellAsync(async (_, core, source) =>
        {
            await EvalAsync(core, OpenReceiptSettings);
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('receipt-settings-form').hidden)") == "false");
            Assert.Equal("true false", await EvalAsync(core,
                "document.querySelector('[data-receipt-field=\"customerPhone\"]').checked + ' ' + document.querySelector('[data-receipt-field=\"paymentMethod\"]').checked"));

            source.ReceiptSettingsGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await EvalAsync(core, Tick("customerPhone"));
            await EvalAsync(core, Tick("paymentMethod"));
            await WaitUntilAsync(() => Task.FromResult(source.ReceiptSettingsChanges.Count == 1));
            source.ReceiptSettingsGate.SetResult();
            await WaitUntilAsync(() => Task.FromResult(source.ReceiptSettingsChanges.Count == 2));
            Assert.Equal(["v1", "v2"], source.ReceiptSettingsChanges.Select(c => c.Version));
            Assert.Equal((false, false), (source.ReceiptSettingsChanges[0].Fields!["customerPhone"], source.ReceiptSettingsChanges[0].Fields!["paymentMethod"]));
            Assert.Equal((false, true), (source.ReceiptSettingsChanges[1].Fields!["customerPhone"], source.ReceiptSettingsChanges[1].Fields!["paymentMethod"]));

            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('receipt-settings-panel').getAttribute('aria-busy')") == "false");
            await EvalAsync(core, "(e => { e.value = 'en'; e.dispatchEvent(new Event('change')); })(document.getElementById('receipt-language')); 'chosen'");
            await WaitUntilAsync(() => Task.FromResult(source.ReceiptSettingsChanges.Count == 3));
            Assert.Equal(("en", "Thank you for your order."), (source.ReceiptSettingsChanges[2].Language, source.ReceiptSettingsChanges[2].FooterText));

            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('receipt-settings-panel').getAttribute('aria-busy')") == "false");
            Assert.Equal("true", await EvalAsync(core, "document.getElementById('receipt-texts-save').getAttribute('aria-disabled')"));
            await EvalAsync(core, "(e => { e.value = '  Lale   Lokantası '; e.dispatchEvent(new Event('input')); })(document.getElementById('receipt-header')); 'typed'");
            Assert.Equal(3, source.ReceiptSettingsChanges.Count);
            await EvalAsync(core, "document.getElementById('receipt-texts-save').click(); 'saved'");
            await WaitUntilAsync(() => Task.FromResult(source.ReceiptSettingsChanges.Count == 4));
            Assert.Equal("Lale Lokantası", source.ReceiptSettingsChanges[3].HeaderText);

            // The text size is a list below the language, saved as soon as it is chosen.
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('receipt-settings-panel').getAttribute('aria-busy')") == "false");
            Assert.Equal("normal", await EvalAsync(core, "document.getElementById('receipt-text-size').value"));
            Assert.Equal("extraSmall small normal large extraLarge", await EvalAsync(core, "[...document.getElementById('receipt-text-size').options].map(o => o.value).join(' ')"));
            await EvalAsync(core, "(e => { e.value = 'extraSmall'; e.dispatchEvent(new Event('change')); })(document.getElementById('receipt-text-size')); 'chosen'");
            await WaitUntilAsync(() => Task.FromResult(source.ReceiptSettingsChanges.Count == 5));
            Assert.Equal(("extraSmall", "Lale Lokantası"), (source.ReceiptSettingsChanges[4].TextSize, source.ReceiptSettingsChanges[4].HeaderText));
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('receipt-header').value") == "Lale Lokantası");
        });

    /// <summary>Whether "saved" is seen at the moment.</summary>
    private const string SavedMarkSeen =
        "(m => String(m.hasAttribute('data-shown') && getComputedStyle(m).visibility === 'visible'))(document.getElementById('saved-mark'))";

    /// <summary>Whether "saved" is seen at the moment, on the line of this control's label.</summary>
    private static string SavedMarkBeside(string control) =>
        "((m, l) => String(m.hasAttribute('data-shown') && getComputedStyle(m).visibility === 'visible' && m.getBoundingClientRect().top < l.bottom && m.getBoundingClientRect().bottom > l.top))" +
        $"(document.getElementById('saved-mark'), document.querySelector('label[for=\"{control}\"]').getBoundingClientRect())";

    /// <summary>
    /// Owner, 2026-12-31: a save the server confirmed is seen beside the change for about three seconds. Nothing moves for it,
    /// and only the announcer tells a screen reader. A save that did not succeed never says "saved", also not where it still
    /// stood from the save before.
    /// </summary>
    [Fact]
    public Task ReceiptSettings_ShowSavedBesideTheChange_ForAMoment_AndNotAfterAFailure() =>
        RunShellAsync(async (_, core, source) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            const string layout = """
                (() => { const form = document.querySelector('.pb-receipt-choices'); const top = form.getBoundingClientRect().top;
                  return JSON.stringify([...form.querySelectorAll('*')].map(e => { const r = e.getBoundingClientRect(); return [r.left, r.top - top, r.width, r.height].map(Math.round); })); })()
                """;
            await EvalAsync(core, OpenReceiptSettings);
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('receipt-settings-form').hidden)") == "false");
            Assert.Equal("false", await EvalAsync(core, SavedMarkSeen));
            var before = await EvalAsync(core, layout);

            await EvalAsync(core, Tick("waslaLogo"));
            await WaitUntilAsync(async () => await EvalAsync(core, SavedMarkSeen) == "true");
            Assert.Equal(before, await EvalAsync(core, layout));
            Assert.Equal(localizer["Shell.SavedMark"], await EvalAsync(core, "document.getElementById('saved-mark').textContent"));
            Assert.Equal("true", await EvalAsync(core, "document.getElementById('saved-mark').getAttribute('aria-hidden')"));
            Assert.Equal(localizer["Shell.ReceiptSettings.Saved"], await EvalAsync(core, "document.getElementById('announcer').textContent"));
            Assert.Equal("true", await EvalAsync(core, "String(document.getElementById('toast').hidden)"));
            await WaitUntilAsync(async () => await EvalAsync(core, SavedMarkSeen) == "false");

            await EvalAsync(core, "(e => { e.value = 'small'; e.dispatchEvent(new Event('change')); })(document.getElementById('receipt-text-size')); 'chosen'");
            await WaitUntilAsync(async () => await EvalAsync(core, SavedMarkBeside("receipt-text-size")) == "true");

            source.ReceiptSettingsAnswerLost = new IOException("network");
            source.ReceiptSettingsSavedAnyway = false;
            await EvalAsync(core, Tick("platformName"));
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('toast').hidden)") == "false");
            Assert.Equal("false", await EvalAsync(core, SavedMarkSeen));
        });

    /// <summary>What the sample receipt says, its first line, and whether it is at its start or its end.</summary>
    private const string SampleReceiptScript = """
        (() => { const r = document.getElementById('receipt-preview-scroll'), words = document.getElementById('receipt-preview-words').textContent.trim();
          return JSON.stringify([words.split('\n')[0].trim(), r.scrollTop < 2, r.scrollTop + r.clientHeight > r.scrollHeight - 2]); })()
        """;

    private static string TypeInto(string field, string text) =>
        $"(e => {{ e.focus({{ preventScroll: true }}); e.value = {JsonSerializer.Serialize(text)}; e.dispatchEvent(new Event('input', {{ bubbles: true }})); }})(document.getElementById('{field}')); 'typed'";

    /// <summary>
    /// WAS-396: beside the settings stands a sample receipt from the renderer of the printed one. It shows what is typed
    /// before it is saved and goes to the place that changed; the page, the field and the focus stay where they are.
    /// </summary>
    [Fact]
    public Task TheSampleReceipt_ShowsWhatIsTyped_AndGoesToIt_WhileThePageStays() =>
        RunShellAsync(async (form, core, source) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            await EmulateAsync(core, "prefers-reduced-motion", "reduce");
            await ResizeAsync(form, core, new Size(760, 640));
            SavePrinter(source, "POS-58", autoCut: false, receiptForm: "80mm");
            await EvalAsync(core, OpenReceiptSettings);
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('receipt-preview-paper').hidden)") == "false");
            Assert.Equal(localizer["Shell.ReceiptPreview.Title"], await EvalAsync(core, "document.getElementById('receipt-preview-title').textContent"));
            Assert.Equal(localizer["Shell.ReceiptPreview.Wide"], await EvalAsync(core, "document.getElementById('receipt-preview-line').textContent"));
            Assert.Equal("576 false", await EvalAsync(core, "(c => c.width + ' ' + c.hidden)(document.getElementById('receipt-preview-picture'))"));
            await EvalAsync(core, "(m => { m.scrollTop += document.getElementById('receipt-header').getBoundingClientRect().top - m.getBoundingClientRect().top - 200; window.stood = m.scrollTop; })(document.getElementById('main')); 'scrolled'");

            await EvalAsync(core, TypeInto("receipt-footer", "Afiyet olsun"));
            await WaitUntilAsync(async () => await EvalAsync(core, SampleReceiptScript) == JsonSerializer.Serialize(new object[] { "Lale Lokantasi", false, true }));
            await EvalAsync(core, TypeInto("receipt-header", "Lale Kebap"));
            await WaitUntilAsync(async () => await EvalAsync(core, SampleReceiptScript) == JsonSerializer.Serialize(new object[] { "Lale Kebap", true, false }));
            // A character pasted from a PDF that no message may carry: the sample goes on, with it and after it.
            await EvalAsync(core, TypeInto("receipt-header", "Lale\u0001Pide"));
            await WaitUntilAsync(async () => await EvalAsync(core, SampleReceiptScript) == JsonSerializer.Serialize(new object[] { "Lale Pide", true, false }));

            Assert.Equal("true receipt-header", await EvalAsync(core, "(document.getElementById('main').scrollTop === window.stood) + ' ' + document.activeElement.id"));
            Assert.Empty(source.ReceiptSettingsChanges);
            Assert.Equal((0, 0), (source.TestPrintCalls, source.ReprintCalls));

            // The printer's paper: plain text is shown as text.
            SavePrinter(source, "POS-58", autoCut: false, receiptForm: "text");
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('receipt-preview-picture').hidden)") == "true");
            Assert.Equal("false", await EvalAsync(core, "String(document.getElementById('receipt-preview-words').classList.contains('pb-visually-hidden'))"));
            Assert.Equal(localizer["Shell.ReceiptPreview.Text"], await EvalAsync(core, "document.getElementById('receipt-preview-line').textContent"));
        });

    /// <summary>In a narrow window the sample receipt is folded above the settings. One that cannot be drawn says so, and the settings go on.</summary>
    [Fact]
    public Task TheSampleReceipt_IsFoldedInANarrowWindow_AndAFailureLeavesTheSettingsAlone() =>
        RunShellAsync(async (form, core, source) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            const string state = """
                (() => { const seen = id => document.getElementById(id).getClientRects().length > 0;
                  return ['receipt-preview-toggle', 'receipt-preview-paper', 'receipt-preview-message'].map(seen).join(' ') + ' ' + document.getElementById('receipt-preview-toggle').getAttribute('aria-expanded'); })()
                """;
            await ResizeAsync(form, core, new Size(460, 700));
            SavePrinter(source, "POS-58", autoCut: false, receiptForm: "80mm");
            await EvalAsync(core, OpenReceiptSettings);
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('receipt-settings-form').hidden)") == "false");
            Assert.Equal("true false false false", await EvalAsync(core, state));

            await EvalAsync(core, "document.getElementById('receipt-preview-toggle').click(); 'opened'");
            await WaitUntilAsync(async () => await EvalAsync(core, state) == "true true false true");
            Assert.Equal("true", await EvalAsync(core, "String(document.getElementById('receipt-preview').getBoundingClientRect().bottom <= document.querySelector('.pb-receipt-choices').getBoundingClientRect().top + 1)"));

            // The font library fails on this text, as it would for the printed receipt.
            await EvalAsync(core, TypeInto("receipt-header", "Kapı \u0F56\u0F7C\u0F51"));
            await WaitUntilAsync(async () => await EvalAsync(core, state) == "true false true true");
            Assert.Equal(localizer["Shell.ReceiptPreview.Failed"], await EvalAsync(core, "document.getElementById('announcer').textContent"));
            await EvalAsync(core, Tick("subtotal"));
            await WaitUntilAsync(() => Task.FromResult(source.ReceiptSettingsChanges.Count == 1));
            await EvalAsync(core, TypeInto("receipt-header", "Lale"));
            await WaitUntilAsync(async () => await EvalAsync(core, state) == "true true false true");
        });

    /// <summary>A change made in the web panel since the section opened is shown, not undone; a server that cannot be asked says so.</summary>
    [Fact]
    public Task ReceiptSettings_ChangedMeanwhile_AreShownAndNotOverwritten() =>
        RunShellAsync(async (_, core, source) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            source.ReceiptSettingsFailure = new LocalizedApplicationException("Shell.ReceiptSettings.OldServer");
            await EvalAsync(core, OpenReceiptSettings);
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('receipt-settings-message').textContent") == localizer["Shell.ReceiptSettings.OldServer"]);
            Assert.Equal("true false", await EvalAsync(core, "document.getElementById('receipt-settings-form').hidden + ' ' + document.getElementById('receipt-settings-retry').hidden"));

            source.ReceiptSettingsFailure = null;
            await EvalAsync(core, "document.getElementById('receipt-settings-retry').click(); 'again'");
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('receipt-settings-form').hidden)") == "false");

            // Whether it was saved is not known: the section says so instead of showing what may be old, and reads it again on demand.
            source.ReceiptSettingsFailure = new IOException("network");
            await EvalAsync(core, Tick("subtotal"));
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('receipt-settings-message').textContent") == localizer["Shell.ReceiptSettings.Unknown"]);
            Assert.Equal("true false", await EvalAsync(core, "document.getElementById('receipt-settings-form').hidden + ' ' + document.getElementById('receipt-settings-retry').hidden"));
            source.ReceiptSettingsFailure = null;
            await EvalAsync(core, "document.getElementById('receipt-settings-retry').click(); 'again'");
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('receipt-settings-form').hidden)") == "false");

            // A save that did not reach the server keeps what was typed.
            source.ReceiptSettingsAnswerLost = new IOException("network");
            source.ReceiptSettingsSavedAnyway = false;
            await EvalAsync(core, "(e => { e.value = 'Lale'; e.dispatchEvent(new Event('input')); })(document.getElementById('receipt-header')); document.getElementById('receipt-texts-save').click(); 'typed'");
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('toast-text').textContent") == localizer["Shell.Op.Failed"]);
            Assert.Equal("Lale false", await EvalAsync(core, "document.getElementById('receipt-header').value + ' ' + document.getElementById('receipt-texts-save').getAttribute('aria-disabled')"));
            source.ReceiptSettingsAnswerLost = null;

            var web = source.ReceiptSettings with { Version = "web", Fields = source.ReceiptSettings.Fields.ToDictionary(f => f.Key, f => f.Key != "customerName") };
            source.ReceiptSettings = web;
            await EvalAsync(core, Tick("customerPhone"));
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('toast-text').textContent") == localizer["Shell.ReceiptSettings.Changed"]);

            Assert.Same(web, source.ReceiptSettings);
            Assert.Equal("false true", await EvalAsync(core,
                "document.querySelector('[data-receipt-field=\"customerName\"]').checked + ' ' + document.querySelector('[data-receipt-field=\"customerPhone\"]').checked"));

            // Connected to another restaurant while the section is open: its own settings are read.
            source.ReceiptSettings = web with { Version = "other", HeaderText = "Çınar" };
            source.Set(Status(tenantName: "Çınar Kafe"));
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('receipt-header').value") == "Çınar");
        });

    /// <summary>WAS-361: the choice made in Settings colours the page and the window at once, whatever Windows uses, and is saved.</summary>
    [Fact]
    public Task TheLightOrDarkChoice_AppliesAtOnce_AndAFailedSaveShowsTheSavedOne() =>
        RunShellAsync(async (form, core, source) =>
        {
            static string Choose(string theme) =>
                $"(e => {{ e.value = '{theme}'; e.dispatchEvent(new Event('change')); }})(document.getElementById('settings-theme')); 'chosen'";
            const string dark = "String(matchMedia('(prefers-color-scheme: dark)').matches)";
            Assert.Equal("system", await EvalAsync(core, "document.getElementById('settings-theme').value"));

            foreach (var (theme, isDark) in new[] { ("dark", true), ("light", false), ("dark", true) })
            {
                await EvalAsync(core, Choose(theme));
                await WaitUntilAsync(async () => await EvalAsync(core, dark) == (isDark ? "true" : "false") && form.BackColor == ShellPalette.For(isDark).Canvas);
            }

            Assert.Equal(["dark", "light", "dark"], source.SavedThemes);
            Assert.Equal("dark", CurrentSettings!.Ui.Theme);

            source.SaveThemeFailure = new IOException("disk");
            await EvalAsync(core, Choose("light"));
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('settings-theme').value") == "dark");
            Assert.Equal("true", await EvalAsync(core, dark));

            source.SaveThemeFailure = null;
            await EvalAsync(core, Choose("system"));
            await WaitUntilAsync(() => Task.FromResult(core.Profile.PreferredColorScheme == CoreWebView2PreferredColorScheme.Auto));
            Assert.Equal(ShellPalette.For(ShellWindowTheme.IsWindowsAppDarkModeEnabled()).Canvas, form.BackColor);
        });

    [Fact]
    public Task FollowsTheWindowsLightOrDarkPreference() =>
        RunShellAsync(async (_, core, _) =>
        {
            await EmulateAsync(core, "prefers-color-scheme", "light");
            var light = await EvalAsync(core, "getComputedStyle(document.body).backgroundColor + '|' + getComputedStyle(document.body).color");
            await EmulateAsync(core, "prefers-color-scheme", "dark");
            var dark = await EvalAsync(core, "getComputedStyle(document.body).backgroundColor + '|' + getComputedStyle(document.body).color");

            Assert.NotEqual(light, dark);
            Assert.Equal("light dark", await EvalAsync(core, "document.querySelector('meta[name=\"color-scheme\"]').content"));
        });

    /// <summary>
    /// The opening: the logo waits in the middle of the window over a turning ring, and the host's first state sends it to its place in the
    /// header while the rest fades in. The page is opened again here as it starts (left-to-right and busy), and the
    /// animations are stopped at their first moment and then finished, so no check depends on the computer's speed.
    /// </summary>
    [Theory]
    [InlineData("ltr")]
    [InlineData("rtl")]
    public Task Opening_TakesTheLogoFromTheMiddleOfTheWindowToTheHeader(string direction) =>
        RunShellAsync(async (_, core, _) =>
        {
            const string fromTheMiddle = """
                (() => {
                  const r = document.querySelector('.pb-brand-logo').getBoundingClientRect();
                  return Math.round(Math.max(Math.abs((r.left + r.right) / 2 - innerWidth / 2), Math.abs((r.top + r.bottom) / 2 - innerHeight / 2)));
                })()
                """;
            await EmulateAsync(core, "prefers-reduced-motion", "no-preference");
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('app').getAttribute('aria-busy')") == "false");
            await EvalAsync(core, "document.documentElement.dir = 'ltr'; document.getElementById('app').setAttribute('aria-busy', 'true'); 'opening'");

            Assert.InRange(int.Parse((await EvalAsync(core, fromTheMiddle))!), 0, 2);
            Assert.Equal(
                "visible hidden hidden",
                await EvalAsync(core, "['.pb-brand-logo', '.pb-tabs', '.pb-main'].map(s => getComputedStyle(document.querySelector(s)).visibility).join(' ')"));

            // The first state sets the reading direction and shows the page in one step.
            await EvalAsync(core, $$"""
                document.documentElement.dir = '{{direction}}';
                document.getElementById('app').setAttribute('aria-busy', 'false');
                window.opening = ['.pb-brand-logo', '.pb-tabs', '.pb-main'].flatMap(s => document.querySelector(s).getAnimations());
                window.ring = document.getElementById('app').getAnimations({ subtree: true }).filter(a => a.effect.pseudoElement === '::after' && a.effect.target.id === 'app');
                window.opening.concat(window.ring).forEach(a => { a.pause(); a.currentTime = 0; });
                'shown'
                """);
            Assert.Equal("pb-settle pb-appear pb-appear", await EvalAsync(core, "window.opening.map(a => a.animationName).join(' ')"));
            Assert.InRange(int.Parse((await EvalAsync(core, fromTheMiddle))!), 0, 2);
            Assert.Equal("0.001", await EvalAsync(core, "getComputedStyle(document.querySelector('.pb-main')).opacity"));

            // The state is there before the window paints for the first time, so the logo rests in the middle long enough to
            // be seen; a page that cannot be seen yet takes no clicks.
            await EvalAsync(core, "window.opening.forEach(a => { a.currentTime = 1950; }); window.ring.forEach(a => { a.currentTime = 1000; }); 'resting'");
            Assert.InRange(int.Parse((await EvalAsync(core, fromTheMiddle))!), 0, 2);
            Assert.Equal("0.001 none", await EvalAsync(core, "(s => s.opacity + ' ' + s.pointerEvents)(getComputedStyle(document.querySelector('.pb-main')))"));

            // The ring turns under the logo, in the middle too, and is gone when the logo starts to move.
            const string ring = "(s => s.opacity + ' ' + Math.round(parseFloat(s.left) + parseFloat(s.width) / 2 + parseFloat(s.borderLeftWidth) * (s.boxSizing === 'border-box' ? 0 : 1) - innerWidth / 2))(getComputedStyle(document.getElementById('app'), '::after'))";
            Assert.Equal("pb-rest", await EvalAsync(core, "window.ring.map(a => a.animationName).join(' ')"));
            Assert.Equal("1 0", await EvalAsync(core, ring));
            Assert.NotEqual(0, await ColoursOutsideTheLogoAsync(core));
            await EvalAsync(core, "window.ring.forEach(a => a.finish()); 'gone'");
            Assert.Equal("0 0", await EvalAsync(core, ring));
            Assert.Equal(0, await ColoursOutsideTheLogoAsync(core));

            await EvalAsync(core, "window.opening.forEach(a => a.finish()); 'finished'");
            Assert.Equal(
                "none 1 auto true",
                await EvalAsync(core, """
                    (() => {
                      const logo = document.querySelector('.pb-brand-logo'), r = logo.getBoundingClientRect(), h = document.querySelector('.pb-header');
                      const gutter = parseFloat(getComputedStyle(h).paddingInlineStart);
                      const start = document.documentElement.dir === 'rtl' ? innerWidth - r.right : r.left;
                      return [getComputedStyle(logo).transform, getComputedStyle(document.querySelector('.pb-main')).opacity, getComputedStyle(document.querySelector('.pb-main')).pointerEvents, Math.abs(start - gutter) < 1].join(' ');
                    })()
                    """));

            // With reduced motion nothing moves or fades: the page is there at once.
            await EmulateAsync(core, "prefers-reduced-motion", "reduce");
            await EvalAsync(core, "document.getElementById('app').setAttribute('aria-busy', 'true'); 'opening'");
            await EvalAsync(core, "document.getElementById('app').setAttribute('aria-busy', 'false'); 'shown'");
            Assert.Equal("0", await EvalAsync(core, "String(document.getAnimations().length)"));
            Assert.Equal("none", await EvalAsync(core, "getComputedStyle(document.getElementById('app'), '::after').content"));
        });

    [Theory]
    [InlineData("tr-TR", "ltr")]
    [InlineData("en-US", "ltr")]
    [InlineData("ar-SA", "rtl")]
    [InlineData("ru-RU", "ltr")]
    public Task MinimumWindow_And200PercentZoom_NeedNoHorizontalScrolling(string culture, string direction) =>
        RunShellAsync(async (form, core, source) =>
        {
            // The finished page is measured, not the logo on its way to the header.
            await EmulateAsync(core, "prefers-reduced-motion", "reduce");
            source.History =
            [
                LongReceipt(LocalPrintJobStatus.Uncertain, minutesAgo: 1),
                LongReceipt(LocalPrintJobStatus.Printed, minutesAgo: 2),
                LongReceipt(LocalPrintJobStatus.Failed, "x7kd-2614", minutesAgo: 3),
                LongReceipt(LocalPrintJobStatus.Received, "10482213907 · 2K7X", minutesAgo: 4)
            ];
            source.Set(Status(lastReceipt: source.History[1], receiptToCheck: source.History[0]));
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            await EvalAsync(core, $"(() => {{ const s = document.getElementById('settings-language'); s.value = '{culture}'; s.dispatchEvent(new Event('change')); return 'changed'; }})()");
            await WaitUntilAsync(async () => await EvalAsync(core, "document.documentElement.lang + ' ' + document.documentElement.dir") == $"{culture} {direction}");

            form.Size = form.MinimumSize;
            await WaitUntilAsync(async () => int.Parse(await EvalAsync(core, "String(document.documentElement.clientWidth)") ?? "0") < 440);
            await AssertNoHorizontalOverflowOnEveryTabAsync(core, culture);

            // 200 % zoom of the default window, and the 320 CSS px reflow width.
            foreach (var width in new[] { 380, 320 })
            {
                await core.CallDevToolsProtocolMethodAsync(
                    "Emulation.setDeviceMetricsOverride",
                    JsonSerializer.Serialize(new { width, height = 290, deviceScaleFactor = 2, mobile = false }));
                await WaitUntilAsync(async () => await EvalAsync(core, "String(document.documentElement.clientWidth)") == width.ToString());
                await AssertNoHorizontalOverflowOnEveryTabAsync(core, $"{culture} {width}px");
            }

            // The printer, its text and its buttons change with the state, so every state is checked at 320 CSS px.
            await EvalAsync(core, "document.getElementById('tab-receipts').click(); 'shown'");
            foreach (var (titleKey, status) in PrinterStates)
            {
                var title = localizer[titleKey];
                source.Set(status);
                await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('printing-title').textContent") == title);
                var offenders = await HorizontalOverflowOffendersAsync(core);
                Assert.True(offenders == "[]", $"{culture} 320px, {titleKey} \"{title}\": {offenders}");
            }

            await AssertUpdatesFitInEveryStateAsync(core, localizer, $"{culture} 320px");
            await core.CallDevToolsProtocolMethodAsync("Emulation.clearDeviceMetricsOverride", "{}");
        });

    /// <summary>
    /// WAS-63: the update row in Settings in every state the host shows, as it shows them: before a check, on an unsigned
    /// installation, up to date, available, each step of an attempt (downloading with its progress bar, verifying, waiting
    /// for printing, ready, installing), each result (installed, not installed, cancelled and every failure text), and this
    /// app's own attempt (opening the setup, the setup open, the setup closed, a setup that could not be opened). In each,
    /// nothing scrolls the page sideways, leaves the window, the content or the card, is cut, or overlaps.
    /// </summary>
    private static async Task AssertUpdatesFitInEveryStateAsync(CoreWebView2 core, PrintBridgeLocalizer localizer, string context)
    {
        var updates = CurrentUpdates!;
        var launcher = CurrentLauncher!;
        var verifier = CurrentVerifier!;
        var newer = FakeUpdates.Newer;
        await EvalAsync(core, "document.getElementById('tab-settings').click(); 'shown'");

        async Task FitsAsync(string what, string stage, string title, string detail)
        {
            var label = $"{title}|{detail}";
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('update-card').dataset.stage + '|' + document.getElementById('update-title-text').textContent + '|' + document.getElementById('update-detail').textContent") == $"{stage}|{label}");
            var page = await HorizontalOverflowOffendersAsync(core);
            var card = await EvalAsync(core, UpdateCardOffendersScript);
            Assert.True(page == "[]" && card == "[]", $"{context}, Updates {what} \"{label}\": page {page}, card {card}");
        }

        async Task CheckAsync(string? available)
        {
            updates.Available = available;
            await EvalAsync(core, "document.getElementById('update-check').click(); 'checked'");
        }

        // The user confirms the update in the native dialog; the service prepares it and reports the verified setup ready.
        async Task ConfirmAsync()
        {
            updates.NextAttempt = Guid.NewGuid();
            var before = Prepared();
            await EvalAsync(core, "document.getElementById('update-start').click(); 'asked'");
            var dialog = await WaitForOpenFormAsync<ShellConfirmDialog>();
            dialog.Confirm.PerformClick();
            await WaitUntilAsync(() => Task.FromResult(Prepared() == before + 1));
            updates.Current = FakeUpdates.Attempt(updates.NextAttempt, PrintBridgeUpdateStage.Ready);
        }

        int Prepared()
        {
            lock (updates.Prepared)
                return updates.Prepared.Count;
        }

        await FitsAsync("before a check", ShellUpdateStages.Idle, localizer["Shell.Update.Title"], localizer.GetString("Shell.Update.Idle.Detail", FakeUpdates.Installed));
        updates.Current = FakeUpdates.Idle(supported: false);
        await FitsAsync("on an unsigned installation", ShellUpdateStages.Unsupported, localizer["Shell.Update.Title"], localizer.GetString("Shell.Update.Unsupported.Detail", FakeUpdates.Installed));
        updates.Current = FakeUpdates.Idle();
        await FitsAsync("before a check", ShellUpdateStages.Idle, localizer["Shell.Update.Title"], localizer.GetString("Shell.Update.Idle.Detail", FakeUpdates.Installed));
        await CheckAsync(null);
        await FitsAsync("up to date", ShellUpdateStages.UpToDate, localizer["Shell.Update.Title"], localizer.GetString("Shell.Update.UpToDate.Detail", FakeUpdates.Installed));
        await CheckAsync(newer);
        await FitsAsync("available", ShellUpdateStages.Available, localizer.GetString("Shell.Update.Available.Title", newer), localizer.GetString("Shell.Update.Available.Detail", FakeUpdates.Installed));

        // An attempt as the service reports it (one this window did not start).
        foreach (var (what, update, stage, title, detail) in new (string, Wasla.PrintBridge.Ipc.IpcUpdate, string, string, string)[]
                 {
                     ("downloading", FakeUpdates.Attempt(Guid.NewGuid(), PrintBridgeUpdateStage.Downloading, percent: 40), ShellUpdateStages.Downloading, localizer.GetString("Shell.Update.Downloading.Title", newer), localizer["Shell.Update.PrintingContinues"]),
                     ("verifying", FakeUpdates.Attempt(Guid.NewGuid(), PrintBridgeUpdateStage.Verifying), ShellUpdateStages.Verifying, localizer["Shell.Update.Verifying.Title"], localizer["Shell.Update.PrintingContinues"]),
                     ("waiting for printing", FakeUpdates.Attempt(Guid.NewGuid(), PrintBridgeUpdateStage.WaitingForPrinting), ShellUpdateStages.WaitingForPrinting, localizer["Shell.Update.WaitingForPrinting.Title"], localizer["Shell.Update.WaitingForPrinting.Detail"]),
                     ("ready", FakeUpdates.Attempt(Guid.NewGuid(), PrintBridgeUpdateStage.Ready), ShellUpdateStages.Ready, localizer.GetString("Shell.Update.Ready.Title", newer), localizer["Shell.Update.Ready.Detail"]),
                     ("installing", FakeUpdates.Attempt(Guid.NewGuid(), PrintBridgeUpdateStage.Ready, stagedPath: null), ShellUpdateStages.Installing, localizer.GetString("Shell.Update.Installing.Title", newer), localizer["Shell.Update.Installing.Detail"]),
                     ("installed", FakeUpdates.Attempt(Guid.NewGuid(), PrintBridgeUpdateStage.Succeeded), ShellUpdateStages.Succeeded, localizer.GetString("Shell.Update.Succeeded.Title", newer), localizer["Shell.Update.Succeeded.Detail"]),
                     ("not installed", FakeUpdates.Attempt(Guid.NewGuid(), PrintBridgeUpdateStage.NotApplied), ShellUpdateStages.NotApplied, localizer["Shell.Update.NotApplied.Title"], localizer.GetString("Shell.Update.NotApplied.Detail", FakeUpdates.Installed)),
                     ("cancelled", FakeUpdates.Attempt(Guid.NewGuid(), PrintBridgeUpdateStage.Cancelled), ShellUpdateStages.Cancelled, localizer["Shell.Update.Cancelled.Title"], localizer["Shell.Update.NothingInstalled"])
                 })
        {
            updates.Current = update;
            await FitsAsync(what, stage, title, detail);
            Assert.Equal(stage == ShellUpdateStages.Downloading ? "false" : "true", await EvalAsync(core, "String(document.getElementById('update-progress').hidden)"));
        }

        foreach (var failure in Enum.GetValues<PrintBridgeUpdateFailure>())
        {
            var (titleKey, detailKey) = ShellUpdates.FailureKeys(ShellUpdates.FailureGroup(failure));
            updates.Current = FakeUpdates.Attempt(Guid.NewGuid(), PrintBridgeUpdateStage.Failed, failure);
            await FitsAsync($"failed ({failure})", ShellUpdateStages.Failed, localizer[titleKey], localizer[detailKey]);
        }

        // This window's own attempt: the app checks the setup (held), opens it, and the setup closes without installing;
        // then a setup that cannot be opened. The fake service records each cancel, as the service does.
        updates.OnCancel = id => updates.Current = FakeUpdates.Attempt(id, PrintBridgeUpdateStage.Cancelled);
        using (var held = new ManualResetEventSlim(false))
        {
            verifier.Gate = held;
            updates.Current = FakeUpdates.Idle();
            await FitsAsync("available again", ShellUpdateStages.Available, localizer.GetString("Shell.Update.Available.Title", newer), localizer.GetString("Shell.Update.Available.Detail", FakeUpdates.Installed));
            await ConfirmAsync();
            await FitsAsync("opening its setup", ShellUpdateStages.Opening, localizer["Shell.Update.Opening.Title"], localizer["Shell.Update.Opening.Detail"]);
            held.Set();
            await FitsAsync("with its setup open", ShellUpdateStages.SetupOpen, localizer["Shell.Update.SetupOpen.Title"], localizer["Shell.Update.SetupOpen.Detail"]);
            launcher.Exit();
            await FitsAsync("after its setup closed", ShellUpdateStages.NotApplied, localizer["Shell.Update.NotApplied.Title"], localizer.GetString("Shell.Update.NotApplied.Detail", FakeUpdates.Installed));
            verifier.Gate = null;
        }

        launcher.Failure = new System.ComponentModel.Win32Exception(2);
        updates.Current = FakeUpdates.Idle();
        await FitsAsync("available again", ShellUpdateStages.Available, localizer.GetString("Shell.Update.Available.Title", newer), localizer.GetString("Shell.Update.Available.Detail", FakeUpdates.Installed));
        await ConfirmAsync();
        await FitsAsync("when its setup could not be opened", ShellUpdateStages.Failed, localizer["Shell.Update.Failed.Setup.Title"], localizer["Shell.Update.NothingInstalled"]);
    }

    /// <summary>
    /// The Updates card at the current width: the content area does not scroll sideways, the card stays inside it, every
    /// visible element stays inside the card and shows all of its content (no word or button label wider than its box),
    /// and the card's parts, its lines and its buttons do not overlap.
    /// </summary>
    private const string UpdateCardOffendersScript = """
        (() => {
          const card = document.getElementById('update-card');
          const main = document.querySelector('.pb-main');
          const box = el => el.getBoundingClientRect();
          const name = el => el.id || el.className || el.tagName;
          const visible = el => !el.closest('[hidden]') && box(el).width > 0 && box(el).height > 0;
          const out = [];
          if (!visible(card)) return JSON.stringify(['card not shown']);
          if (main.scrollWidth > main.clientWidth) out.push('content scrolls sideways');
          const area = box(main), c = box(card);
          if (c.left < area.left - 1 || c.right > area.right + 1) out.push('card outside the content');
          for (const el of card.querySelectorAll('*')) {
            if (!visible(el)) continue;
            const r = box(el);
            if (r.left < c.left - 1 || r.right > c.right + 1) out.push('outside the card: ' + name(el));
            if (el.clientWidth > 0 && el.scrollWidth > el.clientWidth + 1) out.push('cut: ' + name(el));
          }
          const overlaps = list => list.forEach((a, i) => list.slice(i + 1).forEach(b => {
            const p = box(a), q = box(b);
            if (p.left < q.right - 0.5 && q.left < p.right - 0.5 && p.top < q.bottom - 0.5 && q.top < p.bottom - 0.5) out.push('overlap ' + name(a) + ' / ' + name(b));
          }));
          overlaps([...card.children].filter(visible));
          overlaps([...document.querySelectorAll('#update-actions > button')].filter(visible));
          overlaps([...card.querySelector('.pb-row-text').children].filter(visible));
          return JSON.stringify(out.slice(0, 8));
        })()
        """;

    [Fact]
    public Task ConnectionSetup_OpensTheNativeDialog_AndThePageNeverSeesTheSecrets() =>
        RunShellAsync(async (form, core, source) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            // The real engine records the verified contact and raises StatusChanged; the fake does the same.
            source.OnApplied = () => source.Set(Status(displayName: "Kasa 9"));
            source.Set(Status(BridgeServerConnectionStatus.Error, new PrintBridgeRuntimeIssue(PrintBridgeRuntimeIssueCode.ServerUnreachable), isRunning: false));
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('printing').dataset.state") == "stopped");

            await EvalAsync(core, "document.getElementById('tab-settings').click(); document.getElementById('settings-open-setup').click(); 'opened'");
            var dialog = await WaitForOpenFormAsync<ShellConnectionDialog>();

            // The page shows host busy state while the dialog is open, and has no credential fields of its own.
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('settings-open-setup').getAttribute('aria-busy'))") == "true");
            Assert.Equal("0", await EvalAsync(core, "String(document.querySelectorAll('input[type=\"password\"], input[type=\"url\"], textarea:not(#receipt-footer), form').length)"));
            Assert.Same(form, dialog.Owner);
            Assert.Equal(string.Empty, dialog.PartsForTests.Token.Text);
            Assert.True(dialog.PartsForTests.Token.UseSystemPasswordChar);

            dialog.PartsForTests.ServerUrl.Text = "https://print-bridge.test";
            dialog.PartsForTests.Token.Text = NewTypedToken;
            await dialog.ConnectAsync();

            // The result and the fresh state arrive without a reload.
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('toast-text').textContent") == localizer["Shell.Setup.Connected"]);
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('printing').dataset.state") == "on");
            Assert.Equal(WebShellTestSupport.TenantName, await EvalAsync(core, "document.getElementById('connection-title').textContent"));
            Assert.Equal(localizer.GetString("Shell.Settings.ConnectedAs", "Kasa 9"), await EvalAsync(core, "document.getElementById('connection-summary').textContent"));
            Assert.Equal(("https://print-bridge.test", NewTypedToken, false), source.AppliedConnection);

            var html = await EvalAsync(core, "document.documentElement.outerHTML");
            foreach (var secret in new[] { SentinelToken, "SENTINEL", SentinelServerUrl, NewTypedToken, "https://print-bridge.test", Environment.MachineName })
                Assert.DoesNotContain(secret, html, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("0", await EvalAsync(core, "String(localStorage.length + sessionStorage.length + document.cookie.length)"));
        });

    [Fact]
    public Task ConnectionSetup_Cancelled_ChangesNothing_AndSaysSo() =>
        RunShellAsync(async (_, core, source) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);

            await EvalAsync(core, "document.getElementById('tab-settings').click(); document.getElementById('settings-open-setup').click(); 'opened'");
            var dialog = await WaitForOpenFormAsync<ShellConnectionDialog>();
            dialog.PartsForTests.Token.Text = NewTypedToken;
            dialog.PartsForTests.Cancel.PerformClick();

            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('toast-text').textContent") == localizer["Shell.Setup.Cancelled"]);
            Assert.Equal(0, source.CheckConnectionCalls + source.ApplyConnectionCalls);
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('settings-open-setup').getAttribute('aria-busy'))") == "null");
        });

    [Fact]
    public Task NotConnected_ShowsTheFirstSetupInsteadOfTheReceipts_AndConnectInSettings() =>
        RunShellAsync(async (_, core, source) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            source.Set(Status(BridgeServerConnectionStatus.NotConfigured, isRunning: false));

            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('printing').dataset.state") == "notConnected");
            Assert.Equal(Setup(connect: true, printer: false), await EvalAsync(core, SetupStateScript));
            Assert.Equal(localizer["Shell.Setup.Page.Title"], await EvalAsync(core, "document.getElementById('setup-title').textContent"));
            Assert.Equal(localizer["Shell.Setup.Page.Step1"] + localizer["Shell.Setup.Page.Step2"],
                await EvalAsync(core, "Array.from(document.querySelectorAll('.pb-step [data-i18n]')).map(s => s.textContent).join('')"));
            await EvalAsync(core, "document.getElementById('setup-manual').click(); 'opened'");
            var dialog = await WaitForOpenFormAsync<ShellConnectionDialog>();
            Assert.Equal(localizer["Shell.Setup.Title.First"], dialog.AccessibleName);
            dialog.PartsForTests.Cancel.PerformClick();
            // Nothing can be printed yet, so the test receipt and Stop are not offered.
            Assert.Equal("true", await EvalAsync(core, "String(document.getElementById('tools').hidden)"));
            Assert.Equal(localizer["Shell.Action.Connect"], await EvalAsync(core, "document.getElementById('settings-open-setup').textContent"));
            Assert.Equal(localizer["Shell.Detail.NotConfigured"], await EvalAsync(core, "document.getElementById('connection-summary').textContent"));
        }, savedToken: string.Empty);

    private const string SetupStateScript =
        "JSON.stringify([document.getElementById('app').dataset.setup, !document.getElementById('setup').hidden, !document.getElementById('setup-connect').hidden, " +
        "!document.getElementById('setup-printer').hidden, !document.getElementById('tabs').hidden, !document.getElementById('panel-receipts').hidden])";

    private static string Setup(bool connect, bool printer) =>
        JsonSerializer.Serialize(new object[] { "true", true, connect, printer, false, false });

    /// <summary>
    /// The second step of the first setup: choosing saves at once, the step stays for a test receipt and automatic cutting,
    /// and Finish starts printing and shows the app.
    /// </summary>
    [Fact]
    public Task ThePrinterStep_SavesTheChoice_StaysUntilFinish_AndStartsPrinting() =>
        RunShellAsync(async (_, core, source) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            var saves = CurrentPrinterSettings!;
            source.Set(Status(isRunning: false, printerName: string.Empty, printerHealth: PrinterHealthStatus.NotConfigured));
            await WaitUntilAsync(async () => await EvalAsync(core, SetupStateScript) == Setup(connect: false, printer: true));
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.querySelectorAll('#setup-printers input').length)") == "2");
            Assert.Equal(localizer["Shell.Setup.Printer.Title"], await EvalAsync(core, "document.getElementById('setup-title').textContent"));
            Assert.Equal(WebShellTestSupport.TenantName, await EvalAsync(core, "document.getElementById('setup-restaurant').textContent"));
            // Nothing is chosen for the user, so the step cannot be finished or cut yet.
            Assert.Equal("""[0,"true","true","true"]""", await EvalAsync(core, SetupPrinterScript));

            // The host could not save: the choice is taken back, with the reason.
            saves.FailWithKey = "Shell.Printer.NotInstalled";
            await EvalAsync(core, "document.querySelectorAll('#setup-printers input')[1].click(); 'chosen'");
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('toast-text').textContent") == localizer["Shell.Printer.NotInstalled"]);
            Assert.Equal("""[0,"true","true","true"]""", await EvalAsync(core, SetupPrinterScript));

            saves.FailWithKey = null;
            saves.OnSaved = (name, _) => source.Set(Status(isRunning: false, printerName: name));
            await EvalAsync(core, "document.querySelectorAll('#setup-printers input')[1].click(); 'chosen'");
            await WaitUntilAsync(async () => await EvalAsync(core, SetupPrinterScript) == """[1,"false","false","false"]""");
            Assert.Equal(["POS-58"], saves.Saved);
            Assert.Equal([false], saves.SavedAutoCuts);
            Assert.Equal(Setup(connect: false, printer: true), await EvalAsync(core, SetupStateScript));
            Assert.Equal(0, source.StartCalls);

            await EvalAsync(core, "document.getElementById('setup-test').click(); 'printed'");
            await WaitUntilAsync(() => Task.FromResult(source.TestPrintCalls == 1));
            await EvalAsync(core, "document.getElementById('setup-auto-cut').click(); 'on'");
            await WaitUntilAsync(() => Task.FromResult(saves.Saved.Count == 2));
            Assert.Equal([false, true], saves.SavedAutoCuts);
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('setup-finish').getAttribute('aria-disabled')") == "false");

            // A printer of this Windows user only is never listed; the page says so once the user looks for it.
            Assert.Equal("true", await EvalAsync(core, "String(document.getElementById('setup-printers-note').hidden)"));
            await EvalAsync(core, "document.getElementById('setup-refresh').click(); 'refreshed'");
            Assert.Equal("false", await EvalAsync(core, "String(document.getElementById('setup-printers-note').hidden)"));

            // The sections are there at once and take clicks: the opening belongs to the app's start and does not run again.
            await EmulateAsync(core, "prefers-reduced-motion", "no-preference");
            Assert.Equal("1 auto 0", await EvalAsync(core, """
                (() => {
                  document.getElementById('setup-finish').click();
                  const tabs = document.getElementById('tabs'), style = getComputedStyle(tabs);
                  return [style.opacity, style.pointerEvents, tabs.getAnimations().length].join(' ');
                })()
                """));
            await WaitUntilAsync(() => Task.FromResult(source.StartCalls == 1));
            Assert.Equal("""["false",false,true,true]""", await EvalAsync(core,
                "JSON.stringify([document.getElementById('app').dataset.setup, !document.getElementById('setup').hidden, !document.getElementById('tabs').hidden, !document.getElementById('panel-receipts').hidden])"));

            // Finished: the same state does not bring the step back.
            source.Set(Status(printerName: "POS-58"));
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('printing').dataset.state") == "on");
            Assert.Equal("true", await EvalAsync(core, "String(document.getElementById('setup').hidden)"));
        });

    /// <summary>The chosen printer's place in the list (0: none, then from 0 again), and whether finish, test and cut are off.</summary>
    private const string SetupPrinterScript =
        "JSON.stringify([Array.from(document.querySelectorAll('#setup-printers input')).findIndex(i => i.checked) > 0 ? 1 : 0, " +
        "document.getElementById('setup-finish').getAttribute('aria-disabled'), document.getElementById('setup-test').getAttribute('aria-disabled'), " +
        "document.getElementById('setup-auto-cut').getAttribute('aria-disabled')])";

    [Fact]
    public Task OperationalSettings_ShowSavedValues_ValidateInput_AndSaveThroughTheHost() =>
        RunShellAsync(async (_, core, _) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            var settings = CurrentSettings!;
            await EvalAsync(core, "document.getElementById('tab-settings').click(); 'opened'");

            Assert.Equal("true", await EvalAsync(core, "String(document.getElementById('advanced-panel').hidden)"));
            await OpenAdvancedAsync(core);

            Assert.Equal("""["5","1","15",false]""", await EvalAsync(core,
                "JSON.stringify(['ops-idle', 'ops-busy', 'ops-error'].map(id => document.getElementById(id).value).concat([document.getElementById('ops-test-mode').checked]))"));
            Assert.Equal(localizer.GetString("Shell.Settings.Range", 1, 60), await EvalAsync(core, "document.getElementById('ops-busy-range').textContent"));
            Assert.Equal("true", await EvalAsync(core, "document.getElementById('ops-unsaved').hidden.toString()"));

            await SetInputAsync(core, "ops-idle", "0");
            Assert.Equal("""["true","false","true","ops-idle-range ops-invalid"]""", await EvalAsync(core,
                "JSON.stringify([document.getElementById('ops-idle').getAttribute('aria-invalid'), String(document.getElementById('ops-invalid').hidden), " +
                "document.getElementById('ops-save').getAttribute('aria-disabled'), document.getElementById('ops-idle').getAttribute('aria-describedby')])"));

            await SetInputAsync(core, "ops-idle", "30");
            Assert.Equal("""["false","true","false","false"]""", await EvalAsync(core,
                "JSON.stringify([document.getElementById('ops-idle').getAttribute('aria-invalid'), String(document.getElementById('ops-invalid').hidden), " +
                "String(document.getElementById('ops-unsaved').hidden), document.getElementById('ops-save').getAttribute('aria-disabled')])"));

            await EvalAsync(core, "document.getElementById('ops-save').click(); 'saved'");
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('toast-text').textContent") == localizer["Shell.Op.SettingsSaved"]);
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('ops-unsaved').hidden)") == "true");
            Assert.Equal(30, settings.Bridge.IdlePollIntervalSeconds);
            Assert.Equal(30, new PrintBridgeSettingsStore().Load().PrintBridge.IdlePollIntervalSeconds);
            Assert.Equal("30", await EvalAsync(core, "document.getElementById('ops-idle').value"));
        });

    [Fact]
    public Task TurningTestModeOn_AsksInANativeDialog_ThatThePageCannotAnswer() =>
        RunShellAsync(async (form, core, _) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            var settings = CurrentSettings!;
            await EvalAsync(core, "document.getElementById('tab-settings').click(); 'opened'");

            await OpenAdvancedAsync(core);
            await SetInputAsync(core, "ops-idle", "30");

            await EvalAsync(core, "document.getElementById('ops-test-mode').click(); 'asked'");
            var declined = await WaitForOpenFormAsync<ShellConfirmDialog>();
            Assert.Same(form, declined.Owner);
            Assert.Equal(localizer["Shell.TestMode.ConfirmTitle"], declined.AccessibleName);
            Assert.Same(declined.Cancel, declined.CancelButton);
            declined.Cancel.PerformClick();

            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('toast-text').textContent") == localizer["Shell.Op.TestModeCancelled"]);
            Assert.False(settings.Bridge.DryRun);
            // Nothing was saved, so the switch is off again.
            Assert.Equal(TestMode(false), await EvalAsync(core, TestModeStateScript));

            await EvalAsync(core, "document.getElementById('ops-test-mode').click(); 'asked again'");
            var confirmed = await WaitForOpenFormAsync<ShellConfirmDialog>();
            confirmed.Confirm.PerformClick();

            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('toast-text').textContent") == localizer["Shell.Op.SettingsSaved"]);
            Assert.True(settings.Bridge.DryRun);
            Assert.True(new PrintBridgeSettingsStore().Load().PrintBridge.DryRun);
            Assert.Equal(TestMode(true), await EvalAsync(core, TestModeStateScript));
            // The switch saves only itself: an interval still being edited is neither saved nor lost.
            Assert.Equal(5, settings.Bridge.IdlePollIntervalSeconds);
            Assert.Equal("""["30","false"]""", await EvalAsync(core, "JSON.stringify([document.getElementById('ops-idle').value, String(document.getElementById('ops-unsaved').hidden)])"));

            // Turning it off needs no confirmation.
            await EvalAsync(core, "document.getElementById('ops-test-mode').click(); 'off'");
            await WaitUntilAsync(() => Task.FromResult(!settings.Bridge.DryRun));
            await WaitUntilAsync(async () => await EvalAsync(core, TestModeStateScript) == TestMode(false));

            string TestMode(bool on) => JsonSerializer.Serialize(new object[] { on, localizer[on ? "Shell.Settings.On" : "Shell.Settings.Off"] }, PlainJson);
        });

    private const string TestModeStateScript =
        "JSON.stringify([document.getElementById('ops-test-mode').checked, document.getElementById('ops-test-mode-state').textContent])";

    [Theory]
    [InlineData("receipts")]
    [InlineData("settings")]
    public Task TrayTabRequests_OpenTheMatchingTab_InTheSameWindow(string tab) =>
        RunShellAsync(async (form, core, _) =>
        {
            form.Hide();
            form.ShowShell(tab);

            await WaitUntilAsync(async () => await EvalAsync(core, $"document.getElementById('tab-{tab}').getAttribute('aria-selected')") == "true");
            Assert.Equal($"tab-{tab}", await EvalAsync(core, "document.activeElement.id"));
            Assert.Equal("false", await EvalAsync(core, $"String(document.getElementById('panel-{tab}').hidden)"));
            Assert.True(form.Visible);
            Assert.Single(System.Windows.Forms.Application.OpenForms.OfType<PrintBridgeShellForm>());
        });

    /// <summary>
    /// WAS-63 in the real page, in Arabic: the section mirrors, a check offers the newer version, the start asks in a
    /// mirrored native dialog the page cannot answer (declining changes nothing), the download shows an accessible progress
    /// bar without horizontal scrolling at 320 CSS px, and a failure is announced as an alert without its technical code.
    /// </summary>
    [Fact]
    public Task Updates_InArabic_CheckConfirmProgressAndFailure_ComeFromTheHost() =>
        RunShellAsync(async (form, core, _) =>
        {
            var localizer = new PrintBridgeLocalizer(CurrentCultureService!);
            var updates = CurrentUpdates!;
            await EvalAsync(core, "const s = document.getElementById('settings-language'); s.value = 'ar-SA'; s.dispatchEvent(new Event('change')); 'changed'");
            await WaitUntilAsync(async () => await EvalAsync(core, "document.documentElement.dir") == "rtl");
            await EvalAsync(core, "document.getElementById('tab-settings').click(); 'opened'");

            Assert.Equal(localizer["Shell.Update.Title"], await EvalAsync(core, "document.getElementById('update-title').textContent"));
            Assert.Equal(localizer.GetString("Shell.Update.Idle.Detail", FakeUpdates.Installed), await EvalAsync(core, "document.getElementById('update-detail').textContent"));
            Assert.Equal("""[false,true,true]""", await EvalAsync(core, UpdateVisibilityScript));
            Assert.Equal("rtl", await EvalAsync(core, "getComputedStyle(document.getElementById('update-card')).direction"));

            await EvalAsync(core, "document.getElementById('update-check').click(); 'checked'");
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('update-title').textContent")
                                             == localizer.GetString("Shell.Update.Available.Title", FakeUpdates.Newer));
            Assert.Matches(@"\p{IsArabic}", await EvalAsync(core, "document.getElementById('update-title').textContent"));
            Assert.Equal("""[true,false,true]""", await EvalAsync(core, UpdateVisibilityScript));
            Assert.Equal(localizer["Shell.Update.Start"], await EvalAsync(core, "document.getElementById('update-start').textContent"));

            // The page cannot confirm: the host asks in a native, mirrored dialog owned by the app window.
            await EvalAsync(core, "document.getElementById('update-start').focus(); document.getElementById('update-start').click(); 'asked'");
            var declined = await WaitForOpenFormAsync<ShellConfirmDialog>();
            Assert.Same(form, declined.Owner);
            Assert.Equal(localizer["Shell.Update.ConfirmTitle"], declined.AccessibleName);
            Assert.Equal(RightToLeft.Yes, declined.RightToLeft);
            Assert.True(declined.RightToLeftLayout);
            Assert.Equal([FakeUpdates.Installed, FakeUpdates.Newer], declined.DetailValues.Select(v => v.Text));
            Assert.All(declined.DetailValues, v => Assert.Equal(RightToLeft.No, v.RightToLeft));
            Assert.Same(declined.Cancel, declined.CancelButton);
            declined.Cancel.PerformClick();
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('update-start').getAttribute('aria-busy'))") == "null");
            Assert.Empty(updates.Prepared);

            await EvalAsync(core, "document.getElementById('update-start').click(); 'asked again'");
            var confirmed = await WaitForOpenFormAsync<ShellConfirmDialog>();
            confirmed.Confirm.PerformClick();
            await WaitUntilAsync(() => Task.FromResult(updates.Prepared.Count == 1));
            Assert.Equal([FakeUpdates.Newer], updates.Prepared);

            updates.Current = FakeUpdates.Attempt(updates.NextAttempt, PrintBridgeUpdateStage.Downloading, percent: 40);
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.getElementById('update-progress').hidden)") == "false");
            Assert.Equal("40", await EvalAsync(core, "String(document.getElementById('update-progress').value)"));
            Assert.Equal(localizer["Shell.Update.Progress"], await EvalAsync(core, "document.getElementById('update-progress').getAttribute('aria-label')"));
            Assert.Contains("40", await EvalAsync(core, "document.getElementById('update-progress').getAttribute('aria-valuetext')"));
            Assert.Equal("""[true,true,false]""", await EvalAsync(core, UpdateVisibilityScript));
            // The focused start button went away; focus stays in the section, on the cancel button.
            Assert.Equal("update-cancel", await EvalAsync(core, "document.activeElement.id"));

            await core.CallDevToolsProtocolMethodAsync(
                "Emulation.setDeviceMetricsOverride",
                JsonSerializer.Serialize(new { width = 320, height = 420, deviceScaleFactor = 1, mobile = false }));
            await WaitUntilAsync(async () => await EvalAsync(core, "String(document.documentElement.clientWidth)") == "320");
            // The section wraps inside the content area; nothing in it runs past the card or the card past the content.
            var offenders = await EvalAsync(core, """
                (() => {
                  const main = document.querySelector('.pb-main');
                  const area = main.getBoundingClientRect();
                  const card = document.getElementById('update-card').getBoundingClientRect();
                  const out = [];
                  if (main.scrollWidth > main.clientWidth) out.push('content scrolls');
                  if (card.left < area.left - 1 || card.right > area.right + 1) out.push('update-card');
                  for (const el of document.querySelectorAll('#update-card *')) {
                    if (el.closest('[hidden]')) continue;
                    const r = el.getBoundingClientRect();
                    if (r.width === 0 || r.height === 0) continue;
                    if (r.left < card.left - 1 || r.right > card.right + 1) out.push(el.id || el.className || el.tagName);
                  }
                  return JSON.stringify(out);
                })()
                """);
            Assert.True(offenders == "[]", offenders);
            await core.CallDevToolsProtocolMethodAsync("Emulation.clearDeviceMetricsOverride", "{}");

            updates.Current = FakeUpdates.Attempt(updates.NextAttempt, PrintBridgeUpdateStage.Failed, PrintBridgeUpdateFailure.HashMismatch);
            await WaitUntilAsync(async () => await EvalAsync(core, "document.getElementById('alert').textContent") == $"{localizer["Shell.Update.Failed.Verification.Title"]}. {localizer["Shell.Update.Failed.Verification.Detail"]}");
            Assert.Equal("warning", await EvalAsync(core, "document.getElementById('update-dot').getAttribute('data-tone')"));
            Assert.Equal(localizer["Shell.Update.Retry"], await EvalAsync(core, "document.getElementById('update-start').textContent"));
            var html = await EvalAsync(core, "document.documentElement.outerHTML");
            foreach (var code in new[] { "HashMismatch", "hashMismatch", FakeUpdates.SetupSha256, "update-state", "Setup-x64" })
                Assert.DoesNotContain(code, html, StringComparison.Ordinal);
            Assert.Empty(CurrentLauncher!.Started());
        });

    /// <summary>Whether the check, start and cancel buttons are hidden, in that order.</summary>
    private const string UpdateVisibilityScript =
        "JSON.stringify(['update-check', 'update-start', 'update-cancel'].map(id => document.getElementById(id).hidden))";

    private const string NewTypedToken = "typed-in-the-dialog-not-a-real-credential";

    private static async Task<T> WaitForOpenFormAsync<T>()
        where T : Form
    {
        T? found = null;
        await WaitUntilAsync(() =>
        {
            found = System.Windows.Forms.Application.OpenForms.OfType<T>().FirstOrDefault(f => f.Visible);
            return Task.FromResult(found is not null);
        });
        return found!;
    }

    /// <summary>Opens Settings → Advanced, which stays closed until the user asks for it.</summary>
    private static async Task OpenAdvancedAsync(CoreWebView2 core)
    {
        await EvalAsync(core, "(() => { const t = document.getElementById('advanced-toggle'); if (t.getAttribute('aria-expanded') === 'false') t.click(); return 'open'; })()");
        Assert.Equal("false", await EvalAsync(core, "String(document.getElementById('advanced-panel').hidden)"));
    }

    private static Task<string?> SetInputAsync(CoreWebView2 core, string id, string value) =>
        EvalAsync(core, $"(() => {{ const i = document.getElementById('{id}'); i.value = '{value}'; i.dispatchEvent(new Event('input')); return 'set'; }})()");

    private static string TabStateScript(string selected, string previous) =>
        $"JSON.stringify([document.activeElement.id, document.getElementById('tab-{selected}').getAttribute('aria-selected'), " +
        $"document.getElementById('panel-{selected}').hidden, document.getElementById('panel-{previous}').hidden, " +
        $"document.getElementById('tab-{previous}').tabIndex])";

    /// <summary>The printer in every state of its own: the title's resource key and a status that leads to it.</summary>
    private static (string TitleKey, PrintBridgeRuntimeStatus Status)[] PrinterStates =>
    [
        ("Shell.Printing.Connecting.Title", Status(BridgeServerConnectionStatus.Disconnected)),
        ("Shell.Printing.Unreachable.Title", Status(BridgeServerConnectionStatus.Error, new PrintBridgeRuntimeIssue(PrintBridgeRuntimeIssueCode.ServerUnreachable))),
        ("Shell.Printing.Problem.Title", Status(BridgeServerConnectionStatus.Error, PrintBridgeRuntimeIssue.FromRaw("anything"))),
        ("Shell.Printing.Stopped.Title", Status(BridgeServerConnectionStatus.Stopped, isRunning: false)),
        ("Shell.Printing.NotConnected.Title", Status(BridgeServerConnectionStatus.NotConfigured, isRunning: false)),
        ("Shell.Printing.Reconnect.Title", Status(BridgeServerConnectionStatus.Error, new PrintBridgeRuntimeIssue(PrintBridgeRuntimeIssueCode.ReconnectRequired), isRunning: false)),
        ("RuntimeIssue.DisabledByAdmin.Title", Status(BridgeServerConnectionStatus.Error, new PrintBridgeRuntimeIssue(PrintBridgeRuntimeIssueCode.DisabledByAdmin))),
        ("RuntimeIssue.ServiceUnavailable.Title", Status(BridgeServerConnectionStatus.Error, new PrintBridgeRuntimeIssue(PrintBridgeRuntimeIssueCode.ServiceUnavailable))),
        ("Shell.Printing.PrinterNotChosen.Title", Status(printerName: string.Empty, printerHealth: PrinterHealthStatus.NotConfigured)),
        ("Shell.Printing.PrinterNotFound.Title", Status(printerName: LongPrinterName, printerHealth: PrinterHealthStatus.NotFound)),
        ("Shell.Printing.PrinterOffline.Title", Status(printerName: LongPrinterName, printerHealth: PrinterHealthStatus.Offline)),
        ("Shell.Printing.PrinterPaused.Title", Status(printerHealth: PrinterHealthStatus.Paused)),
        ("Shell.Printing.PrinterError.Title", Status(printerHealth: PrinterHealthStatus.Error)),
        ("Shell.Printing.TestMode.Title", Status(dryRun: true, lastReceipt: LongReceipt(LocalPrintJobStatus.Printed))),
        ("Shell.Printing.On.Title", Status(printerName: LongPrinterName, lastReceipt: LongReceipt(LocalPrintJobStatus.Printed)))
    ];

    private const string LongPrinterName = "EPSON TM-T88VII Receipt5 (Mutfak-Paket-Servis-Yazicisi-2)";

    /// <summary>A receipt with the longest codes the platforms and Wasla use.</summary>
    private static LocalPrintJobRecord LongReceipt(LocalPrintJobStatus status, string display = "1048312 · 10482213907 · 2K7X", int minutesAgo = 0) =>
        new()
        {
            JobId = Guid.NewGuid(),
            OrderDisplay = display,
            Platform = "TrendyolYemek",
            Status = status,
            CreatedAtUtc = DateTime.UtcNow.AddMinutes(-minutesAgo),
            PrintedAtUtc = status == LocalPrintJobStatus.Printed ? DateTime.UtcNow.AddMinutes(-minutesAgo) : null
        };

    private static async Task AssertNoHorizontalOverflowOnEveryTabAsync(CoreWebView2 core, string context)
    {
        foreach (var tab in new[] { "receipts", "settings" })
        {
            await EvalAsync(core, $"document.getElementById('tab-{tab}').click(); 'shown'");
            if (tab == "settings")
                await OpenAdvancedAsync(core);
            var offenders = await HorizontalOverflowOffendersAsync(core);
            Assert.True(offenders == "[]", $"{context}, {tab}: {offenders}");
        }
    }

    /// <summary>
    /// Content may wrap but never overflow the viewport. Only the codes in a row of the list may end in an ellipsis. In
    /// the header the logo and the sections do not overlap, and the logo stays inside its box.
    /// </summary>
    private static Task<string?> HorizontalOverflowOffendersAsync(CoreWebView2 core) =>
        EvalAsync(core, """
            (() => {
              const width = document.documentElement.clientWidth;
              const name = el => el.id || el.className || el.tagName;
              const box = el => el.getBoundingClientRect();
              const out = [];
              if (document.documentElement.scrollWidth > width) out.push('document');
              for (const el of document.querySelectorAll('#app *')) {
                if (el.closest('[hidden], .pb-visually-hidden, .pb-receipt-text')) continue;
                const r = box(el);
                if (r.width === 0 || r.height === 0) continue;
                if (r.right > width + 1 || r.left < -1) out.push(name(el));
              }

              const parts = [...document.querySelector('.pb-header').children];
              const overlaps = (a, b) => a.left < b.right - 0.5 && b.left < a.right - 0.5 && a.top < b.bottom - 0.5 && b.top < a.bottom - 0.5;
              parts.forEach((a, i) => parts.slice(i + 1).forEach(b => { if (overlaps(box(a), box(b))) out.push('overlap ' + name(a) + ' / ' + name(b)); }));
              const logo = box(document.querySelector('.pb-brand-logo'));
              const brand = box(document.querySelector('.pb-title'));
              if (logo.left < brand.left - 0.5 || logo.right > brand.right + 0.5) out.push('logo outside its box');

              // Texts on the paper keep clear of each other and inside it (a 1 px one is there only for screen readers);
              // the printer's title is never cut.
              const paper = document.getElementById('paper');
              if (paper.offsetParent !== null) {
                const sheet = box(paper);
                const texts = [...paper.querySelectorAll('.pb-sheet > *')].filter(el => box(el).width > 1 && el.textContent !== '');
                texts.forEach((a, i) => {
                  const r = box(a);
                  if (r.left < sheet.left - 0.5 || r.right > sheet.right + 0.5 || a.scrollWidth > a.clientWidth + 1) out.push('outside the paper: ' + name(a));
                  texts.slice(i + 1).forEach(b => { if (overlaps(r, box(b))) out.push('overlap on the paper: ' + name(a) + ' / ' + name(b)); });
                });
              }
              const title = document.getElementById('printing-title');
              if (title.offsetParent !== null && title.scrollWidth > title.clientWidth + 1) out.push('printer title cut');
              return JSON.stringify(out.slice(0, 8));
            })()
            """);

    /// <summary>
    /// A real key press through the browser input pipeline, not a synthetic DOM event. It waits until the page can
    /// take input first: Chromium drops input that arrives before a newly loaded page has been painted, and the press
    /// still reports success, so the key would be lost without any error.
    /// </summary>
    private static async Task PressAsync(CoreWebView2 core, string key)
    {
        await WaitUntilThePageTakesInputAsync(core);
        foreach (var type in new[] { "keyDown", "keyUp" })
        {
            await core.CallDevToolsProtocolMethodAsync(
                "Input.dispatchKeyEvent",
                JsonSerializer.Serialize(new { type, key, code = key, windowsVirtualKeyCode = VirtualKey(key) }));
        }
    }

    /// <summary>
    /// The page shows nothing until it has rendered the host's first snapshot (<c>aria-busy="true"</c> hides the app).
    /// Its first contentful paint therefore means that state is on screen and the page has been painted. A sent
    /// snapshot is not enough: the page may not have rendered or painted it yet. The page reports both itself.
    /// </summary>
    private static async Task WaitUntilThePageTakesInputAsync(CoreWebView2 core)
    {
        var state = await EvalAsync(core, """
            new Promise(resolve => {
              const app = document.getElementById('app');
              let painted = false;
              const rendered = new MutationObserver(() => check());
              const paints = new PerformanceObserver(list => {
                painted = painted || list.getEntries().some(entry => entry.name === 'first-contentful-paint');
                check();
              });
              function check() {
                if (!painted || app.getAttribute('aria-busy') !== 'false') return;
                rendered.disconnect();
                paints.disconnect();
                resolve('takes input');
              }
              rendered.observe(app, { attributes: true, attributeFilter: ['aria-busy'] });
              paints.observe({ type: 'paint', buffered: true });
            })
            """).WaitAsync(Timeout);
        Assert.Equal("takes input", state);
    }

    private static int VirtualKey(string key) => key switch
    {
        "Enter" => 0x0D,
        "Escape" => 0x1B,
        "ArrowLeft" => 0x25,
        "ArrowDown" => 0x28,
        "ArrowRight" => 0x27,
        "Home" => 0x24,
        "End" => 0x23,
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };

    private static Task EmulateAsync(CoreWebView2 core, string feature, string value) =>
        core.CallDevToolsProtocolMethodAsync(
            "Emulation.setEmulatedMedia",
            JsonSerializer.Serialize(new { features = new[] { new { name = feature, value } } }));

    [ThreadStatic]
    private static PrintBridgeCultureService? CurrentCultureService;

    /// <summary>The in-memory settings of the window under test; operational settings are saved under the test root.</summary>
    [ThreadStatic]
    private static PrintBridgeSettingsHolder? CurrentSettings;

    /// <summary>The update state of the window under test (WAS-63), and the setup it would start.</summary>
    [ThreadStatic]
    private static FakeUpdates? CurrentUpdates;

    /// <summary>The printer saves the page asked for, with their automatic-cut choice.</summary>
    [ThreadStatic]
    private static FakePrinterSettings? CurrentPrinterSettings;

    [ThreadStatic]
    private static FakeSetupLauncher? CurrentLauncher;

    [ThreadStatic]
    private static FakeSetupVerifier? CurrentVerifier;

    private Task RunShellAsync(Func<PrintBridgeShellForm, CoreWebView2, FakeStatusSource, Task> body, string savedToken = SentinelToken)
    {
        if (!new WebView2RuntimeProbe().Probe().IsAvailable)
            Assert.Skip("No usable WebView2 Runtime is installed on this machine.");

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var context = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            var loop = new ApplicationContext();
            context.Post(async _ =>
            {
                Exception? failure = null;
                try
                {
                    var culture = new PrintBridgeCultureService();
                    culture.Initialize(SupportedCultures.Turkish);
                    CurrentCultureService = culture;
                    var source = new FakeStatusSource();
                    var settings = ShellTestRig.NewSettings(savedToken);
                    CurrentSettings = settings;
                    source.Settings = settings;
                    var store = new PrintBridgeSettingsStore();
                    var localizer = new PrintBridgeLocalizer(culture);
                    var updates = new FakeUpdates(source);
                    CurrentUpdates = updates;
                    var launcher = new FakeSetupLauncher();
                    CurrentLauncher = launcher;
                    var verifier = new FakeSetupVerifier();
                    CurrentVerifier = verifier;
                    var printerSettings = new FakePrinterSettings();
                    CurrentPrinterSettings = printerSettings;
                    using var form = new PrintBridgeShellForm(
                        source,
                        settings,
                        new FakePrinterCatalog(),
                        printerSettings,
                        new EngineOperationalSettings(Wasla.PrintBridge.Tests.Service.TestEngineHost.Create(store, settings)),
                        new ShellConnectionSetup(source, settings, localizer, NullLogger.Instance, CancellationToken.None),
                        localizer,
                        culture,
                        new FakeLanguageSwitcher(culture),
                        "154.0.4258.53",
                        NullLogger.Instance,
                        updates,
                        launcher,
                        verifier)
                    {
                        StartPosition = FormStartPosition.Manual,
                        Location = new Point(-32000, -32000),
                        ShowInTaskbar = false
                    };
                    var unavailable = false;
                    form.ShellUnavailable += (_, _) => unavailable = true;

                    form.ShowShell();
                    await form.InitializationForTests!.WaitAsync(Timeout);
                    Assert.False(unavailable, "The shell reported that it could not start.");
                    var core = form.CoreWebView2ForTests ?? throw new InvalidOperationException("WebView2 did not initialize.");
                    await WaitUntilAsync(() => Task.FromResult(form.BridgeForTests.SentSnapshotCount >= 1));

                    await body(form, core, source);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                // The window is already disposed here, so whatever it writes while closing is saved before the test
                // is reported done; the data root also waits for this thread.
                loop.ExitThread();
                if (failure is null)
                    completion.TrySetResult();
                else
                    completion.TrySetException(failure);
            }, null);
            System.Windows.Forms.Application.Run(loop);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        _dataRoot.Track(thread);
        thread.Start();

        return completion.Task.WaitAsync(Timeout + Timeout);
    }

    private static async Task<string?> EvalAsync(CoreWebView2 core, string expression)
    {
        // DevTools evaluations bypass the page CSP for eval by default; opt out so the page policy applies.
        var request = JsonSerializer.Serialize(new { expression, awaitPromise = true, returnByValue = true, allowUnsafeEvalBlockedByCSP = false });
        var response = await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", request);
        using var document = JsonDocument.Parse(response);
        var result = document.RootElement.GetProperty("result");
        return result.TryGetProperty("value", out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText()
            : null;
    }

    /// <summary>
    /// Gives the window a size and waits until the page has it: the page learns of it a moment later, and what it shows next,
    /// such as how much of the receipt list it reads ahead, depends on the size.
    /// </summary>
    private static async Task ResizeAsync(Form form, CoreWebView2 core, Size size)
    {
        form.ClientSize = size;
        await WaitUntilAsync(async () =>
            await EvalAsync(core, $"String(Math.abs(innerWidth * devicePixelRatio - {form.ClientSize.Width}) <= 2 && Math.abs(innerHeight * devicePixelRatio - {form.ClientSize.Height}) <= 2)") == "true");
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition was not reached in time.");
            await Task.Delay(50);
        }
    }
}
