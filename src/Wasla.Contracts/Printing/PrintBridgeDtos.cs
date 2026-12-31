namespace Wasla.Contracts.Printing;

public sealed record PendingPrintJobItemDto(
    Guid Id,
    Guid OrderId,
    string Type,
    int CopyCount,
    string PayloadJson,
    DateTime CreatedAtUtc);

public sealed record PendingPrintJobsResponse(IReadOnlyList<PendingPrintJobItemDto> Jobs);

public sealed record PrintJobActionResponse(
    bool Success,
    bool Skipped,
    string Result);

public sealed record PrintBridgeHealthResponse(
    bool Success,
    string TenantName,
    string DeviceName,
    DateTime ServerTimeUtc,
    string? MachineName = null,
    Guid? InstallationId = null);

public sealed record ReprintPrintJobResponse(
    bool Success,
    string MessageKey,
    Guid? NewPrintJobId);

// --- Updates (WAS-63) ---

/// <summary>
/// The Print Bridge release the server offers to a device (<c>GET api/print-bridge/releases/latest</c>, schema 1). It names
/// the setup's size and SHA-256; the setup's own Authenticode signature decides whether a device runs it.
/// </summary>
public sealed record PrintBridgeReleaseResponse(
    int SchemaVersion,
    string Version,
    PrintBridgeReleaseSetupResponse Setup);

public sealed record PrintBridgeReleaseSetupResponse(
    string FileName,
    long Bytes,
    string Sha256);

// --- Automatic setup (browser-to-application wasla-printbridge:// flow) ---

/// <summary>Desktop app exchanges the one-time setup code (single use) for its configuration.</summary>
public sealed record PrintBridgeSetupExchangeRequest(
    string Code,
    string? MachineName = null,
    string? PrinterName = null,
    Guid? InstallationId = null,
    string? DeviceName = null);

/// <summary>
/// Configuration returned to the desktop app on a successful exchange.
/// Returned only over the authenticated exchange call; never placed in a URL or log.
/// </summary>
public sealed record PrintBridgeSetupExchangeResponse(
    Guid SessionId,
    string ServerUrl,
    string DeviceToken,
    string DeviceName,
    Guid InstallationId,
    string CompletionCredential);

/// <summary>Desktop app reports the outcome of automatic setup, authenticated by the completion credential.</summary>
public sealed record PrintBridgeSetupCompleteRequest(
    Guid SessionId,
    string CompletionCredential,
    bool ConnectionVerified);

public sealed record PrintBridgeSetupCompleteResponse(bool Success);

/// <summary>
/// Body of the read-only move preview and of the move between tenants (WAS-91). Sent to the server Print Bridge is
/// connected to now; the current device token travels in <c>X-PrintBridge-Token</c> and the installation identity in
/// <c>X-PrintBridge-Installation-Id</c>. <see cref="ServerUrl"/> is the setup link's server. For the move, the app
/// sends the destination token and completion credential it generated; only their hashes are stored.
/// </summary>
public sealed record PrintBridgeSetupTransferRequest(
    string Code,
    string ServerUrl,
    string? DeviceToken = null,
    string? CompletionCredential = null,
    string? MachineName = null,
    string? PrinterName = null);

/// <summary>Verified names for the desktop app's confirmation. No identifier or secret.</summary>
public sealed record PrintBridgeSetupTransferPreviewResponse(
    bool SameTenant,
    string? CurrentTenantName = null,
    string? TargetTenantName = null,
    string? TargetServerUrl = null,
    DateTime? ExpiresAtUtc = null);

/// <summary>A stored move. The same answer is returned when the identical request is repeated.</summary>
public sealed record PrintBridgeSetupTransferResponse(
    Guid SessionId,
    string ServerUrl,
    string DeviceName,
    Guid InstallationId);

public sealed record UpdatePrintBridgeDeviceNameRequest(string? DeviceName);

/// <summary>The content of a receipt job (WAS-362): the payload the device was given to print.</summary>
public sealed record PrintBridgeReceiptResponse(string PayloadJson);

/// <summary>The restaurant's receipt settings (WAS-363). <c>Version</c> stands for exactly these values.</summary>
public sealed record PrintBridgeReceiptSettingsResponse(
    string Version,
    IReadOnlyDictionary<string, bool> Fields,
    string Language,
    string? HeaderText,
    string? FooterText,
    string TextSize,
    string TextWeight);

/// <summary><c>Saved</c> is false when the settings had changed meanwhile; <c>Settings</c> are always the current ones.</summary>
public sealed record UpdatePrintBridgeReceiptSettingsResponse(bool Saved, PrintBridgeReceiptSettingsResponse Settings);

/// <summary>A change that starts from <c>Version</c>. A field, size or weight that is missing keeps its value.</summary>
public sealed record UpdatePrintBridgeReceiptSettingsRequest(
    string? Version,
    Dictionary<string, bool>? Fields,
    string? Language,
    string? HeaderText,
    string? FooterText,
    string? TextSize = null,
    string? TextWeight = null);
