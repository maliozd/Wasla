using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Entities.Central;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Security;
using Wasla.Domain.Enums;

namespace Wasla.Infrastructure.Services;

public sealed class PrintBridgeAuthService : IPrintBridgeAuthService
{
    private readonly CentralDbContext _centralDb;
    private readonly ILogger<PrintBridgeAuthService> _logger;

    public PrintBridgeAuthService(CentralDbContext centralDb, ILogger<PrintBridgeAuthService> logger)
    {
        _centralDb = centralDb;
        _logger = logger;
    }

    public async Task<PrintBridgeAuthContext?> AuthenticateAsync(
        string rawToken,
        PrintBridgeClientInfo clientInfo,
        CancellationToken ct)
    {
        var result = await AuthenticateDetailedAsync(rawToken, clientInfo, ct).ConfigureAwait(false);
        return result.Context;
    }

    public async Task<PrintBridgeAuthResult> CheckAsync(string rawToken, Guid? installationId, CancellationToken ct)
    {
        var (device, failure) = await FindAcceptedDeviceAsync(rawToken, installationId, track: false, ct).ConfigureAwait(false);
        return device is null || failure is not null
            ? Refused(device, failure)
            : PrintBridgeAuthResult.Success(ContextOf(device));
    }

    public async Task<PrintBridgeAuthResult> AuthenticateDetailedAsync(
        string rawToken,
        PrintBridgeClientInfo clientInfo,
        CancellationToken ct)
    {
        var (device, failure) = await FindAcceptedDeviceAsync(rawToken, clientInfo.InstallationId, track: true, ct)
            .ConfigureAwait(false);
        if (device is null || failure is not null)
            return Refused(device, failure);

        var now = DateTime.UtcNow;

        // First request of an installation: the accepted device is bound to it.
        if (clientInfo.InstallationId.HasValue && !device.InstallationId.HasValue)
            device.InstallationId = clientInfo.InstallationId;

        if (!string.IsNullOrWhiteSpace(clientInfo.BridgeName))
        {
            var machineName = clientInfo.BridgeName.Trim();
            if (machineName.Length > 200)
                machineName = machineName[..200];

            device.MachineName = machineName;
        }

        if (!string.IsNullOrWhiteSpace(clientInfo.AppVersion))
            device.AppVersion = clientInfo.AppVersion.Trim();

        if (!string.IsNullOrWhiteSpace(clientInfo.PrinterName))
            device.PrinterName = clientInfo.PrinterName.Trim();

        if (!string.IsNullOrWhiteSpace(clientInfo.IpAddress))
            device.LastIpAddress = clientInfo.IpAddress.Trim();

        device.LastSeenAt = now;
        device.UpdatedAt = now;

        await _centralDb.SaveChangesAsync(ct).ConfigureAwait(false);

        _logger.LogDebug(
            "Print Bridge authenticated. DeviceId={DeviceId}, TenantId={TenantId}",
            device.Id,
            device.TenantId);

        return PrintBridgeAuthResult.Success(ContextOf(device));
    }

    private static PrintBridgeAuthResult Refused(PrintBridgeDevice? device, PrintBridgeAuthFailureCode? failure) =>
        PrintBridgeAuthResult.Failure(failure ?? PrintBridgeAuthFailureCode.InvalidToken) with
        {
            RefusedDeviceId = device?.Id,
            RefusedTenantId = device?.TenantId
        };

    private static PrintBridgeAuthContext ContextOf(PrintBridgeDevice device) => new()
    {
        DeviceId = device.Id,
        TenantId = device.TenantId,
        TenantName = device.Tenant!.Name,
        DeviceName = device.Name,
        InstallationId = device.InstallationId,
        MachineName = string.IsNullOrWhiteSpace(device.MachineName) ? null : device.MachineName
    };

