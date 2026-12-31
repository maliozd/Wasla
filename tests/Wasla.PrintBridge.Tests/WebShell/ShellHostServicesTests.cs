using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.PrintBridge.Configuration;
using Wasla.PrintBridge.Hosting;
using Wasla.PrintBridge.Options;
using Wasla.PrintBridge.Printing;
using Wasla.PrintBridge.Services;
using Wasla.PrintBridge.Setup;
using Wasla.PrintBridge.WebShell;

namespace Wasla.PrintBridge.Tests.WebShell;

/// <summary>
/// Printer persistence, printer discovery and the log folder, against an isolated temporary data root. WAS-61: the app
/// saves through the engine, which the service runs (<see cref="PrintBridgeEngineHost"/>); these tests run that engine host
/// in-process with a fixed printer list.
/// </summary>
[Collection(PrintBridgeDataRootCollection.Name)]
public sealed class ShellHostServicesTests : IDisposable
{
    private const string FakeToken = "test-token-not-a-real-credential";

    private readonly IsolatedDataRoot _dataRoot = new("wasla-pb-shell-host-tests");

    public void Dispose() => _dataRoot.Dispose();

    [Fact]
    public async Task SavingAPrinter_PersistsOnlyThePrinterAndKeepsEveryOtherSetting()
    {
        var (store, holder) = Configured();
        var before = holder.Bridge;

        var errorKey = await Engine(store, holder).SavePrinterAsync(" Microsoft Print to PDF ", autoCut: false, receiptForm: null, TestContext.Current.CancellationToken);

        Assert.Null(errorKey);
        var saved = store.Load();
        Assert.Equal("Microsoft Print to PDF", saved.PrintBridge.PrinterName);
        Assert.Equal("WindowsPrinter", saved.PrintBridge.PrinterMode);
        Assert.Equal(FakeToken, saved.Wasla.AgentToken);
        Assert.Equal("http://print-bridge.test", saved.Wasla.ServerUrl);
        Assert.True(saved.PrintBridge.DryRun);
        Assert.Equal(7, saved.PrintBridge.IdlePollIntervalSeconds);
        Assert.Equal(2, saved.PrintBridge.BusyPollIntervalSeconds);
        Assert.Equal(20, saved.PrintBridge.ErrorPollIntervalSeconds);
        Assert.Equal(before.InstallationId, saved.PrintBridge.InstallationId);
        Assert.Equal("Kasa 1", saved.PrintBridge.DisplayName);
        Assert.Equal("ar-SA", saved.Ui.Language);

        // The running engine sees the new printer through a new options object; a job that already captured the
        // previous options keeps printing to the printer it was claimed for.
        Assert.Equal("Microsoft Print to PDF", holder.Bridge.PrinterName);
        Assert.NotSame(before, holder.Bridge);
        Assert.Equal("POS-58", before.PrinterName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"\\print-server\POS-58")]
    public async Task BlankOrUnknownPrinter_IsRejectedAndNothingIsWritten(string name)
    {
        var (store, holder) = Configured();
        var fileBefore = File.ReadAllText(PrintBridgePaths.ProgramDataConfigPath);

        var errorKey = await Engine(store, holder).SavePrinterAsync(name, autoCut: false, receiptForm: null, TestContext.Current.CancellationToken);

        // Only a printer the engine itself lists can be saved.
        Assert.Equal("Shell.Printer.NotInstalled", errorKey);
        Assert.Equal(fileBefore, File.ReadAllText(PrintBridgePaths.ProgramDataConfigPath));
        Assert.Equal("POS-58", holder.Bridge.PrinterName);
    }

    [Fact]
    public async Task InvalidExistingAdvancedSettings_BlockTheSaveInsteadOfBeingRewritten()
    {
        var (store, holder) = Configured(idlePoll: 0);

        var errorKey = await Engine(store, holder).SavePrinterAsync("Microsoft Print to PDF", autoCut: false, receiptForm: null, TestContext.Current.CancellationToken);

        Assert.Equal("Validation.InvalidPollingIntervals", errorKey);
        Assert.Equal("POS-58", store.Load().PrintBridge.PrinterName);
    }

