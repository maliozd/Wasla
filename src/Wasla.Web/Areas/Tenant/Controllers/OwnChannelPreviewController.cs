using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Web.Controllers;
using Wasla.Web.Models.OwnChannel;
using Wasla.Web.OwnChannel;
using Wasla.Web.Routing;
using Wasla.Web.Security;
using Wasla.Web.Ui;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// The restaurant's own look at its order page before customers can open it (WAS-410): the real page's view with its logo, menu,
/// photos and hours. Owner and Manager of a business with the right; for everybody else the page stays what
/// <see cref="StorefrontController"/> answers. It places no order, whatever the page sends.
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.TenantManagerOrOwner)]
[OwnChannelRequired]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("own-channel/preview")]
public sealed class OwnChannelPreviewController(
    ICurrentTenantService currentTenant,
    IOwnChannelStorefront storefront,
    IRestaurantLogoService logos,
    IStringLocalizer<SharedResource> localizer) : BaseController
{
    /// <summary>The code of the refusal; the page's script shows its message and keeps the basket.</summary>
    private const string PreviewCode = "Preview";

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var tenant = currentTenant.CurrentTenant!;
        var page = await storefront.PreviewAsync(tenant.Id, ct);
        var logo = await logos.GetCurrentAsync(tenant.Id, ct);
        var header = new StorefrontHeaderModel(tenant.Name, Url.RestaurantLogo(logo?.Version), localizer.TodayText(page.Today));
        return View("~/Areas/Tenant/Views/Storefront/Index.cshtml", new StorefrontPageModel(header, page, IsPreview: true));
    }

    [ValidateAntiForgeryToken]
    [HttpPost("order")]
    public IActionResult Order() => Conflict(new StorefrontRefusal(PreviewCode, localizer["OwnChannel.Preview.Note"].Value));
}
