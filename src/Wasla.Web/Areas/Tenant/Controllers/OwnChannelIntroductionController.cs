using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Web.Controllers;
using Wasla.Web.Models.OwnChannel;
using Wasla.Web.Routing;
using Wasla.Web.Security;
using Wasla.Web.Ui;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// What the restaurant's own order page would look like, with the button that asks the Wasla team for it (WAS-410). Only for
/// the Owner of a business that does not have the channel yet, and only while the channel is released; otherwise 404. With
/// the right the address leads to the real pages (<see cref="OwnChannelController"/>).
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManageTenantSettings)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("own-channel/introduction")]
public sealed class OwnChannelIntroductionController(
    ICurrentTenantService currentTenant,
    IOwnChannelGate gate,
    IOwnChannelRequestService requests,
    IOwnChannelPreviewReader previews,
    IRestaurantLogoService logos) : BaseController
{
    /// <summary>Names the preview's source (<see cref="OwnChannelPreviewSource"/>), so the page can say where the products come from.</summary>
    public const string SourceHeader = "Wasla-Preview-Source";

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        if (await RefusalAsync(ct) is { } refusal)
            return refusal;

        return View(new OwnChannelIntroductionViewModel(
            Tenant.PrimaryDomain + OwnChannelController.OrderPagePath,
            await requests.GetOpenSinceAsync(Tenant.Id, ct),
            HasLogo: await logos.GetCurrentAsync(Tenant.Id, ct) is not null));
    }

    [ValidateAntiForgeryToken]
    [HttpPost("request")]
    public async Task<IActionResult> Send(CancellationToken ct)
    {
        var outcome = await requests.SendAsync(Tenant.Id, CurrentUserId, ct);
        // Either way the page shows the one open request, or the real pages when the right was given meanwhile.
        return outcome == OwnChannelRequestOutcome.NotOffered && await RefusalAsync(ct) is { } refusal
            ? refusal
            : RedirectToAction(nameof(Index));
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

    private async Task<IActionResult?> RefusalAsync(CancellationToken ct) => await gate.GetAccessAsync(Tenant.Id, ct) switch
    {
        OwnChannelAccess.Offered => null,
        OwnChannelAccess.Open => RedirectToAction(nameof(OwnChannelController.Index), "OwnChannel"),
        _ => NotFound()
    };
}
