using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.PrintBridge.Configuration;
using Wasla.PrintBridge.Options;
using Wasla.PrintBridge.Services;

namespace Wasla.PrintBridge.Tests;

/// <summary>
/// WAS-135: the settings file and the in-memory settings hold exactly the Wasla connection, the Print Bridge settings and
/// the UI settings, and the bridge reads the tenant's name from the server's health response. Every path points at a
/// temporary data root; tokens are fake.
/// </summary>
[Collection(PrintBridgeDataRootCollection.Name)]
public sealed class PrintBridgeSettingsStoreTests : IDisposable
{
    private const string FakeToken = "test-token-not-a-real-credential";
    private const string ServerUrl = "https://panel.wasla.test";

    private static readonly string[] Sections = ["Wasla", "PrintBridge", "Ui"];

    private readonly IsolatedDataRoot _dataRoot = new("wasla-pb-settings-store-tests");

    public void Dispose() => _dataRoot.Dispose();

    [Fact]
    public void Saving_WritesExactlyTheWaslaPrintBridgeAndUiSections()
    {
        var store = new PrintBridgeSettingsStore();
        var document = store.Load();
        document.Wasla.ServerUrl = ServerUrl;
        document.Wasla.AgentToken = FakeToken;
        document.Ui.Language = "en-US";

        store.Save(document);

        var root = SavedRoot();
        Assert.Equal(Sections, root.Select(p => p.Key));
        Assert.Equal(ServerUrl, (string?)root["Wasla"]!["ServerUrl"]);
        Assert.Equal(FakeToken, (string?)root["Wasla"]!["AgentToken"]);
        Assert.Equal("en-US", (string?)root["Ui"]!["Language"]);
    }

    /// <summary>WAS-361: the choice is one value of the Ui section; a value this version does not know means Windows' setting.</summary>
    [Fact]
    public void SavingTheTheme_ChangesOnlyThatValue()
    {
        var store = new PrintBridgeSettingsStore();
        var document = store.Load();
        Assert.Equal(UiThemes.System, document.Ui.Theme);
        document.Wasla.ServerUrl = ServerUrl;
        document.Wasla.AgentToken = FakeToken;
        document.Ui.Language = "en-US";
        store.Save(document);
        var before = SavedRoot();

        store.SaveTheme(UiThemes.Dark);

        var after = SavedRoot();
        Assert.Equal("dark", (string?)after["Ui"]!["Theme"]);
        after["Ui"]!["Theme"] = "system";
        Assert.True(JsonNode.DeepEquals(before, after));
        Assert.Equal(UiThemes.Dark, new PrintBridgeSettingsStore().Load().Ui.Theme);
        Assert.Equal(UiThemes.System, UiThemes.Normalize("blue"));
    }

    [Fact]
    public void Loading_RestoresTheServerUrlAndTokenFromTheWaslaSection()
    {
        PrintBridgePaths.EnsureProgramDataDirectories();
        File.WriteAllText(PrintBridgePaths.ProgramDataConfigPath, $$"""
            {
              "Wasla": { "ServerUrl": " {{ServerUrl}}/ ", "AgentToken": " {{FakeToken}} " },
              "PrintBridge": { "PrinterName": "POS-58", "DryRun": true },
              "Ui": { "Language": "ar-SA" }
            }
            """);

        var document = new PrintBridgeSettingsStore().Load();

        Assert.Equal(ServerUrl, document.Wasla.ServerUrl);
        Assert.Equal(FakeToken, document.Wasla.AgentToken);
        Assert.Equal("POS-58", document.PrintBridge.PrinterName);
        Assert.Equal("ar-SA", document.Ui.Language);
    }

    /// <summary>
    /// A settings file another program holds for a moment (an antivirus scan, a backup) is not damaged: it keeps its name
    /// and its content, no defaults are used in its place, and it is read as before once it is free. A holder that allows
    /// deleting does not stop a rename, so <see cref="FileShare.Delete"/> is the case in which the file could be moved away.
    /// </summary>
    [Theory]
    [InlineData(FileShare.Delete)]
    [InlineData(FileShare.None)]
    public void ASettingsFileThatCannotBeReadNow_IsLeftInPlace_AndNeverReplacedByDefaults(FileShare heldWith)
    {
        var store = SavedConnectedSettings();
        var saved = File.ReadAllBytes(PrintBridgePaths.ProgramDataConfigPath);

        Exception? failure;
        using (new FileStream(PrintBridgePaths.ProgramDataConfigPath, FileMode.Open, FileAccess.Read, heldWith))
            failure = Record.Exception(() => store.Load());

        Assert.Equal(["appsettings.json"], SettingsFiles());
        Assert.Equal(saved, File.ReadAllBytes(PrintBridgePaths.ProgramDataConfigPath));
        Assert.IsType<IOException>(failure);
        Assert.Equal(FakeToken, store.Load().Wasla.AgentToken);
    }

