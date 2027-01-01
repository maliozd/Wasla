using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Security;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Admin.Controllers;

/// <summary>
/// A Central Admin gives or ends a business's right to the own order channel (WAS-412), from the business's page
/// (<c>Tenants/_OwnChannelRight.cshtml</c>).
/// </summary>
[Area(AreaNames.Admin)]
[Authorize(AuthenticationSchemes = AuthSchemes.CentralAdmin)]
[AdminNotFoundPage]
[Route("admin/restaurants/{id:guid}/own-channel")]
public sealed class OwnChannelRightsController(IOwnChannelRightService rights, IStringLocalizer<SharedResource> localizer) : Controller
{
    [ValidateAntiForgeryToken]
    [HttpPost("")]
    public async Task<IActionResult> Set(Guid id, [FromForm] bool? granted, CancellationToken ct)
    {
        if (!CentralAdminSessionClaims.TryRead(User, out var session))
            return Forbid(AuthSchemes.CentralAdmin);
        if (granted is not { } give)
            return BadRequest();

        var result = await rights.SetAsync(id, give, session.AdminUserId, ct);
        switch (result.Outcome)
        {
            case OwnChannelRightOutcome.TenantNotFound:
                return NotFound(localizer["Admin.RestaurantNotFound"].Value);
            case OwnChannelRightOutcome.NotOrdersTenant:
                // The page offers no button there; this answers a request made without it.
                return Conflict(localizer["Admin.OwnChannel.NotOrders"].Value);
            case OwnChannelRightOutcome.Changed:
                TempData[TenantsController.SuccessKey] = localizer[give ? "Admin.OwnChannel.Given" : "Admin.OwnChannel.Ended"].Value;
                break;
        }

        return RedirectToAction(nameof(TenantsController.Details), "Tenants", new { id });
    }
}
