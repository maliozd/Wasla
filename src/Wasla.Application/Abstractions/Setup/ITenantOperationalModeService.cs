namespace Wasla.Application.Abstractions.Setup;

/// <summary>Reads the tenant's automation settings, in one query and without a write.</summary>
public interface ITenantOperationalModeService
{
    /// <summary>
    /// The mode and the saved automation settings, from one read of the settings row; a tenant without a settings row
    /// has <see cref="TenantAutomationStatus.WithoutSettings"/>. Read-only.
    /// </summary>
    Task<TenantAutomationStatus> GetAutomationStatusAsync(Guid tenantId, CancellationToken ct);
}