    [Fact]
    public async Task ASettingsFileThatIsFreeAgainDuringTheRetries_IsReadAsItIs()
    {
        var store = SavedConnectedSettings();
        var attempts = PrintBridgeSettingsStore.ReadAttempts;
        // Far more attempts than the hold needs, so a slow computer cannot turn this into the case above.
        PrintBridgeSettingsStore.ReadAttempts = 600;
        try
        {
            Task<PrintBridgeSettingsStore.AppSettingsDocument> load;
            using (new FileStream(PrintBridgePaths.ProgramDataConfigPath, FileMode.Open, FileAccess.Read, FileShare.Delete))
            {
                load = Task.Run(store.Load, TestContext.Current.CancellationToken);
                await Task.Delay(200, TestContext.Current.CancellationToken);
                Assert.False(load.IsCompleted);
            }

            var document = await load.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.Equal((FakeToken, "POS-58", false), (document.Wasla.AgentToken, document.PrintBridge.PrinterName, document.PrintBridge.DryRun));
            Assert.Equal(["appsettings.json"], SettingsFiles());
        }
        finally
        {
            PrintBridgeSettingsStore.ReadAttempts = attempts;
        }
    }

    /// <summary>
    /// A service that ends in the middle of a save must find its settings at the next start. The one-step rename promises
    /// more: the file is there at every moment, also while other programs look at it or read it (an antivirus scan, a
    /// backup). Now and then Windows refuses that rename; the save in two steps that is used then is checked by the tests
    /// below, so a round with one is repeated here.
    /// </summary>
    [Fact]
    public async Task WhileTheSettingsAreSavedInOneStep_TheFileIsNeverMissing()
    {
        for (var round = 1; ; round++)
        {
            var twoStepsBefore = SafeFileReplace.TwoStepCount;
            var (saves, missing, incomplete) = await SaveWhileOthersLookAsync();
            Assert.Equal(["appsettings.json"], SettingsFiles());
            Assert.Equal(0, incomplete);
            Assert.True(saves >= 20, $"Only {saves} saves were made.");
            if (SafeFileReplace.TwoStepCount == twoStepsBefore)
            {
                Assert.Equal(0, missing);
                return;
            }

            Assert.True(round < 5, "Windows refused the one-step rename in every round.");
        }
    }

    private static async Task<(int Saves, int Missing, int Incomplete)> SaveWhileOthersLookAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = SavedConnectedSettings();
        var document = store.Load();
        var path = PrintBridgePaths.ProgramDataConfigPath;
        var saves = 0;
        var saving = Task.Run(
            () =>
            {
                // At most 5 seconds: on one or two cores the two loops below leave little time for saving.
                for (var clock = Stopwatch.StartNew(); saves < 400 && clock.Elapsed < TimeSpan.FromSeconds(5); saves++)
                    store.Save(document);
            },
            ct);

        var incomplete = 0;
        var reading = Task.Run(
            () =>
            {
                while (!saving.IsCompleted)
                {
                    if (!PrintBridgeSettingsStore.ReadText(path).Contains(FakeToken, StringComparison.Ordinal))
                        incomplete++;
                    Thread.Yield();
                }
            },
            ct);

        var missing = 0;
        while (!saving.IsCompleted)
        {
            try
            {
                File.GetAttributes(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not File.Exists: it also answers "no" for a file that is there but was refused for a moment.
                if (ex is FileNotFoundException)
                    missing++;
            }

            Thread.Yield();
        }

        await saving;
        await reading;
        return (saves, missing, incomplete);
    }

    [Fact]
    public void WhenWindowsRefusesTheOneStepRename_TheSettingsAreStillSaved_AndNoCopyIsLeft()
    {
        var store = SavedConnectedSettings();
        var document = store.Load();
        document.PrintBridge.PrinterName = "POS-80";
        SafeFileReplace.RenameForTests = (_, _) => 5;
        try
        {
            store.Save(document);
        }
        finally
        {
            SafeFileReplace.RenameForTests = null;
        }

        Assert.Equal(["appsettings.json"], SettingsFiles());
        var saved = store.Load();
        Assert.Equal(("POS-80", FakeToken), (saved.PrintBridge.PrinterName, saved.Wasla.AgentToken));
    }

