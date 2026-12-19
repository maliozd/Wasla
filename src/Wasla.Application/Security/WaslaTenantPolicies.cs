using Wasla.Domain.Enums;

namespace Wasla.Application.Security;

/// <summary>
/// Tenant authorization policies and the roles each admits, shared by Wasla.Web and Wasla.Api. Both register their
/// policies from <see cref="AllowedRoles"/>, so the same operation admits the same roles in both. Obsolete
/// <see cref="UserRole.Staff"/> is in no policy.
/// </summary>
public static class WaslaTenantPolicies
{
    public const string TenantOwner = nameof(TenantOwner);
    public const string TenantManagerOrOwner = nameof(TenantManagerOrOwner);
    public const string CanManageTenantUsers = nameof(CanManageTenantUsers);
    public const string CanManageTenantSettings = nameof(CanManageTenantSettings);
    public const string CanManagePrintBridgeDevices = nameof(CanManagePrintBridgeDevices);
    public const string CanManageDeviceSecurity = nameof(CanManageDeviceSecurity);
    public const string CanViewOrders = nameof(CanViewOrders);
    public const string CanManageOrders = nameof(CanManageOrders);
    public const string CanManualPrint = nameof(CanManualPrint);
    public const string CanViewLiveScreen = nameof(CanViewLiveScreen);
    public const string CanViewReports = nameof(CanViewReports);
    public const string ManagePlatformConnections = nameof(ManagePlatformConnections);

    /// <summary>
    /// The platform branch and menu screens and every branch status or product sale status write (WAS-268). Owner and
    /// Manager (owner decision 2026-11-29). It is not <see cref="ManagePlatformConnections"/>: connections and their
    /// credentials stay with <see cref="CanManageTenantSettings"/>. An entry point also checks the rollout gate and the
    /// tenant's Orders assignment on the server (<c>IPlatformManagementGate</c>); this policy does not.
    /// </summary>
    public const string CanManagePlatformStoreAndMenu = nameof(CanManagePlatformStoreAndMenu);

    /// <summary>Any current tenant user with an assignable role, whatever that role is.</summary>
    public const string AuthenticatedTenantUser = nameof(AuthenticatedTenantUser);

    public static IReadOnlyDictionary<string, IReadOnlyList<UserRole>> AllowedRoles { get; } =
        new Dictionary<string, IReadOnlyList<UserRole>>(StringComparer.Ordinal)
        {
            [TenantOwner] = [UserRole.Owner],
            [TenantManagerOrOwner] = [UserRole.Owner, UserRole.Manager],
            [CanManageTenantUsers] = [UserRole.Owner],
            [CanManageTenantSettings] = [UserRole.Owner],
            [CanManagePrintBridgeDevices] = [UserRole.Owner],
            [CanManageDeviceSecurity] = [UserRole.Owner],
            [CanViewOrders] = [UserRole.Owner, UserRole.Manager, UserRole.Kitchen, UserRole.Cashier, UserRole.Viewer],
            [CanManageOrders] = [UserRole.Owner, UserRole.Manager, UserRole.Kitchen, UserRole.Cashier],
            [CanManualPrint] = [UserRole.Owner, UserRole.Manager, UserRole.Cashier],
            [CanViewLiveScreen] = [UserRole.Owner, UserRole.Manager, UserRole.Kitchen, UserRole.Cashier, UserRole.Viewer],
            [CanViewReports] = [UserRole.Owner, UserRole.Manager, UserRole.Viewer],
            [ManagePlatformConnections] = [UserRole.Owner],
            [CanManagePlatformStoreAndMenu] = [UserRole.Owner, UserRole.Manager],
            [AuthenticatedTenantUser] = [UserRole.Owner, UserRole.Manager, UserRole.Kitchen, UserRole.Cashier, UserRole.Viewer]
        };
}
