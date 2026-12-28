using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Application.Security;
using Wasla.Domain.Enums;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Admin.Controllers;

/// <summary>
/// A Central Admin opens, changes or closes a business's courier package (WAS-381), from the business's page
/// (<c>Tenants/_CourierPackage.cshtml</c>).
/// </summary>
[Area(AreaNames.Admin)]
[Authorize(AuthenticationSchemes = AuthSchemes.CentralAdmin)]
[AdminNotFoundPage]
[Route("admin/restaurants/{id:guid}/courier-package")]
public sealed class CourierPackagesController(ICourierPackageService packages, IStringLocalizer<SharedResource> localizer) : Controller
{
    [ValidateAntiForgeryToken]
    [HttpPost("")]
    public async Task<IActionResult> Set(Guid id, [FromForm] CourierPackage? package, CancellationToken ct)
    {
        if (!CentralAdminSessionClaims.TryRead(User, out var session))
            return Forbid(AuthSchemes.CentralAdmin);
        if (package is not { } chosen)
            return BadRequest();

        var result = await packages.SetAsync(id, chosen, CourierPackageActor.CentralAdmin(session.AdminUserId), ct);
        switch (result.Outcome)
        {
            case CourierPackageOutcome.InvalidPackage:
                return BadRequest();
            case CourierPackageOutcome.TenantNotFound:
                return NotFound(localizer["Admin.RestaurantNotFound"].Value);
            case CourierPackageOutcome.NotOrdersTenant:
                // The page offers no choice there; this answers a request made without it.
                return Conflict(localizer["Admin.CourierPackage.NotOrders"].Value);
            case CourierPackageOutcome.Changed:
                TempData[TenantsController.SuccessKey] = localizer["Admin.CourierPackage.Saved", localizer[$"Admin.CourierPackage.{chosen}"].Value].Value;
                break;
        }

        return RedirectToAction(nameof(TenantsController.Details), "Tenants", new { id });
    }
}