    /// <summary>What a service that ends between the two steps of <c>File.Replace</c> leaves behind.</summary>
    [Fact]
    public void AStartAfterASaveThatWasInterruptedBetweenItsTwoSteps_UsesThePreviousSettings()
    {
        SavedConnectedSettings();
        var path = PrintBridgePaths.ProgramDataConfigPath;
        File.Move(path, SafeFileReplace.PreviousPath(path));

        var document = new PrintBridgeSettingsStore().Load();

        Assert.Equal((FakeToken, "POS-58", false), (document.Wasla.AgentToken, document.PrintBridge.PrinterName, document.PrintBridge.DryRun));
        Assert.Equal(["appsettings.json"], SettingsFiles());
    }

    [Fact]
    public void ACopyLeftBesideTheSettings_IsDeletedAtTheNextStart_AndNeverUsed()
    {
        SavedConnectedSettings();
        var path = PrintBridgePaths.ProgramDataConfigPath;
        File.WriteAllText(SafeFileReplace.PreviousPath(path), "{ \"Wasla\": { \"AgentToken\": \"an-older-fake-token\" } }");

        Assert.Equal(FakeToken, new PrintBridgeSettingsStore().Load().Wasla.AgentToken);
        Assert.Equal(["appsettings.json"], SettingsFiles());
    }

