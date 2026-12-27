using System.Text.Json;
using System.Text.Json.Nodes;
using Wasla.PrintBridge.Configuration;
using Wasla.PrintBridge.Models;
using Wasla.PrintBridge.Options;

namespace Wasla.PrintBridge.Services;

/// <summary>
/// Loads and saves Print Bridge settings.
/// Repo/exe-local appsettings.json is a safe empty sample only.
/// Real connection values are entered in the Print Bridge app and persisted under ProgramData.
/// Loading order: ProgramData (if present) → else seed from exe-local appsettings.json or defaults → ProgramData.
/// Runtime saves always write to ProgramData only.
/// </summary>
public sealed class PrintBridgeSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    /// <summary>How often, and how long apart, a file in use by another program is read again.</summary>
    internal static int ReadAttempts { get; set; } = 10;

    internal static TimeSpan ReadRetry { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>How often, and how long apart, the single rename of a save is tried while the old file is open elsewhere.</summary>
    private const int MoveAttempts = 3;

    private static readonly TimeSpan MoveRetry = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// The saved settings. Only invalid content is set aside and answered with defaults. A file that still cannot be read
    /// after <see cref="ReadAttempts"/> (held by another program, access denied) is left in place and the
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> reaches the caller: defaults in its place
    /// would be saved over the connection later.
    /// </summary>
    public AppSettingsDocument Load()
    {
        SeedProgramDataConfigIfMissing();
        return ReadDocument(PrintBridgePaths.ProgramDataConfigPath);
    }

    public void Save(AppSettingsDocument document)
    {
        PrintBridgePaths.EnsureProgramDataDirectories();
        WriteDocument(PrintBridgePaths.ProgramDataConfigPath, document);
    }

    public void SaveLanguage(string cultureName) => SaveUiValue("Language", cultureName);

    public void SaveTheme(string theme) => SaveUiValue("Theme", theme);

    /// <summary>Changes one value of the <c>Ui</c> section and nothing else in the file.</summary>
    private void SaveUiValue(string name, string value)
    {
        PrintBridgePaths.EnsureProgramDataDirectories();
        SeedProgramDataConfigIfMissing();

        var path = PrintBridgePaths.ProgramDataConfigPath;
        var json = ReadText(path);
        var root = JsonNode.Parse(json)?.AsObject()
                   ?? throw new JsonException("Settings document root is invalid.");

        if (root["Ui"] is not JsonObject ui)
        {
            ui = new JsonObject();
            root["Ui"] = ui;
        }

        ui[name] = value;
        WriteJson(path, root.ToJsonString(JsonOptions));
    }

    public void SeedProgramDataConfigIfMissing()
    {
        PrintBridgePaths.EnsureProgramDataDirectories();
        if (File.Exists(PrintBridgePaths.ProgramDataConfigPath))
            return;

        var initial = TryLoadExeLocalConfig() ?? CreateDefaultDocument();
        NormalizeConnection(initial.Wasla);
        NormalizeDeviceIdentity(initial);
        try
        {
            WriteJson(PrintBridgePaths.ProgramDataConfigPath, JsonSerializer.Serialize(initial, JsonOptions), onlyIfMissing: true);
        }
        catch (IOException) when (File.Exists(PrintBridgePaths.ProgramDataConfigPath))
        {
            // The file is there after all (it was being replaced): the first settings never go over saved ones.
        }
    }

    public bool ProgramDataConfigExists() =>
        File.Exists(PrintBridgePaths.ProgramDataConfigPath);

    /// <summary>
    /// The confirmed move to another restaurant that is not finished yet (WAS-91), or null. Only content that is not a
    /// complete pending change (invalid JSON, missing values) is set aside like a corrupt settings file and counts as
    /// none. A file that cannot be read now (held by another program, access denied) is left in place and the
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> reaches the caller: the move may have been
    /// stored by the server, and these secrets are the only way to finish it.
    /// </summary>
    public PrintBridgePendingConnectionChange? LoadPendingConnectionChange()
    {
        var path = PrintBridgePaths.PendingConnectionChangePath;
        if (!File.Exists(path))
            return null;

        var json = File.ReadAllText(path);
        try
        {
            var change = JsonSerializer.Deserialize<PrintBridgePendingConnectionChange>(json, JsonOptions);
            if (change is not null && change.IsComplete)
                return change;
        }
        catch (JsonException)
        {
        }

        TryBackupCorruptedFile(path);
        return null;
    }

    /// <summary>Whether a pending move is on disk, without reading it (WAS-91).</summary>
    public bool PendingConnectionChangeExists() => File.Exists(PrintBridgePaths.PendingConnectionChangePath);

    /// <summary>
    /// Writes the pending move atomically (a temporary file replaces the old one). It must be on disk before the move is
    /// requested, so a lost response, a restart or a failed settings write can always be finished.
    /// </summary>
    public void SavePendingConnectionChange(PrintBridgePendingConnectionChange change)
    {
        PrintBridgePaths.EnsureProgramDataDirectories();
        WriteJson(PrintBridgePaths.PendingConnectionChangePath, JsonSerializer.Serialize(change, JsonOptions));
    }

    public void DeletePendingConnectionChange()
    {
        var path = PrintBridgePaths.PendingConnectionChangePath;
        if (File.Exists(path))
            File.Delete(path);
    }

    private static AppSettingsDocument? TryLoadExeLocalConfig()
    {
        var exeLocalPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        if (!File.Exists(exeLocalPath))
            return null;

        try
        {
            return ReadDocument(exeLocalPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static AppSettingsDocument ReadDocument(string path)
    {
        var json = ReadText(path);
        try
        {
            var document = JsonSerializer.Deserialize<AppSettingsDocument>(json, JsonOptions) ?? CreateDefaultDocument();
            NormalizeConnection(document.Wasla);
            NormalizeDeviceIdentity(document);
            return document;
        }
        catch (JsonException)
        {
            if (string.Equals(path, PrintBridgePaths.ProgramDataConfigPath, StringComparison.OrdinalIgnoreCase))
                TryBackupCorruptedFile(path);

            return CreateDefaultDocument();
        }
    }

    /// <summary>
    /// Reads a file that another program may hold for a moment (an antivirus scan, a backup, a write in progress): tried
    /// again a few times, then the last failure is thrown.
    /// </summary>
    internal static string ReadText(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // Shared for writing and deleting, so reading never keeps the service from replacing the file.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            catch (Exception ex) when (attempt < ReadAttempts && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(ReadRetry);
            }
        }
    }

    private static void WriteDocument(string path, AppSettingsDocument document)
    {
        var json = JsonSerializer.Serialize(document, JsonOptions);
        WriteJson(path, json);
    }

    /// <summary>Writes <paramref name="json"/> so that a reader sees either the old or the new file, never a part.</summary>
    internal static void WriteJsonAtomically(string path, string json) => WriteJson(path, json);

    private static void WriteJson(string path, string json, bool onlyIfMissing = false)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tempPath, json);
            if (onlyIfMissing)
                File.Move(tempPath, path);
            else
                MoveOver(tempPath, path);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    /// <summary>
    /// Puts the new file in place of the old one in a single rename, so a process that ends at any moment leaves one of
    /// the two. Windows refuses that rename while another program has the old file open; if it stays open,
    /// <c>File.Replace</c> is used, which works beside a reader that allows deleting but leaves no file for a moment.
    /// The folder's access rules apply to the new file, as to every file in it.
    /// </summary>
    private static void MoveOver(string tempPath, string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(tempPath, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && File.Exists(path))
            {
                if (attempt < MoveAttempts)
                {
                    Thread.Sleep(MoveRetry);
                    continue;
                }

                File.Replace(tempPath, path, destinationBackupFileName: null);
                return;
            }
        }
    }

    private static void TryBackupCorruptedFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return;

            var backupPath = $"{path}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}";
            File.Move(path, backupPath, overwrite: false);
        }
        catch
        {
        }
    }

    private static void NormalizeConnection(WaslaOptions connection)
    {
        if (string.IsNullOrWhiteSpace(connection.ServerUrl))
            connection.ServerUrl = WaslaOptions.DefaultServerUrl;
        else
            connection.ServerUrl = connection.ServerUrl.Trim().TrimEnd('/');

        connection.AgentToken = connection.AgentToken?.Trim() ?? string.Empty;
    }

    private static void NormalizeDeviceIdentity(AppSettingsDocument document)
    {
        var machineName = Environment.MachineName;
        document.PrintBridge.MachineName = machineName;

        if (!Guid.TryParse(document.PrintBridge.InstallationId, out var installationId) ||
            installationId == Guid.Empty)
        {
            installationId = Guid.NewGuid();
        }

        document.PrintBridge.InstallationId = installationId.ToString("D");

        if (string.IsNullOrWhiteSpace(document.PrintBridge.DisplayName)
            && !string.IsNullOrWhiteSpace(document.PrintBridge.BridgeName))
        {
            var legacy = document.PrintBridge.BridgeName.Trim();
            if (!string.Equals(legacy, machineName, StringComparison.OrdinalIgnoreCase))
                document.PrintBridge.DisplayName = legacy;
        }

        document.PrintBridge.BridgeName = string.Empty;
    }

    private static AppSettingsDocument CreateDefaultDocument() =>
        new()
        {
            Wasla = new WaslaOptions(),
            PrintBridge = new PrintBridgeOptions { DryRun = true },
            Ui = new UiOptions()
        };

    public sealed class AppSettingsDocument
    {
        public WaslaOptions Wasla { get; set; } = new();
        public PrintBridgeOptions PrintBridge { get; set; } = new();
        public UiOptions Ui { get; set; } = new();
    }
}
