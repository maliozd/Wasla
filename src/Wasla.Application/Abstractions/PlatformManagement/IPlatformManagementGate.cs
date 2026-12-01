namespace Wasla.Application.Abstractions.PlatformManagement;

/// <summary>
/// The rollout gate of platform branch and menu management (WAS-268; decision record
/// <c>docs/integrations/platform-store-management.md</c>, "Roles and rollout gate"). It is configuration, section
/// <c>Wasla:PlatformManagement</c>: off by default, with an allowlist of tenant ids. Web and Worker read the same values
/// once, at startup, so a change takes effect when they restart.
/// </summary>
/// <remarks>
/// Every Web entry point and every Worker round asks it before anything else, on the server; a hidden button is not
/// the check. It does not replace the <c>CanManagePlatformStoreAndMenu</c> policy, and it does not check the platform
/// connection or the platform's capability: the caller checks those for the connection it uses.
/// </remarks>
public interface IPlatformManagementGate
{
    /// <summary>
    /// The tenants inside the gate: the allowlist while the gate is enabled, otherwise none. Configuration only; nothing
    /// is read. A Worker round visits only these tenants, and still checks each with <see cref="CheckTenantAsync"/>.
    /// </summary>
    IReadOnlySet<Guid> OpenTenantIds { get; }

    /// <summary>
    /// Whether the tenant may use platform branch and menu management now. The gate first: a tenant outside it is
    /// refused without any read. Then whether the tenant is active and assigned to Wasla Orders, read again from
    /// CentralDb (AGENTS.md 5.5), so a tenant that is missing, inactive, on POS or between the products is refused, also
    /// inside the tenant-resolution cache window and in a Worker round, which does not resolve the tenant.
    /// </summary>
    Task<PlatformManagementTenantAccess> CheckTenantAsync(Guid tenantId, CancellationToken ct);
}

/// <summary>The answer of <see cref="IPlatformManagementGate.CheckTenantAsync"/>. Only <see cref="Allowed"/> admits.</summary>
public enum PlatformManagementTenantAccess
{
    /// <summary>The gate is off, or the tenant is not on its allowlist. The default value, so an unset answer refuses.</summary>
    OutsideGate = 0,

    /// <summary>Inside the gate, but not a tenant Wasla Orders works for now: missing, inactive, on POS or between the products.</summary>
    NotOrdersTenant = 1,

    /// <summary>Inside the gate and assigned to Wasla Orders.</summary>
    Allowed = 2
}
