using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Tenant;

namespace Wasla.Web.Security;

public interface ITenantNavigationAuthorizationService
{
    Task<TenantNavigationPermissions> GetPermissionsAsync(ClaimsPrincipal user);
}

public sealed record TenantNavigationPermissions(
    bool CanViewReports,
    bool CanViewOrders,
    bool CanManageOrders,
    bool CanViewLiveScreen,
    bool CanManualPrint,
    bool CanManageTenantUsers,
    bool CanManageTenantSettings,
    bool CanManagePrintBridgeDevices,
    bool CanManageDeviceSecurity,
    bool CanManageOrderSettings,
    // Guided setup and order training are Owner-only (TenantOwner policy); every guided-setup endpoint enforces the same policy.
    bool CanUseGuidedSetup = false,
    // Branch and menu management (WAS-273): the CanManagePlatformStoreAndMenu policy and a tenant on the rollout gate's
    // allowlist. Showing the link is not the check: every entry point checks the policy, the gate and the Orders assignment.
    bool CanManagePlatformStoreAndMenu = false,
    // The signed-in user's own Account settings (WAS-301): every role, through the same "Setup and settings" link.
    bool CanOpenAccountSettings = false)
{
    /// <summary>The sidebar's "Receipt printing" group: Print Bridge devices, device setup, receipt and printer settings.</summary>
    public bool CanViewAnyReceiptPrintingLink => CanManagePrintBridgeDevices || CanManageDeviceSecurity || CanManageTenantSettings;

    /// <summary>The sidebar's "Setup and settings" group: platform connections, branch details, users, order and account settings.</summary>
    public bool CanViewAnySettingsLink =>
        CanManageOrderSettings ||
        CanManageTenantSettings ||
        CanManageTenantUsers ||
        CanOpenAccountSettings;
}

public sealed class TenantNavigationAuthorizationService : ITenantNavigationAuthorizationService
{
    private readonly IAuthorizationService _authorization;
    private readonly IPlatformManagementGate? _platformManagementGate;
    private readonly ICurrentTenantService? _currentTenant;

    /// <param name="platformManagementGate">
    /// The rollout gate of branch and menu management; without it (or <paramref name="currentTenant"/>) the link is hidden.
    /// Only its configured allowlist is read here, so drawing the navigation reads no database.
    /// </param>
    public TenantNavigationAuthorizationService(
        IAuthorizationService authorization,
        IPlatformManagementGate? platformManagementGate = null,
        ICurrentTenantService? currentTenant = null)
    {
        _authorization = authorization;
        _platformManagementGate = platformManagementGate;
        _currentTenant = currentTenant;
    }

    public async Task<TenantNavigationPermissions> GetPermissionsAsync(ClaimsPrincipal user)
    {
        var canViewReports = await IsAuthorizedAsync(user, TenantPolicies.CanViewReports).ConfigureAwait(false);
        var canViewOrders = await IsAuthorizedAsync(user, TenantPolicies.CanViewOrders).ConfigureAwait(false);
        var canManageOrders = await IsAuthorizedAsync(user, TenantPolicies.CanManageOrders).ConfigureAwait(false);
        var canViewLiveScreen = await IsAuthorizedAsync(user, TenantPolicies.CanViewLiveScreen).ConfigureAwait(false);
        var canManualPrint = await IsAuthorizedAsync(user, TenantPolicies.CanManualPrint).ConfigureAwait(false);
        var canManageTenantUsers = await IsAuthorizedAsync(user, TenantPolicies.CanManageTenantUsers).ConfigureAwait(false);
        var canManageTenantSettings = await IsAuthorizedAsync(user, TenantPolicies.CanManageTenantSettings).ConfigureAwait(false);
        var canManagePrintBridgeDevices = await IsAuthorizedAsync(user, TenantPolicies.CanManagePrintBridgeDevices).ConfigureAwait(false);
        var canManageDeviceSecurity = await IsAuthorizedAsync(user, TenantPolicies.CanManageDeviceSecurity).ConfigureAwait(false);
        var canManageOrderSettings = await IsAuthorizedAsync(user, TenantPolicies.TenantManagerOrOwner).ConfigureAwait(false);
        var canUseGuidedSetup = await IsAuthorizedAsync(user, TenantPolicies.TenantOwner).ConfigureAwait(false);
        var canOpenAccountSettings = await IsAuthorizedAsync(user, TenantPolicies.AuthenticatedTenantUser).ConfigureAwait(false);
        var tenantId = _currentTenant?.CurrentTenant?.Id;
        var canManagePlatformStoreAndMenu = tenantId is { } id
            && _platformManagementGate?.OpenTenantIds.Contains(id) == true
            && await IsAuthorizedAsync(user, TenantPolicies.CanManagePlatformStoreAndMenu).ConfigureAwait(false);

        return new TenantNavigationPermissions(
            canViewReports,
            canViewOrders,
            canManageOrders,
            canViewLiveScreen,
            canManualPrint,
            canManageTenantUsers,
            canManageTenantSettings,
            canManagePrintBridgeDevices,
            canManageDeviceSecurity,
            canManageOrderSettings,
            canUseGuidedSetup,
            canManagePlatformStoreAndMenu,
            canOpenAccountSettings);
    }

    private async Task<bool> IsAuthorizedAsync(ClaimsPrincipal user, string policy) =>
        (await _authorization.AuthorizeAsync(user, resource: null, policyName: policy).ConfigureAwait(false)).Succeeded;
}
