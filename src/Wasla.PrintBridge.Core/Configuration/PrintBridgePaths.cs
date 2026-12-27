namespace Wasla.PrintBridge.Configuration;

/// <summary>
/// Canonical ProgramData paths for Print Bridge runtime config and logs.
/// Tenant-specific values must not be stored under Program Files or in the repo.
/// </summary>
public static class PrintBridgePaths
{
    public const string ServiceName = "WaslaPrintBridge";
    public const string ProductDisplayName = "Wasla Print Bridge";

    /// <summary>
    /// Debug builds only: an absolute directory that replaces ProgramData so a development instance
    /// runs with its own settings, token, history and logs. Ignored by Release builds.
    /// </summary>
    public const string DevelopmentDataRootVariable = "WASLA_PRINTBRIDGE_DATA_ROOT";

    private static readonly string? DevelopmentDataRoot = ResolveDevelopmentDataRoot();

    private static string? _testRootOverride;

    private static string? _configuredRoot;

    private static string? _testDefaultRoot;

    public static string ProgramDataRoot =>
        Volatile.Read(ref _testRootOverride)
        ?? Volatile.Read(ref _testDefaultRoot)
        ?? Volatile.Read(ref _configuredRoot)
        ?? DevelopmentDataRoot
        ?? ProductionDataRoot;

    /// <summary>The data folder of an installed Print Bridge: <c>C:\ProgramData\Wasla\PrintBridge</c>.</summary>
    public static string ProductionDataRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Wasla", "PrintBridge");

    /// <summary>Whether <paramref name="root"/> is <see cref="ProductionDataRoot"/> (compared as full paths, ignoring case).</summary>
    public static bool IsProductionDataRoot(string root) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(ProductionDataRoot)),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The service only, once at start and before anything reads a path: the data folder given on its command line
    /// (<c>--data-root</c>). Only the Service Control Manager's configuration, which administrators own, or a console
    /// run by the developer passes it. The engine lock and the pipe follow the folder
    /// (<see cref="Ipc.PrintBridgeServiceEndpoint.ForDataRoot"/>), so two engines never share one folder.
    /// </summary>
    public static void ConfigureDataRoot(string root)
    {
        if (!Path.IsPathFullyQualified(root))
            throw new ArgumentException("The data root must be an absolute path.", nameof(root));

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (Interlocked.CompareExchange(ref _configuredRoot, full, null) is { } existing
            && !string.Equals(existing, full, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The data root is already configured for this process.");
        }
    }

    /// <summary>
    /// True when a Debug build runs against <see cref="DevelopmentDataRootVariable"/>. Such an instance must
    /// not register machine-wide integrations (protocol handler, setup IPC) that belong to the real install.
    /// </summary>
    public static bool IsIsolatedDevelopmentRoot => DevelopmentDataRoot is not null;

    /// <summary>True in a test run: a <see cref="UseRootForTests"/> scope is active, or <see cref="UseDefaultRootForTests"/> was called.</summary>
    internal static bool IsRedirectedForTests =>
        Volatile.Read(ref _testRootOverride) is not null || Volatile.Read(ref _testDefaultRoot) is not null;

    public static string ProgramDataConfigPath =>
        Path.Combine(ProgramDataRoot, "appsettings.json");

    public static string ProgramDataLogDirectory =>
        Path.Combine(ProgramDataRoot, "logs");

    /// <summary>
    /// The receipts test mode writes instead of printing, one text file per job, with what the receipt says about the
    /// customer. <c>TestReceiptCleanup</c> deletes them after 30 days (WAS-369).
    /// </summary>
    public static string TestReceiptDirectory =>
        Path.Combine(ProgramDataLogDirectory, "test-receipts");

    public static string ProgramDataHistoryPath =>
        Path.Combine(ProgramDataRoot, "print-history.json");

    /// <summary>
    /// Jobs claimed by the engine whose last report is not confirmed yet, with the stage they reached (WAS-61). Read at the
    /// next engine start to finish or conservatively drop them; see <c>PrintBridgeJobJournal</c>.
    /// </summary>
    public static string JournalPath =>
        Path.Combine(ProgramDataRoot, "print-journal.json");

    /// <summary>
    /// The app's own log folder, per Windows user (WAS-61): the app no longer writes to the service's data folder. Tests and
    /// a development root keep it under that root.
    /// </summary>
    public static string AppLogDirectory =>
        IsRedirectedForTests || Volatile.Read(ref _configuredRoot) is not null || DevelopmentDataRoot is not null
            ? Path.Combine(ProgramDataRoot, "app-logs")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Wasla", "PrintBridge", "logs");

    /// <summary>
    /// A confirmed move to another restaurant that may have been stored by the server but not yet saved here (WAS-91).
    /// Present only between the confirmation and the saved result; it holds secrets, like the settings file.
    /// </summary>
    public static string PendingConnectionChangePath =>
        Path.Combine(ProgramDataRoot, "pending-connection-change.json");

    /// <summary>
    /// Updates (WAS-63): the setup the service downloaded and verified, and the durable state of the current attempt.
    /// Local users may read and run what is in it (the app starts the setup) but not change it; <c>secure-data</c> sets
    /// that up. Never holds a token.
    /// </summary>
    public static string UpdatesDirectory =>
        Path.Combine(ProgramDataRoot, "updates");

    /// <summary>The durable state of the current or last update attempt (WAS-63); see <c>PrintBridgeUpdateStateStore</c>.</summary>
    public static string UpdateStatePath =>
        Path.Combine(UpdatesDirectory, "update-state.json");

    public static void EnsureProgramDataDirectories()
    {
        Directory.CreateDirectory(ProgramDataRoot);
        Directory.CreateDirectory(ProgramDataLogDirectory);
    }

    /// <summary>
    /// Test-only: points every Print Bridge path at <paramref name="root"/> until the returned scope is
    /// disposed, so engine tests never read or write the machine's real settings, token or history.
    /// </summary>
    internal static IDisposable UseRootForTests(string root)
    {
        if (!Path.IsPathFullyQualified(root))
            throw new ArgumentException("Test root must be an absolute path.", nameof(root));

        var previous = Interlocked.Exchange(ref _testRootOverride, root);
        return new RootScope(previous);
    }

    /// <summary>
    /// Test-only, once per test process: the location used whenever no <see cref="UseRootForTests"/> scope is
    /// active, in place of ProgramData or a development root. A write that runs after its test released the root
    /// (a shutdown save, a background callback) lands here, where the test run detects it, instead of in the
    /// machine's real settings, token or history. It is never released.
    /// </summary>
    internal static void UseDefaultRootForTests(string root)
    {
        if (!Path.IsPathFullyQualified(root))
            throw new ArgumentException("Test root must be an absolute path.", nameof(root));

        var existing = Interlocked.CompareExchange(ref _testDefaultRoot, root, null);
        if (existing is not null && !string.Equals(existing, root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The test default root is already set for this process.");
    }

    private static string? ResolveDevelopmentDataRoot()
    {
#if DEBUG
        var value = Environment.GetEnvironmentVariable(DevelopmentDataRootVariable)?.Trim();
        return !string.IsNullOrEmpty(value) && Path.IsPathFullyQualified(value)
            ? Path.GetFullPath(value)
            : null;
#else
        return null;
#endif
    }

    private sealed class RootScope(string? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Volatile.Write(ref _testRootOverride, previous);
        }
    }
}