    [Fact]
    public async Task SettingsFileFromAnEarlierVersion_StillLoadsAndKeepsItsValuesWhenThePrinterChanges()
    {
        // The shape written before the WebView2 app existed: no new sections or fields are required.
        PrintBridgePaths.EnsureProgramDataDirectories();
        File.WriteAllText(PrintBridgePaths.ProgramDataConfigPath, """
            {
              "Wasla": { "ServerUrl": "http://print-bridge.test/", "AgentToken": "test-token-not-a-real-credential" },
              "PrintBridge": { "PrinterName": "POS-58", "DryRun": true, "BridgeName": "Kasa 1" },
              "Ui": { "Language": "ru-RU" }
            }
            """);
        var store = new PrintBridgeSettingsStore();
        var document = store.Load();
        var holder = new PrintBridgeSettingsHolder();
        holder.Replace(document.Wasla, document.PrintBridge, document.Ui);

        Assert.Null(await Engine(store, holder).SavePrinterAsync("Microsoft Print to PDF", autoCut: false, receiptForm: null, TestContext.Current.CancellationToken));

        var root = JsonNode.Parse(File.ReadAllText(PrintBridgePaths.ProgramDataConfigPath))!.AsObject();
        Assert.Equal(["Wasla", "PrintBridge", "Ui"], root.Select(p => p.Key));
        var saved = store.Load();
        Assert.Equal("Microsoft Print to PDF", saved.PrintBridge.PrinterName);
        Assert.Equal(FakeToken, saved.Wasla.AgentToken);
        Assert.Equal("http://print-bridge.test", saved.Wasla.ServerUrl);
        Assert.Equal("Kasa 1", saved.PrintBridge.DisplayName);
        Assert.True(saved.PrintBridge.DryRun);
        Assert.Equal("ru-RU", saved.Ui.Language);
    }

    [Fact]
    public async Task PrinterCatalog_ListsTheEnginesPrintersOnceEach_InAStableOrder()
    {
        var engine = new FakeStatusSource();
        engine.Printers.Clear();
        engine.Printers.AddRange(["POS-58", "", "  ", "Microsoft Print to PDF", "pos-58", "Kitchen"]);
        var catalog = new EnginePrinterCatalog(engine);

        Assert.False(catalog.HasDiscovered);
        Assert.Empty(catalog.Installed);
        Assert.False(catalog.IsInstalled("POS-58"));

        var listed = await catalog.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.True(catalog.HasDiscovered);
        Assert.Equal(1, engine.ListPrintersCalls);
        Assert.Equal(3, listed.Count);
        Assert.Equal(listed, catalog.Installed);
        Assert.Equal(listed.Order(StringComparer.CurrentCultureIgnoreCase), listed);
        Assert.True(catalog.IsInstalled("pos-58"));
        Assert.False(catalog.IsInstalled("POS-5"));
        Assert.False(catalog.IsInstalled(@"\\print-server\POS-58"));
    }

    [Fact]
    public void LogFolder_IsTheKnownProgramDataFolder_AndTakesNoPath()
    {
        Assert.Equal(PrintBridgePaths.ProgramDataLogDirectory, ShellLogFolder.Path);
        Assert.StartsWith(_dataRoot.Path, ShellLogFolder.Path, StringComparison.OrdinalIgnoreCase);

        var methods = typeof(ShellLogFolder).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
        Assert.All(methods.Where(m => !m.IsSpecialName), m => Assert.Empty(m.GetParameters()));
        Assert.Null(typeof(ShellLogFolder).GetProperty(nameof(ShellLogFolder.Path))!.SetMethod);
    }

