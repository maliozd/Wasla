namespace Wasla.Application.Abstractions.PlatformManagement;

/// <summary>
/// The tenant check of platform branch and menu management (decision record
/// <c>docs/integrations/platform-store-management.md</c>, "Roles and tenant check"): every active Wasla Orders tenant may
/// use it. No setting or list narrows that (2026-12-23: the store status screen is how a restaurant stops orders, so it is
/// open to every restaurant).
/// </summary>
/// <remarks>
/// Every Web entry point and every Worker round asks it before anything else, on the server; a hidden button is not
/// the check. It does not replace the <c>CanManagePlatformStoreAndMenu</c> policy, and it does not check the platform
/// connection or the platform's capability: the caller checks those for the connection it uses.
/// </remarks>
public interface IPlatformManagementGate
{
    /// <summary>
    /// The tenants a Worker round visits: every active tenant assigned to Wasla Orders, read from CentralDb on every call
    /// (<see cref="Tenant.ITenantProductReader.ListActiveOrdersTenantIdsAsync"/>). The round still checks each with
    /// <see cref="CheckTenantAsync"/>, as a tenant can leave Orders after the list was read.
    /// </summary>
    Task<IReadOnlyList<Guid>> ListTenantsAsync(CancellationToken ct);

    /// <summary>
    /// Whether the tenant may use platform branch and menu management now: it is active and assigned to Wasla Orders,
    /// read again from CentralDb (AGENTS.md 5.5), so a tenant that is missing, inactive, on POS or between the products is
    /// refused, also inside the tenant-resolution cache window and in a Worker round, which does not resolve the tenant.
    /// </summary>
    Task<PlatformManagementTenantAccess> CheckTenantAsync(Guid tenantId, CancellationToken ct);
}

/// <summary>The answer of <see cref="IPlatformManagementGate.CheckTenantAsync"/>. Only <see cref="Allowed"/> admits.</summary>
public enum PlatformManagementTenantAccess
{
    /// <summary>
    /// Not a tenant Wasla Orders works for now: missing, inactive, on POS or between the products. The default value, so
    /// an unset answer refuses.
    /// </summary>
    NotOrdersTenant = 0,

    /// <summary>An active tenant assigned to Wasla Orders.</summary>
    Allowed = 1
}
