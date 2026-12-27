namespace Wasla.Application.Abstractions.Printing;

public sealed record PrintBridgeDeviceSummaryDto(
    Guid Id,
    string Name,
    bool IsActive,
    DateTime? LastSeenAtUtc,
    string? MachineName,
    string? LocalAlias,
    string? PrinterName,
    string? AppVersion,
    PrintBridgeConnectionStatus ConnectionStatus)
{
    public string ConnectionStatusLabelKey =>
        PrintBridgeConnectionStatusCalculator.GetLabelKey(ConnectionStatus);

    public bool IsConnected => ConnectionStatus == PrintBridgeConnectionStatus.Connected;
}

public sealed record PrintBridgeDeviceDetailsDto(
    Guid Id,
    string Name,
    bool IsActive,
    DateTime CreatedAtUtc,
    DateTime? LastSeenAtUtc,
    string? MachineName,
    string? LocalAlias,
    string? PrinterName,
    string? AppVersion,
    PrintBridgeConnectionStatus ConnectionStatus,
    bool HasToken)
{
    public string ConnectionStatusLabelKey =>
        PrintBridgeConnectionStatusCalculator.GetLabelKey(ConnectionStatus);

    public bool IsConnected => ConnectionStatus == PrintBridgeConnectionStatus.Connected;
}

public sealed record RenamePrintBridgeDeviceResult(
    bool Success,
    string? ErrorKey = null);

public enum RemovePrintBridgeDeviceOutcome
{
    Removed,
    AlreadyRemoved,
    NotFound,
    ActivePrintJobInProgress,
    Failed
}

public sealed record RemovePrintBridgeDeviceResult(
    RemovePrintBridgeDeviceOutcome Outcome,
    string MessageKey)
{
    public bool Success =>
        Outcome is RemovePrintBridgeDeviceOutcome.Removed
            or RemovePrintBridgeDeviceOutcome.AlreadyRemoved;
}

public static class PrintBridgeDeviceNameRules
{
    public const int MaxWebDisplayNameLength = 100;
}

/// <summary>
/// The device of this setup attempt can no longer get a token by repeating the attempt: it has connected, or it was
/// removed or switched off. Nothing was changed.
/// </summary>
public sealed class PrintBridgeSetupAttemptClosedException : InvalidOperationException
{
    public PrintBridgeSetupAttemptClosedException()
        : base("The device of this Print Bridge setup attempt is used, removed or switched off.")
    {
    }
}

public interface IPrintBridgeDeviceManagementService
{
    Task<IReadOnlyList<PrintBridgeDeviceSummaryDto>> ListDevicesAsync(Guid tenantId, CancellationToken ct);

    Task<PrintBridgeDeviceDetailsDto?> GetDeviceDetailsAsync(
        Guid tenantId,
        Guid deviceId,
        CancellationToken ct);

    /// <summary>
    /// Creates the device of one setup attempt and returns its raw token. An attempt never makes a second device: when it
    /// is repeated, because the answer was lost or the button was pressed twice, it gives back the same device with a new
    /// token, and the token before it stops working. That is done only while the device is unused; otherwise the attempt
    /// is closed (<see cref="PrintBridgeSetupAttemptClosedException"/>).
    /// </summary>
    /// <param name="setupAttemptId">Chosen by the caller, the same for every repeat of one attempt.</param>
    Task<GeneratePrintBridgeTokenResult> CreateDeviceAsync(
        Guid tenantId,
        string deviceName,
        Guid setupAttemptId,
        CancellationToken ct);

    Task<GeneratePrintBridgeTokenResult> RegenerateTokenAsync(
        Guid tenantId,
        Guid deviceId,
        CancellationToken ct);

    Task<bool> SetDeviceActiveAsync(
        Guid tenantId,
        Guid deviceId,
        bool isActive,
        CancellationToken ct);

    Task<RemovePrintBridgeDeviceResult> RemoveDeviceAsync(
        Guid tenantId,
        Guid deviceId,
        CancellationToken ct);

    Task<RenamePrintBridgeDeviceResult> UpdateDeviceNameAsync(
        Guid tenantId,
        Guid deviceId,
        string deviceName,
        CancellationToken ct);
}

public interface IPrintBridgeActivePrintJobChecker
{
    Task<bool> HasActivePrintingJobAsync(
        Guid tenantId,
        Guid? installationId,
        string? legacyLockedBy,
        CancellationToken ct);
}