    [Fact]
    public void NativeActions_TakeNothingFromThePage()
    {
        // No path, URL, token or file name can travel from the renderer into a privileged action, and the
        // connection dialog returns only a result with a localized message. The update confirmation (WAS-63) names two
        // versions, which come from the host's last check and the service; the page's update.start carries only a request id.
        Assert.All(
            typeof(IShellNativeActions).GetMethods().Where(m => m.Name != nameof(IShellNativeActions.ConfirmUpdateAsync)),
            m => Assert.Empty(m.GetParameters()));
        Assert.Equal(
            [("installedVersion", typeof(string)), ("newVersion", typeof(string))],
            typeof(IShellNativeActions).GetMethod(nameof(IShellNativeActions.ConfirmUpdateAsync))!.GetParameters().Select(p => (p.Name!, p.ParameterType)));
        Assert.Equal(["requestId"], ShellMessageContract.Commands[ShellMessageContract.UpdateStart].Fields.Select(f => f.Name));
        Assert.Equal(
            ["ConfirmConnectionResetAsync", "ConfirmEnableTestModeAsync", "ConfirmUpdateAsync", "OpenLogFolder", "RunConnectionSetupAsync"],
            typeof(IShellNativeActions).GetMethods().Select(m => m.Name).Order());
        Assert.Equal(
            ["Field", "IsConnected", "Message", "Outcome"],
            typeof(ShellConnectionSetupResult).GetProperties().Select(p => p.Name).Where(n => n != "EqualityContract").Order());
    }

    [Fact]
    public async Task SavingOperationalSettings_ChangesOnlyTestModeAndThePollIntervals()
    {
        var (store, holder) = Configured();
        var before = holder.Bridge;

        var errorKey = await Engine(store, holder).SaveOperationalSettingsAsync(
            new PrintBridgeOperationalSettings(false, 30, 3, 60),
            TestContext.Current.CancellationToken);

        Assert.Null(errorKey);
        var saved = store.Load();
        Assert.False(saved.PrintBridge.DryRun);
        Assert.Equal(30, saved.PrintBridge.IdlePollIntervalSeconds);
        Assert.Equal(3, saved.PrintBridge.BusyPollIntervalSeconds);
        Assert.Equal(60, saved.PrintBridge.ErrorPollIntervalSeconds);
        Assert.Equal(3, saved.PrintBridge.MaxJobsPerPoll);
        Assert.Equal("POS-58", saved.PrintBridge.PrinterName);
        Assert.Equal(FakeToken, saved.Wasla.AgentToken);
        Assert.Equal("http://print-bridge.test", saved.Wasla.ServerUrl);
        Assert.Equal(before.InstallationId, saved.PrintBridge.InstallationId);
        Assert.Equal("Kasa 1", saved.PrintBridge.DisplayName);
        Assert.Equal("ar-SA", saved.Ui.Language);

        // The engine reads these for every poll and job: the in-memory settings are the saved ones at once.
        Assert.Equal(30, holder.Bridge.IdlePollIntervalSeconds);
        Assert.False(holder.Bridge.DryRun);
        Assert.NotSame(before, holder.Bridge);
    }

    [Theory]
    [InlineData(0, 1, 15)]
    [InlineData(301, 1, 15)]
    [InlineData(5, 0, 15)]
    [InlineData(5, 61, 15)]
    [InlineData(5, 1, 0)]
    [InlineData(5, 1, 301)]
    public async Task OutOfRangeOperationalSettings_AreRejected_AndNothingIsWritten(int idle, int busy, int error)
    {
        var (store, holder) = Configured();
        var fileBefore = File.ReadAllBytes(PrintBridgePaths.ProgramDataConfigPath);
        var bridgeBefore = holder.Bridge;

        var errorKey = await Engine(store, holder).SaveOperationalSettingsAsync(
            new PrintBridgeOperationalSettings(false, idle, busy, error),
            TestContext.Current.CancellationToken);

        Assert.Equal("Validation.InvalidPollingIntervals", errorKey);
        Assert.Equal(fileBefore, File.ReadAllBytes(PrintBridgePaths.ProgramDataConfigPath));
        Assert.Same(bridgeBefore, holder.Bridge);
    }

