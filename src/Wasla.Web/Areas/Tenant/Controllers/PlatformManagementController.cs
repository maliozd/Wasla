using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Web.Controllers;
using Wasla.Web.Models.PlatformManagement;
using Wasla.Web.PlatformManagement;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// The entry point to platform branch and menu management (WAS-273): one section per platform connection of the tenant.
/// Owner and Manager only, and only for an active Orders tenant; the server checks both on every request. The
/// page itself calls no provider: each branch card reads its branch over HTTP when the page opens and when the operator
/// refreshes it (<see cref="PlatformBranchController"/>). The menu screen (WAS-274) links from here.
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManagePlatformStoreAndMenu)]
[PlatformManagementRequired]
[Route("platform-management")]
public sealed class PlatformManagementController : BaseController
{
    private readonly ICurrentTenantService _currentTenant;
    private readonly IPlatformBranchQuery _branches;
    private readonly IAuthorizationService _authorization;

    public PlatformManagementController(ICurrentTenantService currentTenant, IPlatformBranchQuery branches, IAuthorizationService authorization)
    {
        _currentTenant = currentTenant;
        _branches = branches;
        _authorization = authorization;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var list = await _branches.ListConnectionsAsync(tenant.Id, ct);
        if (!list.Available) return NotFound();

        // The link to the connections page is offered only to whom that page admits (Owner); Manager manages branches
        // and menus but not connections.
        var canManageConnections = (await _authorization.AuthorizeAsync(User, TenantPolicies.CanManageTenantSettings)).Succeeded;

        return View(new PlatformManagementIndexViewModel
        {
            CanManagePlatformConnections = canManageConnections,
            Connections = list.Connections
                .Select(c => new PlatformManagementConnectionViewModel
                {
                    ConnectionId = c.ConnectionId,
                    Platform = c.Platform,
                    IsActive = c.IsActive,
                    SupportsBranch = c.SupportsBranch,
                    SupportsMenu = c.SupportsMenu,
                    MenuUrl = c.IsActive && c.SupportsMenu ? PlatformMenuController.MenuPath(c.ConnectionId) : null,
                    MenuInPartnerPanel = YemeksepetiPartnerPanel.AppliesTo(c),
                    BranchReadUrl = c.IsActive && c.SupportsBranch ? PlatformBranchController.CardPath(c.ConnectionId) : null
                })
                .ToList()
        });
    }
}
