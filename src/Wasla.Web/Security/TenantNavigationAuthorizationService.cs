using System.Data.Common;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Wasla.Application.Abstractions.Deliveries;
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
    // Branch and menu management (WAS-273): the CanManagePlatformStoreAndMenu policy in a resolved tenant. Showing the link
    // is not the check: every entry point checks the policy and the tenant's Orders assignment.
    bool CanManagePlatformStoreAndMenu = false,
    // The signed-in user's own Account settings (WAS-301): every role, through the same "Setup and settings" link.
    bool CanOpenAccountSettings = false,
    // Deliveries: whoever may manage orders, in a tenant whose courier module is open. Every entry point checks both again,
    // and the Couriers tab also asks for the Owner (WAS-381).
    bool CanOpenDeliveries = false)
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
    private readonly ICurrentTenantService? _currentTenant;
    private readonly ICourierModuleGate? _courierModule;
    private readonly ILogger? _logger;

    /// <param name="currentTenant">
    /// The resolved tenant; without one the branch and menu management link is hidden. Drawing that link reads no
    /// database: the entry points check the tenant's Orders assignment.
    /// </param>
    /// <param name="courierModule">
    /// Asked for a user who may manage orders, one CentralDb read per page: a business without the courier package must not see
    /// the link, and a change of the package shows with the next page. Without it the link is hidden.
    /// </param>
    public TenantNavigationAuthorizationService(
        IAuthorizationService authorization,
        ICurrentTenantService? currentTenant = null,
        ICourierModuleGate? courierModule = null,
        ILogger<TenantNavigationAuthorizationService>? logger = null)
    {
        _authorization = authorization;
        _currentTenant = currentTenant;
        _courierModule = courierModule;
        _logger = logger;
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
        var canManagePlatformStoreAndMenu = _currentTenant?.CurrentTenant is not null
            && await IsAuthorizedAsync(user, TenantPolicies.CanManagePlatformStoreAndMenu).ConfigureAwait(false);

        var canOpenDeliveries = canManageOrders && await IsCourierModuleOpenAsync().ConfigureAwait(false);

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
            canOpenAccountSettings,
            canOpenDeliveries);
    }

    /// <summary>A CentralDb that does not answer hides the link; it must not take every page down with it.</summary>
    private async Task<bool> IsCourierModuleOpenAsync()
    {
        if (_courierModule is null || _currentTenant?.CurrentTenant is not { } tenant)
            return false;

        try
        {
            return await _courierModule.IsOpenAsync(tenant.Id, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or TimeoutException)
        {
            _logger?.LogWarning("The courier package could not be read for the navigation ({ExceptionType}). TenantId={TenantId}", ex.GetType().Name, tenant.Id);
            return false;
        }
    }

    private async Task<bool> IsAuthorizedAsync(ClaimsPrincipal user, string policy) =>
        (await _authorization.AuthorizeAsync(user, resource: null, policyName: policy).ConfigureAwait(false)).Succeeded;
}
