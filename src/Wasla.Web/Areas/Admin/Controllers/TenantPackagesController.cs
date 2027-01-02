using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Plans;
using Wasla.Application.Security;
using Wasla.Domain.Enums;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Admin.Controllers;

/// <summary>
/// A Central Admin changes a business's package (WAS-430), from the business's page (<c>Tenants/_TenantPackage.cshtml</c>),
/// which asks before it goes to Starter.
/// </summary>
[Area(AreaNames.Admin)]
[Authorize(AuthenticationSchemes = AuthSchemes.CentralAdmin)]
[AdminNotFoundPage]
[Route("admin/restaurants/{id:guid}/package")]
public sealed class TenantPackagesController(ITenantPackageService packages, IStringLocalizer<SharedResource> localizer) : Controller
{
    [ValidateAntiForgeryToken]
    [HttpPost("")]
    public async Task<IActionResult> Set(Guid id, [FromForm] TenantPackage? package, CancellationToken ct)
    {
        if (!CentralAdminSessionClaims.TryRead(User, out var session))
            return Forbid(AuthSchemes.CentralAdmin);
        if (package is not { } chosen)
            return BadRequest();

        var result = await packages.SetAsync(id, chosen, TenantPackageActor.CentralAdmin(session.AdminUserId), ct);
        switch (result.Outcome)
        {
            case TenantPackageOutcome.InvalidPackage:
                return BadRequest();
            case TenantPackageOutcome.TenantNotFound:
                return NotFound(localizer["Admin.RestaurantNotFound"].Value);
            case TenantPackageOutcome.NotOrdersTenant:
                // The page offers no choice there; this answers a request made without it.
                return Conflict(localizer["Admin.Package.NotOrders"].Value);
            case TenantPackageOutcome.Changed:
                TempData[TenantsController.SuccessKey] = localizer["Admin.Package.Saved", localizer[$"Admin.Package.{chosen}"].Value].Value;
                break;
        }

        return RedirectToAction(nameof(TenantsController.Details), "Tenants", new { id });
    }
}
