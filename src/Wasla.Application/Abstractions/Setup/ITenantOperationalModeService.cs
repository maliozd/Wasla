namespace Wasla.Application.Abstractions.Setup;

/// <summary>Reads which automations of the tenant run now, without a write.</summary>
public interface ITenantOperationalModeService
{
    /// <summary>
    /// The automation settings, from one read of the settings row; a tenant without a settings row has
    /// <see cref="TenantAutomationStatus.WithoutSettings"/>. Automatic approval that is on but not in the business's package
    /// (<see cref="Plans.IPackageGate"/>) is off here, because it does not run. Read-only.
    /// </summary>
    Task<TenantAutomationStatus> GetAutomationStatusAsync(Guid tenantId, CancellationToken ct);
}
