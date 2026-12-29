namespace Wasla.Application.Abstractions.Setup;

public interface ITenantSetupStatusService
{
    Task<TenantSetupStatus> GetAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// Ends the start card for the whole business, for good. A second call keeps the first time. Returns false when it could
    /// not be stored.
    /// </summary>
    Task<bool> CompleteGuidanceAsync(Guid tenantId, CancellationToken ct);
}
