using System.Data.Common;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Plans;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Domain.Enums;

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
    // Branch and menu management (WAS-273): the CanManagePlatformStoreAndMenu policy in a resolved tenant. Showing the link
    // is not the check: every entry point checks the policy and the tenant's Orders assignment.
    bool CanManagePlatformStoreAndMenu = false,
    // The signed-in user's own Account settings (WAS-301): every role, through the same "Setup and settings" link.
    bool CanOpenAccountSettings = false,
    // Deliveries: whoever may manage orders, in a tenant whose courier module is open. Every entry point checks both again,
    // and the Couriers tab also asks for the Owner (WAS-381).
    bool CanOpenDeliveries = false,
    // The restaurant's own order page (WAS-412): Owner and Manager, in a tenant that has the right. Every entry point checks
    // both again.
    bool CanManageOwnChannel = false,
    // The introduction of the own order page (WAS-410): the Owner, while the channel is released and the tenant has no right,
    // also after the Wasla team ended it. The page checks it again.
    bool CanOpenOwnChannel = false,
    // The business's package, asked for a user with a link that it may close; null when nobody asked or it could not be read,
    // and then no link is marked. Every entry point asks for the package itself.
    TenantPackage? Package = null)
{
    /// <summary>The package is known and does not include the feature: its links carry the quiet "Pro" mark.</summary>
    public bool IsNotInPackage(PackageFeature feature) => Package is { } package && !package.Includes(feature);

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
    private readonly IOwnChannelGate? _ownChannel;
    private readonly IPackageGate? _packages;
    private readonly ILogger? _logger;

    /// <param name="currentTenant">
    /// The resolved tenant; without one the branch and menu management link is hidden. Drawing that link reads no
    /// database: the entry points check the tenant's Orders assignment.
    /// </param>
    /// <param name="courierModule">
    /// Asked for a user who may manage orders, one CentralDb read per page: a business without the courier package must not see
    /// the link, and a change of the package shows with the next page. Without it the link is hidden.
    /// </param>
    /// <param name="packages">The business's package, one read for a user with a reports or a store and menu link, so a change shows with the next page.</param>
    /// <param name="ownChannel">The same for the own order channel, asked for an Owner or a Manager, and with the same one read for the Owner's introduction.</param>
    public TenantNavigationAuthorizationService(
        IAuthorizationService authorization,
        ICurrentTenantService? currentTenant = null,
        ICourierModuleGate? courierModule = null,
        IOwnChannelGate? ownChannel = null,
        IPackageGate? packages = null,
        ILogger<TenantNavigationAuthorizationService>? logger = null)
    {
        _authorization = authorization;
        _currentTenant = currentTenant;
        _courierModule = courierModule;
        _ownChannel = ownChannel;
        _packages = packages;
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
        var canOpenAccountSettings = await IsAuthorizedAsync(user, TenantPolicies.AuthenticatedTenantUser).ConfigureAwait(false);
        var canManagePlatformStoreAndMenu = _currentTenant?.CurrentTenant is not null
            && await IsAuthorizedAsync(user, TenantPolicies.CanManagePlatformStoreAndMenu).ConfigureAwait(false);

        var canOpenDeliveries = canManageOrders && _courierModule is not null
            && await AskAsync(_courierModule.IsOpenAsync, "courier package").ConfigureAwait(false);
        var ownChannel = canManageOrderSettings && _ownChannel is not null
            ? await AskAsync(_ownChannel.GetAccessAsync, "own channel right").ConfigureAwait(false)
            : OwnChannelAccess.None;
        var package = (canViewReports || canManagePlatformStoreAndMenu) && _packages is not null
            ? await AskAsync(async (id, ct) => await _packages.GetPackageAsync(id, ct).ConfigureAwait(false) ?? default, "package").ConfigureAwait(false)
            : default;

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
            canManagePlatformStoreAndMenu,
            canOpenAccountSettings,
            canOpenDeliveries,
            CanManageOwnChannel: ownChannel == OwnChannelAccess.Open,
            CanOpenOwnChannel: canManageTenantSettings && ownChannel is (OwnChannelAccess.Offered or OwnChannelAccess.Ended),
            Package: package == default ? null : package);
    }

    /// <summary>A CentralDb that does not answer hides the link (or the package's mark); it must not take every page down with it.</summary>
    private async Task<T> AskAsync<T>(Func<Guid, CancellationToken, Task<T>> ask, string addOn)
        where T : struct
    {
        if (_currentTenant?.CurrentTenant is not { } tenant)
            return default;

        try
        {
            return await ask(tenant.Id, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or TimeoutException)
        {
            _logger?.LogWarning("The {AddOn} could not be read for the navigation ({ExceptionType}). TenantId={TenantId}", addOn, ex.GetType().Name, tenant.Id);
            return default;
        }
    }

    private async Task<bool> IsAuthorizedAsync(ClaimsPrincipal user, string policy) =>
        (await _authorization.AuthorizeAsync(user, resource: null, policyName: policy).ConfigureAwait(false)).Succeeded;
}
