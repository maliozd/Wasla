using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Web.Controllers;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// Serves the current tenant's restaurant logo to every role that may open the Live Screen. The tenant comes from
/// server-side tenant resolution, so a request on one tenant's host can only ever read that tenant's logo.
/// Pages link the logo as <c>/restaurant-logo?v={version}</c>, where the version is a hash of the image
/// (<see cref="VersionedImageResponse"/>).
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanViewLiveScreen)]
[Route("restaurant-logo")]
public sealed class RestaurantLogoController : BaseController
{
    private readonly ICurrentTenantService _currentTenant;
    private readonly IRestaurantLogoService _logos;

    public RestaurantLogoController(ICurrentTenantService currentTenant, IRestaurantLogoService logos)
    {
        _currentTenant = currentTenant;
        _logos = logos;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index([FromQuery(Name = "v")] string? version, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var logo = await _logos.GetAsync(tenant.Id, ct).ConfigureAwait(false);
        return VersionedImageResponse.For(this, logo?.Content, logo?.ContentType, logo?.Version, version);
    }
}
