using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.OwnChannel;
using Wasla.Infrastructure.Options;
using Wasla.Web.Controllers;
using Wasla.Web.Models.OwnChannel;
using Wasla.Web.Routing;
using Wasla.Web.Security;
using Wasla.Web.Ui;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// What the restaurant's own order page would look like, with the button that opens its setup (WAS-410). Only for the Owner of a
/// business that does not have the channel, and only while the channel is released; otherwise 404. With the right the address
/// leads to the real pages (<see cref="OwnChannelController"/>), and after the Wasla team ended it, it says so.
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManageTenantSettings)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("own-channel/introduction")]
public sealed class OwnChannelIntroductionController(
    ICurrentTenantService currentTenant,
    IOwnChannelGate gate,
    IOwnChannelRightService rights,
    IOwnChannelPublishingService publishing,
    IOwnChannelPreviewReader previews,
    IRestaurantLogoService logos,
    IOptions<SignupOptions> support,
    IOptions<TenantOnboardingOptions> onboarding,
    IStringLocalizer<SharedResource> localizer) : BaseController
{
    /// <summary>Names the preview's source (<see cref="OwnChannelPreviewSource"/>), so the page can say where the products come from.</summary>
    public const string SourceHeader = "Wasla-Preview-Source";

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        switch (await gate.GetAccessAsync(Tenant.Id, ct))
        {
            case OwnChannelAccess.Offered:
                return View(new OwnChannelIntroductionViewModel(
                    onboarding.Value.OrderPageOf(Tenant.PrimaryDomain).Text,
                    HasLogo: await logos.GetCurrentAsync(Tenant.Id, ct) is not null,
                    PaysYearly: (await publishing.GetAsync(Tenant.Id, ct)).PaysYearly));
            case OwnChannelAccess.Ended:
                return View("Ended", support.Value.SupportEmail);
            case OwnChannelAccess.Open:
                return ToTheSetup();
            default:
                return NotFound();
        }
    }

    [ValidateAntiForgeryToken]
    [HttpPost("open")]
    public async Task<IActionResult> Open(CancellationToken ct)
    {
        if (!await rights.OpenAsync(Tenant.Id, CurrentUserId, ct))
            return await gate.GetAccessAsync(Tenant.Id, ct) == OwnChannelAccess.None ? NotFound() : RedirectToAction(nameof(Index));

        TempData["Success"] = localizer["OwnChannel.Intro.Opened"].Value;
        return ToTheSetup();
    }

    /// <summary>The order page's own look with the restaurant's products, as a document for the page's two frames.</summary>
    [HttpGet("preview")]
    public async Task<IActionResult> Preview(CancellationToken ct)
    {
        if (await gate.GetAccessAsync(Tenant.Id, ct) != OwnChannelAccess.Offered)
            return NotFound();

        var preview = await previews.ReadAsync(Tenant.Id, ct);
        var logo = await logos.GetCurrentAsync(Tenant.Id, ct);
        Response.Headers[SourceHeader] = preview.Source.ToString();
        return View(new OwnChannelPreviewPageModel(new StorefrontHeaderModel(Tenant.Name, Url.RestaurantLogo(logo?.Version)), preview));
    }

    private ResolvedTenantDto Tenant => currentTenant.CurrentTenant!;

    private RedirectToActionResult ToTheSetup() => RedirectToAction(nameof(OwnChannelController.Index), "OwnChannel");
}