    /// <summary>
    /// Every rule that refuses a device, in one place for a request and for the check of an open connection. It writes
    /// nothing. An accepted device comes back with its tenant and without a failure; a refused one comes back with its failure.
    /// Refusals are logged at Debug only: the callers log them, the device API at most once per window (WAS-299).
    /// </summary>
    private async Task<(PrintBridgeDevice? Device, PrintBridgeAuthFailureCode? Failure)> FindAcceptedDeviceAsync(
        string rawToken,
        Guid? presentedInstallationId,
        bool track,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
            return (null, PrintBridgeAuthFailureCode.MissingToken);

        string tokenHash;
        try
        {
            tokenHash = PrintBridgeTokenHasher.HashToken(rawToken);
        }
        catch (ArgumentException)
        {
            return (null, PrintBridgeAuthFailureCode.InvalidToken);
        }

        // Two statements (WAS-205): the id from the token index alone, then the row by key. One statement that sought the
        // token and looked up the row held the index key while it waited for a row that a token revocation or a removal had
        // locked, and lost the deadlock to it. A token replaced in between no longer belongs to the row.
        var deviceId = await PrintBridgeDeviceRowReads.IdByTokenHashAsync(_centralDb, tokenHash, ct).ConfigureAwait(false);
        var device = deviceId == Guid.Empty
            ? null
            : await (track ? _centralDb.PrintBridgeDevices : _centralDb.PrintBridgeDevices.AsNoTracking())
                .Include(d => d.Tenant)
                .FirstOrDefaultAsync(d => d.Id == deviceId, ct)
                .ConfigureAwait(false);
        if (device is not null && !string.Equals(device.TokenHash, tokenHash, StringComparison.Ordinal))
            device = null;

        if (device is null)
        {
            _logger.LogDebug("Print Bridge authentication failed: device not found or inactive.");
            return (null, PrintBridgeAuthFailureCode.InvalidToken);
        }

        if (device.RemovedAtUtc is not null)
        {
            _logger.LogDebug(
                "Print Bridge authentication failed: device removed. DeviceId={DeviceId}, TenantId={TenantId}",
                device.Id,
                device.TenantId);
            return (device, PrintBridgeAuthFailureCode.DeviceRemoved);
        }

        if (!device.IsActive)
        {
            _logger.LogDebug(
                "Print Bridge authentication failed: device disabled. DeviceId={DeviceId}, TenantId={TenantId}",
                device.Id,
                device.TenantId);
            return (device, PrintBridgeAuthFailureCode.DeviceDisabled);
        }

        if (device.Tenant is null || !device.Tenant.IsActive)
        {
            _logger.LogDebug(
                "Print Bridge authentication failed: tenant inactive. DeviceId={DeviceId}, TenantId={TenantId}",
                device.Id,
                device.TenantId);
            return (device, PrintBridgeAuthFailureCode.TenantInactive);
        }

        // WAS-235: Print Bridge is part of Wasla Orders. A tenant that is not assigned to Orders is refused like an
        // inactive one, with the same failure code, so the device shows nothing new.
        if (device.Tenant.Product != TenantProduct.Orders)
        {
            _logger.LogDebug(
                "Print Bridge authentication failed: tenant not assigned to Wasla Orders. DeviceId={DeviceId}, TenantId={TenantId}",
                device.Id,
                device.TenantId);
            return (device, PrintBridgeAuthFailureCode.TenantInactive);
        }

        if (presentedInstallationId is { } installationId)
        {
            if (installationId == Guid.Empty)
            {
                _logger.LogDebug(
                    "Print Bridge authentication failed: installation identity is empty. DeviceId={DeviceId}, TenantId={TenantId}",
                    device.Id,
                    device.TenantId);
                return (device, PrintBridgeAuthFailureCode.InstallationIdInvalid);
            }

            if (device.InstallationId.HasValue && device.InstallationId.Value != installationId)
            {
                _logger.LogDebug(
                    "Print Bridge authentication failed: installation identity mismatch. DeviceId={DeviceId}, TenantId={TenantId}",
                    device.Id,
                    device.TenantId);
                return (device, PrintBridgeAuthFailureCode.InstallationIdMismatch);
            }

            if (!device.InstallationId.HasValue)
            {
                var activeDuplicate = await _centralDb.PrintBridgeDevices
                    .AsNoTracking()
                    .AnyAsync(d => d.TenantId == device.TenantId
                        && d.Id != device.Id
                        && d.InstallationId == installationId
                        && d.RemovedAtUtc == null, ct)
                    .ConfigureAwait(false);

                if (activeDuplicate)
                {
                    _logger.LogDebug(
                        "Print Bridge authentication failed: installation identity is already bound to another active device. TenantId={TenantId}",
                        device.TenantId);
                    return (device, PrintBridgeAuthFailureCode.InstallationIdAlreadyBound);
                }
            }
        }

        return (device, null);
    }
}
