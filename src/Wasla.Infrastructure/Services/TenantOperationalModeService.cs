using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Plans;
using Wasla.Application.Abstractions.Setup;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// What runs by itself now: the tenant's automation settings from the settings row (no row means that both are off), and
/// automatic approval only while the business's package includes it.
/// </summary>
public sealed class TenantOperationalModeService : ITenantOperationalModeService
{
    private readonly ITenantDbContextFactory _tenantDbs;
    private readonly IPackageGate _packages;

    public TenantOperationalModeService(ITenantDbContextFactory tenantDbs, IPackageGate packages)
    {
        _tenantDbs = tenantDbs;
        _packages = packages;
    }

    public async Task<TenantAutomationStatus> GetAutomationStatusAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await _tenantDbs.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var saved = await ReadWithOwnPageAsync(db, ct).ConfigureAwait(false);
        return saved.AutoApproveConfigured
            && !await _packages.IncludesAsync(tenantId, PackageFeature.AutomaticApproval, ct).ConfigureAwait(false)
                ? saved with { AutoApproveConfigured = false }
                : saved;
    }

    /// <summary>
    /// The saved flags, and in the same query whether the restaurant's own order page is off, which the Live Screen shows
    /// (WAS-410). Order intake reads only the flags (<see cref="TenantOperationalModes.ReadAutomationStatusAsync"/>).
    /// </summary>
    private static async Task<TenantAutomationStatus> ReadWithOwnPageAsync(TenantDbContext db, CancellationToken ct) =>
        await db.TenantOperationalSettings
            .AsNoTracking()
            .Where(settings => settings.Id == TenantOperationalModes.SettingsId)
            .Select(settings => new TenantAutomationStatus(settings.AutoApproveNewOrders, settings.AutoPrintReceiptOnAutoApprove)
            {
                OwnPageIsOff = db.OwnChannelSettings.Any(page => !page.IsPublished)
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false)
        ?? TenantAutomationStatus.WithoutSettings with
        {
            OwnPageIsOff = await db.OwnChannelSettings.AnyAsync(page => !page.IsPublished, ct).ConfigureAwait(false)
        };
}

/// <summary>The tenant's settings row: what a new tenant starts with, and one read of its automations.</summary>
public static class TenantOperationalModes
{
    /// <summary>The settings singleton's id, as every settings service uses it.</summary>
    public static readonly Guid SettingsId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    /// <summary>One read of the settings row: the saved automation flags. Never writes.</summary>
    public static async Task<TenantAutomationStatus> ReadAutomationStatusAsync(TenantDbContext db, CancellationToken ct)
    {
        var status = await db.TenantOperationalSettings
            .AsNoTracking()
            .Where(settings => settings.Id == SettingsId)
            .Select(settings => new TenantAutomationStatus(
                settings.AutoApproveNewOrders,
                settings.AutoPrintReceiptOnAutoApprove))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return status ?? TenantAutomationStatus.WithoutSettings;
    }

    /// <summary>The settings row of a tenant that has just been provisioned: the default settings (no automatic approval or receipt), Live.</summary>
    public static TenantOperationalSettings NewTenantSettings(DateTime nowUtc) =>
        new()
        {
            Id = SettingsId,
            OperationalMode = TenantOperationalMode.Live,
            CreatedAt = nowUtc,
            UpdatedAt = nowUtc
        };

    /// <summary>
    /// Provisioning: writes a new tenant's settings row. Adds it only when there is none, so a repeated provisioning
    /// run keeps what the restaurant saved. Returns whether the row was added.
    /// </summary>
    public static async Task<bool> EnsureNewTenantSettingsAsync(TenantDbContext db, DateTime nowUtc, CancellationToken ct)
    {
        var exists = await db.TenantOperationalSettings
            .AnyAsync(settings => settings.Id == SettingsId, ct)
            .ConfigureAwait(false);
        if (exists)
            return false;

        db.TenantOperationalSettings.Add(NewTenantSettings(nowUtc));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }
}
