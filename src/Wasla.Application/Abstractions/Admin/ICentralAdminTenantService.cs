namespace Wasla.Application.Abstractions.Admin;

public interface ICentralAdminTenantService
{
    /// <summary>Activates or deactivates a tenant and logs which Central Admin did it.</summary>
    Task<TenantActiveStateResult> SetTenantActiveStateAsync(Guid tenantId, bool isActive, Guid adminUserId, CancellationToken ct);
}

public enum TenantActiveStateOutcome
{
    NotFound = 0,

    /// <summary>The tenant already had the requested state; nothing was written.</summary>
    Unchanged = 1,

    Changed = 2
}

/// <param name="TenantName">The tenant's name; null when the tenant was not found.</param>
public sealed record TenantActiveStateResult(TenantActiveStateOutcome Outcome, string? TenantName);
