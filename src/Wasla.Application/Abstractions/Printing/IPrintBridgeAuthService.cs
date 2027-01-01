namespace Wasla.Application.Abstractions.Printing;

public sealed record PrintBridgeClientInfo(
    string? BridgeName,
    string? AppVersion,
    string? PrinterName,
    string? IpAddress,
    Guid? InstallationId = null);

public enum PrintBridgeAuthFailureCode
{
    MissingToken,
    InvalidToken,
    DeviceRemoved,
    DeviceDisabled,
    TenantInactive,
    InstallationIdInvalid,
    InstallationIdMismatch,
    InstallationIdAlreadyBound
}

public sealed record PrintBridgeAuthResult(
    PrintBridgeAuthContext? Context,
    PrintBridgeAuthFailureCode? FailureCode)
{
    public bool Succeeded => Context is not null;

    /// <summary>The refused device when the token belongs to one; for the log, never for the answer.</summary>
    public Guid? RefusedDeviceId { get; init; }

    /// <summary>The tenant of <see cref="RefusedDeviceId"/>.</summary>
    public Guid? RefusedTenantId { get; init; }

    public static PrintBridgeAuthResult Success(PrintBridgeAuthContext context) =>
        new(context, null);

    public static PrintBridgeAuthResult Failure(PrintBridgeAuthFailureCode failureCode) =>
        new(null, failureCode);
}

public interface IPrintBridgeAuthService
{
    Task<PrintBridgeAuthContext?> AuthenticateAsync(
        string rawToken,
        PrintBridgeClientInfo clientInfo,
        CancellationToken ct);

    Task<PrintBridgeAuthResult> AuthenticateDetailedAsync(
        string rawToken,
        PrintBridgeClientInfo clientInfo,
        CancellationToken ct);

    /// <summary>
    /// Whether <see cref="AuthenticateDetailedAsync"/> would still accept this token and installation id, by the same
    /// rules but without writing anything: the device's last-seen time and binding stay as they are. For a connection
    /// that is already open (WAS-364), which must not make its device look online by itself.
    /// </summary>
    Task<PrintBridgeAuthResult> CheckAsync(string rawToken, Guid? installationId, CancellationToken ct);
}
