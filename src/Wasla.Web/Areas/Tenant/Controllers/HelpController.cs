using System.Data.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.Orders;
using Wasla.Web.Controllers;
using Wasla.Web.DevelopmentTools;
using Wasla.Web.Models.Help;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// Help and Guides: permanent, readable documentation for every tenant role. Each role sees the topics of the pages and
/// actions its policies allow (<see cref="HelpTopics"/>, WAS-291). In local Development only, an Owner also sees a separate
/// "Development tools" section (the temporary test-tenant reset).
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanViewOrders)]
[Route("help")]
public sealed class HelpController : BaseController
{
    private readonly ITenantNavigationAuthorizationService _navigation;
    private readonly IAuthorizationService _authorization;
    private readonly ICurrentTenantService _currentTenant;
    private readonly IWebHostEnvironment _environment;
    private readonly DevelopmentToolsOptions _developmentTools;

    public HelpController(
        ITenantNavigationAuthorizationService navigation,
        IAuthorizationService authorization,
        ICurrentTenantService currentTenant,
        IWebHostEnvironment environment,
        IOptions<DevelopmentToolsOptions> developmentTools)
    {
        _navigation = navigation;
        _authorization = authorization;
        _currentTenant = currentTenant;
        _environment = environment;
        _developmentTools = developmentTools.Value;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index([FromServices] IPlatformManagementGate platformManagement, CancellationToken ct)
    {
        var permissions = await _navigation.GetPermissionsAsync(User);
        return View("Index", new HelpPageViewModel
        {
            Permissions = permissions,
            CanOpenStoreStatus = permissions.CanManagePlatformStoreAndMenu && await IsStoreStatusOpenAsync(platformManagement, ct),
            DeliveredWindowMinutes = (int)LiveScreenVisibility.RecentDeliveredWindow.TotalMinutes,
            DevelopmentTenantResetSlug = await DevelopmentTenantResetSlugAsync()
        });
    }

    /// <summary>The tenant and package check of the Store status page. When it cannot be read, Help leaves that page out.</summary>
    private async Task<bool> IsStoreStatusOpenAsync(IPlatformManagementGate gate, CancellationToken ct)
    {
        if (_currentTenant.CurrentTenant is not { } tenant)
            return false;

        try
        {
            return await gate.CheckUseAsync(tenant.Id, ct) == PlatformManagementTenantAccess.Allowed;
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or TimeoutException)
        {
            return false;
        }
    }

    /// <summary>The slug to type for the reset, or null when the tool must not be shown to this user.</summary>
    private async Task<string?> DevelopmentTenantResetSlugAsync()
    {
        if (!DevelopmentToolsAvailability.IsTenantResetAvailable(_environment, _developmentTools))
            return null;

        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null)
            return null;

        var owner = await _authorization.AuthorizeAsync(User, TenantPolicies.TenantOwner);
        return owner.Succeeded ? tenant.Slug : null;
    }
}
