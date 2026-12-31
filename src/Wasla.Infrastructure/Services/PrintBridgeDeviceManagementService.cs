using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Entities.Central;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Security;

namespace Wasla.Infrastructure.Services;

public sealed class PrintBridgeDeviceManagementService : IPrintBridgeDeviceManagementService
{
    private readonly CentralDbContext _centralDb;
    private readonly IPrintBridgeActivePrintJobChecker _activePrintJobChecker;
    private readonly IPrintBridgeSetupTenantLock _tenantLock;
    private readonly ILogger<PrintBridgeDeviceManagementService> _logger;

    public PrintBridgeDeviceManagementService(
        CentralDbContext centralDb,
        ILogger<PrintBridgeDeviceManagementService> logger,
        IPrintBridgeActivePrintJobChecker activePrintJobChecker,
        IPrintBridgeSetupTenantLock tenantLock)
    {
        _centralDb = centralDb;
        _logger = logger;
        _activePrintJobChecker = activePrintJobChecker;
        _tenantLock = tenantLock;
    }

    public async Task<IReadOnlyList<PrintBridgeDeviceSummaryDto>> ListDevicesAsync(
        Guid tenantId,
        CancellationToken ct)
    {
        var now = DateTime.UtcNow;

        // The ids from an index, then the rows by key (WAS-205): see PrintBridgeDeviceRowReads.
        var ids = await PrintBridgeDeviceRowReads.ManageableIdsAsync(_centralDb, tenantId, ct).ConfigureAwait(false);
        if (ids.Count == 0)
            return [];

        var rows = await PrintBridgeDeviceRowReads.ByIds(_centralDb, ids)
            .AsNoTracking()
            .OrderByDescending(d => d.LastSeenAt ?? d.CreatedAt)
            .Select(d => new
            {
                d.Id,
                d.TenantId,
                d.RemovedAtUtc,
                d.Name,
                d.IsActive,
                d.LastSeenAt,
                d.MachineName,
                d.PrinterName,
                d.AppVersion,
                HasInstallation = d.InstallationId != null
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.Where(d => d.TenantId == tenantId && d.RemovedAtUtc is null).Select(d => new PrintBridgeDeviceSummaryDto(
            d.Id,
            d.Name,
            d.IsActive,
            d.LastSeenAt,
            d.MachineName,
            LocalAlias: null,
            d.PrinterName,
            d.AppVersion,
            PrintBridgeConnectionStatusCalculator.Calculate(d.IsActive, d.LastSeenAt, now))
            {
                HasInstallation = d.HasInstallation
            })
            .ToList();
    }

    public async Task<PrintBridgeDeviceDetailsDto?> GetDeviceDetailsAsync(
        Guid tenantId,
        Guid deviceId,
        CancellationToken ct)
    {
        var now = DateTime.UtcNow;

        var device = await _centralDb.PrintBridgeDevices
            .AsNoTracking()
            .WhereManageable(tenantId)
            .Where(d => d.Id == deviceId)
            .Select(d => new
            {
                d.Id,
                d.Name,
                d.IsActive,
                d.CreatedAt,
                d.LastSeenAt,
                d.MachineName,
                d.PrinterName,
                d.AppVersion,
                HasToken = d.TokenHash != string.Empty
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (device is null)
            return null;

        return new PrintBridgeDeviceDetailsDto(
            device.Id,
            device.Name,
            device.IsActive,
            device.CreatedAt,
            device.LastSeenAt,
            device.MachineName,
            LocalAlias: null,
            device.PrinterName,
            device.AppVersion,
            PrintBridgeConnectionStatusCalculator.Calculate(device.IsActive, device.LastSeenAt, now),
            device.HasToken);
    }


    public async Task<GeneratePrintBridgeTokenResult> RegenerateTokenAsync(
        Guid tenantId,
        Guid deviceId,
        CancellationToken ct)
    {
        var device = await _centralDb.PrintBridgeDevices
            .WhereManageable(tenantId)
            .FirstOrDefaultAsync(d => d.Id == deviceId, ct)
            .ConfigureAwait(false);

        if (device is null)
            throw new InvalidOperationException("Print Bridge device not found.");

        var rawToken = PrintBridgeTokenHasher.GenerateRawToken();
        device.TokenHash = PrintBridgeTokenHasher.HashToken(rawToken);
        device.UpdatedAt = DateTime.UtcNow;

        await _centralDb.SaveChangesAsync(ct).ConfigureAwait(false);

        _logger.LogInformation(
            "Print Bridge device token regenerated. DeviceId={DeviceId}, TenantId={TenantId}",
            device.Id,
            tenantId);

        return new GeneratePrintBridgeTokenResult(device.Id, rawToken, device.Name);
    }

    public async Task<bool> SetDeviceActiveAsync(
        Guid tenantId,
        Guid deviceId,
        bool isActive,
        CancellationToken ct)
    {
        await using var tx = await _centralDb.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Turning a device on writes under the tenant's setup lock, like the setup exchange and the move (WAS-190), so it
        // is serialized with the development tenant reset, which removes the tenant's devices under the same lock. No
        // device count is checked.
        if (isActive)
            await AcquireSetupLockAsync(tenantId, ct).ConfigureAwait(false);

        var device = await _centralDb.PrintBridgeDevices
            .WhereManageable(tenantId)
            .FirstOrDefaultAsync(d => d.Id == deviceId, ct)
            .ConfigureAwait(false);

        if (device is null) return false;

        device.IsActive = isActive;
        device.UpdatedAt = DateTime.UtcNow;
        await _centralDb.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);

        _logger.LogInformation(
            "Print Bridge device active state changed. DeviceId={DeviceId}, TenantId={TenantId}, IsActive={IsActive}",
            deviceId,
            tenantId,
            isActive);

        return true;
    }

    public async Task<RemovePrintBridgeDeviceResult> RemoveDeviceAsync(
        Guid tenantId,
        Guid deviceId,
        CancellationToken ct)
    {
        var device = await _centralDb.PrintBridgeDevices
            .FirstOrDefaultAsync(d => d.Id == deviceId && d.TenantId == tenantId, ct)
            .ConfigureAwait(false);

        if (device is null)
            return new RemovePrintBridgeDeviceResult(
                RemovePrintBridgeDeviceOutcome.NotFound,
                "PrintBridge.DeviceNotFound");

        if (device.RemovedAtUtc is not null)
            return new RemovePrintBridgeDeviceResult(
                RemovePrintBridgeDeviceOutcome.AlreadyRemoved,
                "PrintBridge.DeviceAlreadyRemoved");

        if (await _activePrintJobChecker
                .HasActivePrintingJobAsync(tenantId, device.InstallationId, device.Name, ct)
                .ConfigureAwait(false))
        {
            return new RemovePrintBridgeDeviceResult(RemovePrintBridgeDeviceOutcome.ActivePrintJobInProgress, "PrintBridge.DeviceRemoveBlockedByActivePrintJob");
        }

        var now = DateTime.UtcNow;
        device.RemovedAtUtc = now;
        device.IsActive = false;
        device.TokenHash = PrintBridgeTokenHasher.HashToken(PrintBridgeTokenHasher.GenerateRawToken());
        device.UpdatedAt = now;

        await _centralDb.SaveChangesAsync(ct).ConfigureAwait(false);

        _logger.LogInformation(
            "Print Bridge device removed. DeviceId={DeviceId}, TenantId={TenantId}",
            deviceId,
            tenantId);

        return new RemovePrintBridgeDeviceResult(RemovePrintBridgeDeviceOutcome.Removed, "PrintBridge.DeviceRemoveSucceeded");
    }

    public async Task<RenamePrintBridgeDeviceResult> UpdateDeviceNameAsync(
        Guid tenantId,
        Guid deviceId,
        string deviceName,
        CancellationToken ct)
    {
        var name = (deviceName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
            return new RenamePrintBridgeDeviceResult(false, "PrintBridge.RenameNameRequired");

        if (name.Length > PrintBridgeDeviceNameRules.MaxWebDisplayNameLength)
            return new RenamePrintBridgeDeviceResult(false, "PrintBridge.RenameNameTooLong");

        var device = await _centralDb.PrintBridgeDevices
            .WhereManageable(tenantId)
            .FirstOrDefaultAsync(d => d.Id == deviceId, ct)
            .ConfigureAwait(false);

        if (device is null)
            return new RenamePrintBridgeDeviceResult(false, "PrintBridge.DeviceNotFound");

        if (!string.Equals(device.Name, name, StringComparison.Ordinal))
        {
            device.Name = name;
            device.UpdatedAt = DateTime.UtcNow;
            await _centralDb.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        return new RenamePrintBridgeDeviceResult(true);
    }

    public async Task<GeneratePrintBridgeTokenResult> CreateDeviceAsync(
        Guid tenantId,
        string deviceName,
        Guid setupAttemptId,
        CancellationToken ct)
    {
        if (setupAttemptId == Guid.Empty)
            throw new ArgumentException("A setup attempt id is required.", nameof(setupAttemptId));

        var name = NormalizeName(deviceName);
        var deviceId = DeviceIdOf(tenantId, setupAttemptId);

        var tenantExists = await _centralDb.Tenants
            .AsNoTracking()
            .AnyAsync(c => c.Id == tenantId && c.IsActive, ct)
            .ConfigureAwait(false);

        if (!tenantExists)
            throw new InvalidOperationException("Tenant not found or inactive.");

        // Adds under the tenant's setup lock, like the setup exchange and the move (WAS-190). No device count is checked.
        await using var tx = await _centralDb.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await AcquireSetupLockAsync(tenantId, ct).ConfigureAwait(false);

        var rawToken = PrintBridgeTokenHasher.GenerateRawToken();
        var tokenHash = PrintBridgeTokenHasher.HashToken(rawToken);
        var now = DateTime.UtcNow;

        // The attempt is repeated: under the lock, its device is either there or not.
        var existingName = await _centralDb.PrintBridgeDevices
            .AsNoTracking()
            .Where(d => d.Id == deviceId)
            .Select(d => d.Name)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (existingName is not null)
        {
            if (!await RenewUnusedTokenAsync(tenantId, deviceId, tokenHash, ct).ConfigureAwait(false))
                throw new PrintBridgeSetupAttemptClosedException();
            await tx.CommitAsync(ct).ConfigureAwait(false);

            _logger.LogInformation(
                "Print Bridge setup attempt repeated; its unused device got a new token. DeviceId={DeviceId}, TenantId={TenantId}",
                deviceId,
                tenantId);
            return new GeneratePrintBridgeTokenResult(deviceId, rawToken, existingName);
        }

        var device = new PrintBridgeDevice
        {
            Id = deviceId,
            TenantId = tenantId,
            Name = name,
            TokenHash = tokenHash,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now
        };

        _centralDb.PrintBridgeDevices.Add(device);
        await _centralDb.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);

        _logger.LogInformation(
            "Print Bridge device created. DeviceId={DeviceId}, TenantId={TenantId}, DeviceName={DeviceName}",
            device.Id,
            tenantId,
            name);

        return new GeneratePrintBridgeTokenResult(device.Id, rawToken, name);
    }

    public async Task<GeneratePrintBridgeTokenResult?> RenewUnusedDeviceAsync(Guid tenantId, CancellationToken ct)
    {
        // Under the setup lock, so that no other setup adds or takes over a device in between.
        await using var tx = await _centralDb.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await AcquireSetupLockAsync(tenantId, ct).ConfigureAwait(false);

        // The newest first.
        var devices = await ListDevicesAsync(tenantId, ct).ConfigureAwait(false);
        if (devices.Any(d => !d.IsUnused) || devices.FirstOrDefault(d => d.IsActive) is not { } unused)
            return null;

        var rawToken = PrintBridgeTokenHasher.GenerateRawToken();
        if (!await RenewUnusedTokenAsync(tenantId, unused.Id, PrintBridgeTokenHasher.HashToken(rawToken), ct).ConfigureAwait(false))
            return null;
        await tx.CommitAsync(ct).ConfigureAwait(false);

        _logger.LogInformation(
            "Print Bridge setup continued; its unused device got a new token. DeviceId={DeviceId}, TenantId={TenantId}",
            unused.Id,
            tenantId);
        return new GeneratePrintBridgeTokenResult(unused.Id, rawToken, unused.Name);
    }

    /// <summary>
    /// A new token for a device that was never used; false when it is not one any more. The conditions are part of the
    /// write, so a device that connects at this moment keeps the token it connected with.
    /// </summary>
    private async Task<bool> RenewUnusedTokenAsync(Guid tenantId, Guid deviceId, string tokenHash, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        return await _centralDb.PrintBridgeDevices
            .WhereManageable(tenantId)
            .Where(d => d.Id == deviceId && d.IsActive && d.LastSeenAt == null && d.InstallationId == null)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(d => d.TokenHash, tokenHash)
                    .SetProperty(d => d.UpdatedAt, now),
                ct)
            .ConfigureAwait(false) == 1;
    }

    /// <summary>
    /// The tenant's setup lock, held until the caller's transaction ends. The Web panel's create and reactivate take it
    /// before writing, as the setup exchange and the move do (WAS-190). A lock not granted in time fails the request;
    /// nothing is written.
    /// </summary>
    private async Task AcquireSetupLockAsync(Guid tenantId, CancellationToken ct)
    {
        var lockResult = await _tenantLock.AcquireNewDeviceExchangeLockAsync(tenantId, ct).ConfigureAwait(false);
        if (lockResult < 0)
        {
            _logger.LogWarning(
                "Print Bridge device setup lock was not granted. TenantId={TenantId}, LockResult={LockResult}",
                tenantId,
                lockResult);
            throw new InvalidOperationException("The Print Bridge device setup lock was not granted.");
        }
    }

    /// <summary>
    /// The one device id a setup attempt can have. It is derived together with the tenant, so an attempt id from a request
    /// can neither name nor collide with a device of another tenant.
    /// </summary>
    private static Guid DeviceIdOf(Guid tenantId, Guid setupAttemptId)
    {
        Span<byte> source = stackalloc byte[32];
        tenantId.TryWriteBytes(source);
        setupAttemptId.TryWriteBytes(source[16..]);
        return new Guid(SHA256.HashData(source).AsSpan(0, 16));
    }

    private static string NormalizeName(string deviceName)
    {
        var name = (deviceName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
            name = "Print Bridge";
        if (name.Length > 200)
            name = name[..200];
        return name;
    }
}

internal static class PrintBridgeDeviceQueryExtensions
{
    public static IQueryable<PrintBridgeDevice> WhereManageable(
        this IQueryable<PrintBridgeDevice> query,
        Guid tenantId) =>
        query.Where(d => d.TenantId == tenantId && d.RemovedAtUtc == null);
}