    [Fact]
    public async Task OperationalSettings_ThatCannotBeWritten_LeaveTheEngineOnTheOldValues()
    {
        var (store, holder) = Configured();
        var bridgeBefore = holder.Bridge;
        File.SetAttributes(PrintBridgePaths.ProgramDataConfigPath, FileAttributes.ReadOnly);
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() =>
                Engine(store, holder).SaveOperationalSettingsAsync(new PrintBridgeOperationalSettings(false, 30, 3, 60), CancellationToken.None));
        }
        finally
        {
            File.SetAttributes(PrintBridgePaths.ProgramDataConfigPath, FileAttributes.Normal);
        }

        Assert.Same(bridgeBefore, holder.Bridge);
        Assert.Equal(7, store.Load().PrintBridge.IdlePollIntervalSeconds);
    }

    /// <summary>The service's engine over these settings; it lists exactly two printers.</summary>
    [Fact]
    public async Task AutoCut_IsOffByDefault_AndIsSavedForTheSavedPrinterOnly()
    {
        var (store, holder) = Configured();
        Assert.Equal(string.Empty, holder.Bridge.AutoCutPrinterName);
        Assert.False(Wasla.PrintBridge.Ipc.PrintBridgeIpcMapping.ToWire(holder).AutoCut);

        Assert.Null(await Engine(store, holder).SavePrinterAsync("POS-58", autoCut: true, receiptForm: null, TestContext.Current.CancellationToken));

        var saved = store.Load();
        Assert.Equal("POS-58", saved.PrintBridge.PrinterName);
        Assert.Equal("POS-58", saved.PrintBridge.AutoCutPrinterName);
        Assert.True(holder.Bridge.CutsAfterEachCopy("POS-58"));
        Assert.False(holder.Bridge.CutsAfterEachCopy("Microsoft Print to PDF"));
        // What the service tells the app about the saved printer.
        Assert.True(Wasla.PrintBridge.Ipc.PrintBridgeIpcMapping.ToWire(holder).AutoCut);
    }

    [Fact]
    public async Task ChangingThePrinter_DoesNotCarryTheOldPrintersAutoCutOver()
    {
        var (store, holder) = Configured();
        var engine = Engine(store, holder);
        Assert.Null(await engine.SavePrinterAsync("POS-58", autoCut: true, receiptForm: null, TestContext.Current.CancellationToken));

        Assert.Null(await engine.SavePrinterAsync("Microsoft Print to PDF", autoCut: false, receiptForm: null, TestContext.Current.CancellationToken));

        var saved = store.Load();
        Assert.Equal("Microsoft Print to PDF", saved.PrintBridge.PrinterName);
        Assert.Equal(string.Empty, saved.PrintBridge.AutoCutPrinterName);
        Assert.False(holder.Bridge.CutsAfterEachCopy("Microsoft Print to PDF"));
        Assert.False(Wasla.PrintBridge.Ipc.PrintBridgeIpcMapping.ToWire(holder).AutoCut);
    }

    [Fact]
    public async Task TurningAutoCutOff_KeepsThePrinter_AndStopsCutting()
    {
        var (store, holder) = Configured();
        var engine = Engine(store, holder);
        Assert.Null(await engine.SavePrinterAsync("POS-58", autoCut: true, receiptForm: null, TestContext.Current.CancellationToken));

        Assert.Null(await engine.SavePrinterAsync("POS-58", autoCut: false, receiptForm: null, TestContext.Current.CancellationToken));

        var saved = store.Load();
        Assert.Equal("POS-58", saved.PrintBridge.PrinterName);
        Assert.Equal(string.Empty, saved.PrintBridge.AutoCutPrinterName);
        Assert.False(holder.Bridge.CutsAfterEachCopy("POS-58"));
    }

    [Fact]
    public async Task APrinterWindowsDoesNotList_SavesNeitherThePrinterNorItsAutoCut()
    {
        var (store, holder) = Configured();

        var errorKey = await Engine(store, holder).SavePrinterAsync("Receipt Printer (absent)", autoCut: true, receiptForm: null, TestContext.Current.CancellationToken);

        Assert.Equal("Shell.Printer.NotInstalled", errorKey);
        Assert.Equal(string.Empty, store.Load().PrintBridge.AutoCutPrinterName);
        Assert.Equal("POS-58", holder.Bridge.PrinterName);
    }

    [Fact]
    public void AnAutoCutLeftForAnotherQueue_ReadsAsOffForTheSavedPrinter()
    {
        // For example after a hand edit of the settings file: the choice names a queue that is not the saved printer.
        var (store, _) = Configured();
        var document = store.Load();
        document.PrintBridge.AutoCutPrinterName = "Microsoft Print to PDF";
        var holder = new PrintBridgeSettingsHolder();
        holder.Replace(document.Wasla, document.PrintBridge, document.Ui);

        Assert.False(holder.Bridge.CutsAfterEachCopy(holder.Bridge.PrinterName));
        Assert.False(Wasla.PrintBridge.Ipc.PrintBridgeIpcMapping.ToWire(holder).AutoCut);
    }

    /// <summary>WAS-332: a form belongs to one printer, stays until another is chosen, and does not go over to another printer.</summary>
    [Fact]
    public async Task TheReceiptsForm_IsSavedForItsPrinterOnly_AndKeptBySavesThatDoNotMentionIt()
    {
        var (store, holder) = Configured();
        var engine = Engine(store, holder);
        Assert.Null(holder.Bridge.ReceiptFormFor("POS-58"));
        Assert.Null(Wasla.PrintBridge.Ipc.PrintBridgeIpcMapping.ToWire(holder).ReceiptForm);

        Assert.Null(await engine.SavePrinterAsync("POS-58", autoCut: false, receiptForm: "58mm", TestContext.Current.CancellationToken));
        Assert.Null(await engine.SavePrinterAsync("POS-58", autoCut: true, receiptForm: null, TestContext.Current.CancellationToken));

        Assert.Equal(("POS-58", "58mm"), (store.Load().PrintBridge.ReceiptFormPrinterName, store.Load().PrintBridge.ReceiptForm));
        Assert.Equal("58mm", Wasla.PrintBridge.Ipc.PrintBridgeIpcMapping.ToWire(holder).ReceiptForm);
        Assert.Null(holder.Bridge.ReceiptFormFor("Microsoft Print to PDF"));

        Assert.Null(await engine.SavePrinterAsync("Microsoft Print to PDF", autoCut: false, receiptForm: null, TestContext.Current.CancellationToken));

        Assert.Equal((string.Empty, string.Empty), (store.Load().PrintBridge.ReceiptFormPrinterName, store.Load().PrintBridge.ReceiptForm));
        Assert.Null(Wasla.PrintBridge.Ipc.PrintBridgeIpcMapping.ToWire(holder).ReceiptForm);
    }

    /// <summary>"Plain text" chosen for one printer is still there after another printer was used, also after a restart.</summary>
    [Fact]
    public async Task GoingBackToAPrinter_FindsItsReceiptsFormAgain()
    {
        const string kitchen = "Microsoft Print to PDF";
        var ct = TestContext.Current.CancellationToken;
        var (store, holder) = Configured();
        Assert.Null(await Engine(store, holder).SavePrinterAsync("POS-58", autoCut: false, receiptForm: "text", ct));
        Assert.Null(await Engine(store, holder).SavePrinterAsync(kitchen, autoCut: false, receiptForm: "80mm", ct));

        var afterRestart = new PrintBridgeSettingsHolder();
        var saved = store.Load();
        afterRestart.Replace(saved.Wasla, saved.PrintBridge, saved.Ui);
        Assert.Equal(("text", "80mm"), (afterRestart.Bridge.ReceiptFormFor("pos-58"), afterRestart.Bridge.ReceiptFormFor(kitchen)));
        // What the app learns, so it does not ask the driver and overwrite the choice.
        Assert.Equal([new PrinterReceiptForm("POS-58", "text")], Wasla.PrintBridge.Ipc.PrintBridgeIpcMapping.ToWire(afterRestart).OtherReceiptForms);

        Assert.Null(await Engine(store, afterRestart).SavePrinterAsync("POS-58", autoCut: false, receiptForm: null, ct));

        Assert.Equal("text", Wasla.PrintBridge.Ipc.PrintBridgeIpcMapping.ToWire(afterRestart).ReceiptForm);
        Assert.Equal([new PrinterReceiptForm(kitchen, "80mm")], store.Load().PrintBridge.OtherReceiptForms);

        Assert.Null(await Engine(store, afterRestart).SavePrinterAsync("POS-58", autoCut: false, receiptForm: "58mm", ct));
        Assert.Null(await Engine(store, afterRestart).SavePrinterAsync(kitchen, autoCut: false, receiptForm: null, ct));

        Assert.Equal([new PrinterReceiptForm("POS-58", "58mm")], store.Load().PrintBridge.OtherReceiptForms);
        Assert.Equal("80mm", afterRestart.Bridge.ReceiptFormFor(kitchen));
    }

    /// <summary>Files written before printers kept their forms, and files somebody edited by hand.</summary>
    [Theory]
    [InlineData("""{ "PrinterName": "POS-58", "ReceiptForm": "text", "ReceiptFormPrinterName": "POS-58" }""", "text")]
    [InlineData("""{ "PrinterName": "POS-58" }""", null)]
    [InlineData("""{ "PrinterName": "POS-58", "OtherReceiptForms": null }""", null)]
    [InlineData("""{ "PrinterName": "POS-58", "OtherReceiptForms": [null, { "PrinterName": null, "Form": "80mm" }, { "PrinterName": "POS-58", "Form": "A4" }] }""", null)]
    [InlineData("""{ "PrinterName": "POS-58", "ReceiptForm": null, "ReceiptFormPrinterName": null, "OtherReceiptForms": [{ "PrinterName": " pos-58 ", "Form": "58mm" }] }""", "58mm")]
    public async Task ASettingsFileOfAnyKind_GivesTheFormItNames(string printBridge, string? form)
    {
        PrintBridgePaths.EnsureProgramDataDirectories();
        File.WriteAllText(PrintBridgePaths.ProgramDataConfigPath, $$"""{ "Wasla": { "ServerUrl": "http://print-bridge.test", "AgentToken": "{{FakeToken}}" }, "PrintBridge": {{printBridge}} }""");
        var store = new PrintBridgeSettingsStore();
        var document = store.Load();
        var holder = new PrintBridgeSettingsHolder();
        holder.Replace(document.Wasla, document.PrintBridge, document.Ui);

        Assert.Equal(form, holder.Bridge.ReceiptFormFor("POS-58"));
        Assert.Equal(form, Wasla.PrintBridge.Ipc.PrintBridgeIpcMapping.ToWire(holder).ReceiptForm);

        Assert.Null(await Engine(store, holder).SavePrinterAsync("Microsoft Print to PDF", autoCut: false, receiptForm: "80mm", TestContext.Current.CancellationToken));

        Assert.Equal(form, store.Load().PrintBridge.ReceiptFormFor("POS-58"));
    }

    private static PrintBridgeEngineHost Engine(PrintBridgeSettingsStore store, PrintBridgeSettingsHolder holder) =>
        Wasla.PrintBridge.Tests.Service.TestEngineHost.Create(store, holder);

    private static (PrintBridgeSettingsStore Store, PrintBridgeSettingsHolder Holder) Configured(int idlePoll = 7)
    {
        var store = new PrintBridgeSettingsStore();
        var document = store.Load();
        document.Wasla.ServerUrl = "http://print-bridge.test";
        document.Wasla.AgentToken = FakeToken;
        document.PrintBridge.PrinterName = "POS-58";
        document.PrintBridge.DisplayName = "Kasa 1";
        document.PrintBridge.DryRun = true;
        document.PrintBridge.IdlePollIntervalSeconds = idlePoll;
        document.PrintBridge.BusyPollIntervalSeconds = 2;
        document.PrintBridge.ErrorPollIntervalSeconds = 20;
        document.Ui.Language = "ar-SA";
        store.Save(document);

        var holder = new PrintBridgeSettingsHolder();
        holder.Replace(document.Wasla, document.PrintBridge, document.Ui);
        return (store, holder);
    }
}
