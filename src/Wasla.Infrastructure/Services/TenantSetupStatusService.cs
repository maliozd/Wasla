using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Setup;
using Wasla.Application.Setup;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

public sealed class TenantSetupStatusService : ITenantSetupStatusService
{
    /// <summary>Same singleton row used by operational settings services.</summary>
    private static readonly Guid SettingsSingletonId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly CentralDbContext _central;
    private readonly ITenantDbContextFactory _tenantDbs;
    private readonly TimeProvider _time;
    private readonly ILogger<TenantSetupStatusService> _logger;

    public TenantSetupStatusService(
        CentralDbContext central,
        ITenantDbContextFactory tenantDbs,
        TimeProvider time,
        ILogger<TenantSetupStatusService> logger)
    {
        _central = central;
        _tenantDbs = tenantDbs;
        _time = time;
        _logger = logger;
    }

    public async Task<TenantSetupStatus> GetAsync(Guid tenantId, CancellationToken ct)
    {
        var tenantDb = await ReadTenantDatabaseAsync(tenantId, ct).ConfigureAwait(false);
        var printing = await ReadPrintingAsync(tenantId, ct).ConfigureAwait(false);

        return TenantSetupReadiness.Evaluate(
            new TenantSetupFacts(tenantDb.Platforms, printing, tenantDb.SetupGuidanceCompleted),
            _time.GetUtcNow().UtcDateTime);
    }

    public async Task<bool> CompleteGuidanceAsync(Guid tenantId, CancellationToken ct)
    {
        try
        {
            await using var db = await _tenantDbs.CreateAsync(tenantId, ct).ConfigureAwait(false);
            var row = await db.TenantOperationalSettings
                .FirstOrDefaultAsync(settings => settings.Id == SettingsSingletonId, ct)
                .ConfigureAwait(false);

            var now = _time.GetUtcNow().UtcDateTime;
            if (row is null)
            {
                db.TenantOperationalSettings.Add(new Wasla.Domain.Entities.TenantDb.TenantOperationalSettings
                {
                    Id = SettingsSingletonId,
                    CreatedAt = now,
                    UpdatedAt = now,
                    SetupGuidanceCompletedAtUtc = now
                });
            }
            else if (row.SetupGuidanceCompletedAtUtc is null)
            {
                row.SetupGuidanceCompletedAtUtc = now;
                row.UpdatedAt = now;
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSourceFailure("SetupGuidance", tenantId, ex);
            return false;
        }
    }

    private async Task<TenantDatabaseFacts> ReadTenantDatabaseAsync(
        Guid tenantId,
        CancellationToken ct)
    {
        try
        {
            await using var db = await _tenantDbs.CreateAsync(tenantId, ct).ConfigureAwait(false);
            var platforms = await ReadPlatformsAsync(db, tenantId, ct).ConfigureAwait(false);
            var guidanceCompleted = await ReadGuidanceCompletedAsync(db, tenantId, ct).ConfigureAwait(false);
            return new TenantDatabaseFacts(platforms, guidanceCompleted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSourceFailure("TenantDatabase", tenantId, ex);
            return new TenantDatabaseFacts(
                new PlatformConnectionFacts(false, Array.Empty<PlatformConnectionFact>()),
                false);
        }
    }

    private async Task<PlatformConnectionFacts> ReadPlatformsAsync(
        TenantDbContext db,
        Guid tenantId,
        CancellationToken ct)
    {
        try
        {
            var rows = await db.PlatformConnections
                .AsNoTracking()
                .Select(connection => new
                {
                    connection.Platform,
                    connection.IsActive,
                    connection.StoreId,
                    HasApiKey = connection.EncryptedApiKey != "",
                    HasApiSecret = connection.EncryptedApiSecret != ""
                })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var facts = rows
                .Select(row => new PlatformConnectionFact(
                    row.Platform,
                    row.IsActive,
                    row.StoreId,
                    row.HasApiKey,
                    row.HasApiSecret))
                .ToArray();

            return new PlatformConnectionFacts(true, facts);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSourceFailure("PlatformConnection", tenantId, ex);
            return new PlatformConnectionFacts(false, Array.Empty<PlatformConnectionFact>());
        }
    }

    private async Task<PrintingSetupFacts> ReadPrintingAsync(Guid tenantId, CancellationToken ct)
    {
        try
        {
            // The ids from an index, then the rows by key (WAS-205): see PrintBridgeDeviceRowReads.
            var ids = await PrintBridgeDeviceRowReads.ManageableIdsAsync(_central, tenantId, ct).ConfigureAwait(false);
            var rows = ids.Count == 0
                ? []
                : await PrintBridgeDeviceRowReads.ByIds(_central, ids)
                    .AsNoTracking()
                    .Select(device => new { device.TenantId, device.RemovedAtUtc, device.IsActive, device.LastSeenAt })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

            var devices = rows
                .Where(row => row.TenantId == tenantId && row.RemovedAtUtc is null)
                .Select(row => new PrintingDeviceFact(row.IsActive, row.LastSeenAt))
                .ToArray();

            return new PrintingSetupFacts(true, devices);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSourceFailure("Printing", tenantId, ex);
            return new PrintingSetupFacts(false, Array.Empty<PrintingDeviceFact>());
        }
    }

    private async Task<bool> ReadGuidanceCompletedAsync(
        TenantDbContext db,
        Guid tenantId,
        CancellationToken ct)
    {
        try
        {
            var completedAt = await db.TenantOperationalSettings
                .AsNoTracking()
                .Where(settings => settings.Id == SettingsSingletonId)
                .Select(settings => settings.SetupGuidanceCompletedAtUtc)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);

            return completedAt is not null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSourceFailure("SetupGuidance", tenantId, ex);
            return false;
        }
    }

    private sealed record TenantDatabaseFacts(
        PlatformConnectionFacts Platforms,
        bool SetupGuidanceCompleted);

    private void LogSourceFailure(string source, Guid tenantId, Exception ex) =>
        _logger.LogWarning(
            "Tenant setup status source {Source} failed for tenant {TenantId}: {ExceptionType}",
            source,
            tenantId,
            ex.GetType().Name);
}