    /// <summary>Programs that read a file often allow it to be replaced meanwhile; the save then goes through.</summary>
    [Fact]
    public void ASettingsFileHeldByAReaderThatAllowsReplacing_IsStillSaved()
    {
        var store = SavedConnectedSettings();
        var document = store.Load();
        document.PrintBridge.PrinterName = "POS-80";

        using (new FileStream(PrintBridgePaths.ProgramDataConfigPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            store.Save(document);

        var saved = store.Load();
        Assert.Equal(("POS-80", FakeToken), (saved.PrintBridge.PrinterName, saved.Wasla.AgentToken));
        Assert.Equal(["appsettings.json"], SettingsFiles());
    }

    [Fact]
    public void ASettingsFileHeldByAReaderThatForbidsReplacing_MakesTheSaveFail_AndStaysAsItIs()
    {
        var store = SavedConnectedSettings();
        var document = store.Load();
        var saved = File.ReadAllBytes(PrintBridgePaths.ProgramDataConfigPath);
        document.PrintBridge.PrinterName = "POS-80";

        using (new FileStream(PrintBridgePaths.ProgramDataConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<IOException>(() => store.Save(document));

        Assert.Equal(saved, File.ReadAllBytes(PrintBridgePaths.ProgramDataConfigPath));
        Assert.Equal(["appsettings.json"], SettingsFiles());
    }

    [Fact]
    public void InvalidContent_IsSetAside_AndTheDefaultsAreUsed()
    {
        const string damaged = "{ \"Wasla\": { \"ServerUrl\": ";
        PrintBridgePaths.EnsureProgramDataDirectories();
        File.WriteAllText(PrintBridgePaths.ProgramDataConfigPath, damaged);

        var document = new PrintBridgeSettingsStore().Load();

        Assert.Equal(string.Empty, document.Wasla.AgentToken);
        Assert.True(document.PrintBridge.DryRun);
        var setAside = Assert.Single(SettingsFiles());
        Assert.StartsWith("appsettings.json.corrupt-", setAside, StringComparison.Ordinal);
        Assert.Equal(damaged, File.ReadAllText(Path.Combine(PrintBridgePaths.ProgramDataRoot, setAside!)));
    }

    [Fact]
    public void FirstRun_SeedsTheSettingsFromTheShippedSample_WithExactlyTheApprovedSections()
    {
        // The sample ships next to Wasla.PrintBridge.exe and is copied next to this test assembly.
        var sample = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        Assert.Equal(Sections, ParseRoot(File.ReadAllText(sample)).Select(p => p.Key));
        Assert.False(File.Exists(PrintBridgePaths.ProgramDataConfigPath));

        var store = new PrintBridgeSettingsStore();
        store.SeedProgramDataConfigIfMissing();

        Assert.Equal(Sections, SavedRoot().Select(p => p.Key));
        var seeded = store.Load();
        Assert.Equal(WaslaOptions.DefaultServerUrl, seeded.Wasla.ServerUrl);
        Assert.Equal(string.Empty, seeded.Wasla.AgentToken);
        // Values that differ from the built-in defaults prove the sample, not the defaults, was used.
        Assert.False(seeded.PrintBridge.DryRun);
        Assert.Equal(
            (5, 1, 15, 3),
            (seeded.PrintBridge.IdlePollIntervalSeconds, seeded.PrintBridge.BusyPollIntervalSeconds,
                seeded.PrintBridge.ErrorPollIntervalSeconds, seeded.PrintBridge.MaxJobsPerPoll));
        Assert.True(Guid.TryParse(seeded.PrintBridge.InstallationId, out _));
    }

    [Fact]
    public void SettingsDocumentAndHolder_ExposeExactlyTheConnectionBridgeAndUiSettings()
    {
        Assert.Equal(
            [("Wasla", typeof(WaslaOptions)), ("PrintBridge", typeof(PrintBridgeOptions)), ("Ui", typeof(UiOptions))],
            PublicProperties(typeof(PrintBridgeSettingsStore.AppSettingsDocument)));
        Assert.Equal(
            ["Wasla", "PrintBridge", "Ui"],
            [WaslaOptions.SectionName, PrintBridgeOptions.SectionName, UiOptions.SectionName]);

        // WAS-61: the holder is also the engine's settings view for clients, which never includes the token.
        Assert.Equal(
            [
                ("Connection", typeof(WaslaOptions)),
                ("Bridge", typeof(PrintBridgeOptions)),
                ("Ui", typeof(UiOptions)),
                ("HasSavedToken", typeof(bool)),
                ("IsPrinterUsable", typeof(bool))
            ],
            PublicProperties(typeof(PrintBridgeSettingsHolder)));

        var snapshot = typeof(PrintBridgeSettingsHolder).GetMethod(nameof(PrintBridgeSettingsHolder.Snapshot))!;
        Assert.Equal(typeof((WaslaOptions, PrintBridgeOptions, UiOptions)), snapshot.ReturnType);
        Assert.Equal(
            ["Connection", "Bridge", "Ui"],
            snapshot.ReturnParameter.GetCustomAttribute<TupleElementNamesAttribute>()!.TransformNames);

        var replace = typeof(PrintBridgeSettingsHolder).GetMethod(nameof(PrintBridgeSettingsHolder.Replace))!;
        Assert.Equal(["connection", "bridge", "ui"], replace.GetParameters().Select(p => p.Name));
    }

    [Fact]
    public void TheLogFile_IsTheDailyWaslaPrintBridgeLog_InTheLogFolder()
    {
        Assert.Equal(PrintBridgePaths.ProgramDataLogDirectory, Path.GetDirectoryName(PrintBridgeAppServices.LogFilePath));
        Assert.Equal("wasla-print-bridge-.log", Path.GetFileName(PrintBridgeAppServices.LogFilePath));
    }

    [Fact]
    public async Task HealthCheck_ReadsTheTenantNameThatTheServerSends()
    {
        // The server's serialized health response (its property set is checked in Wasla.UnitTests).
        const string json = """
            {"success":true,"tenantName":"Lokanta Wasla","deviceName":"Kasa 1","serverTimeUtc":"2026-10-19T12:00:00Z","machineName":"KASA-PC","installationId":"4b6f0c8e-1f8a-4f5e-9d9e-0f3a9c000001"}
            """;
        using var handler = new HealthHandler(json);
        using var http = new HttpClient(handler, disposeHandler: false);
        var client = new WaslaPrintBridgeClient(
            http,
            new PrintBridgeSettingsHolder(),
            new PrintBridgeSetupHttpClientFactory(handler),
            NullLogger<WaslaPrintBridgeClient>.Instance,
            "1.0.0.0");

        var health = await client.TestHealthAsync(
            new WaslaOptions { ServerUrl = ServerUrl, AgentToken = FakeToken },
            TestContext.Current.CancellationToken);

        Assert.Equal("Lokanta Wasla", health.TenantName);
        Assert.Equal("Kasa 1", health.DeviceName);
        Assert.Equal("KASA-PC", health.MachineName);
        Assert.Equal(
            ["TenantName", "DeviceName", "ServerTimeUtc", "MachineName"],
            typeof(WaslaPrintBridgeClient.PrintBridgeHealthResult).GetProperties().Select(p => p.Name));
    }

    private static PrintBridgeSettingsStore SavedConnectedSettings()
    {
        var store = new PrintBridgeSettingsStore();
        var document = store.Load();
        document.Wasla.ServerUrl = ServerUrl;
        document.Wasla.AgentToken = FakeToken;
        document.PrintBridge.PrinterName = "POS-58";
        document.PrintBridge.DryRun = false;
        store.Save(document);
        return store;
    }

    /// <summary>The settings file and whatever was made from it (a set-aside copy, a temporary file).</summary>
    private static IEnumerable<string?> SettingsFiles() =>
        Directory.GetFiles(PrintBridgePaths.ProgramDataRoot, "*appsettings.json*").Select(Path.GetFileName);

    private static JsonObject SavedRoot() => ParseRoot(File.ReadAllText(PrintBridgePaths.ProgramDataConfigPath));

    private static JsonObject ParseRoot(string json) => JsonNode.Parse(json)!.AsObject();

    private static IEnumerable<(string Name, Type Type)> PublicProperties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .OrderBy(p => p.MetadataToken)
            .Select(p => (p.Name, p.PropertyType));

    private sealed class HealthHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal($"{ServerUrl}/api/print-bridge/health", request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }
}
