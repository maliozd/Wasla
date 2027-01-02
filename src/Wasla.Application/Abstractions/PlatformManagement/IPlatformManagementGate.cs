namespace Wasla.Application.Abstractions.PlatformManagement;

/// <summary>
/// The tenant check of platform branch and menu management (decision record
/// <c>docs/integrations/platform-store-management.md</c>, "Roles and tenant check"): an active Wasla Orders tenant whose
/// package includes it (owner, 2027-01-02: Pro and Enterprise). A Starter business closes its store on the platform's own
/// panel.
/// </summary>
/// <remarks>
/// Every Web entry point, every branch read and every new command asks <see cref="CheckUseAsync"/> before anything else, on
/// the server; a hidden button is not the check. The Worker asks <see cref="CheckTenantAsync"/>, without the package: a
/// command that was sent before a change to Starter is still followed to its end. So does the menu read
/// (<see cref="IPlatformMenuQuery"/>), which also fills the menu of the restaurant's own order page; the menu screen itself
/// is closed by its entry. It does not replace the <c>CanManagePlatformStoreAndMenu</c> policy, and it does not check the platform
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

    /// <summary>
    /// Whether the business may see and manage its branches and menus now: <see cref="CheckTenantAsync"/>, and its package
    /// includes it (<see cref="Plans.IPackageGate"/>).
    /// </summary>
    Task<PlatformManagementTenantAccess> CheckUseAsync(Guid tenantId, CancellationToken ct);
}

/// <summary>The answer of <see cref="IPlatformManagementGate"/>. Only <see cref="Allowed"/> admits.</summary>
public enum PlatformManagementTenantAccess
{
    /// <summary>
    /// Not a tenant Wasla Orders works for now: missing, inactive, on POS or between the products. The default value, so
    /// an unset answer refuses.
    /// </summary>
    NotOrdersTenant = 0,

    /// <summary>An active tenant assigned to Wasla Orders and, for <see cref="IPlatformManagementGate.CheckUseAsync"/>, with a package that includes it.</summary>
    Allowed = 1,

    /// <summary>An active Orders tenant whose package does not include it. Only from <see cref="IPlatformManagementGate.CheckUseAsync"/>.</summary>
    NotInPackage = 2
}
