using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Controllers;

/// <summary>
/// The food-platform integration pages of the public marketing site. They are part of the full marketing site and
/// answer 404 until it is published (<see cref="MarketingSiteOptions"/>), and on every host but the marketing host.
/// </summary>
[AllowAnonymous]
[MarketingHostRequired]
[FullMarketingSiteRequired]
public sealed class IntegrationsController : Controller
{
    [HttpGet(PublicSiteUrls.TrendyolGoIntegrationPath)]
    public IActionResult TrendyolGo() => View();

    [HttpGet(PublicSiteUrls.YemeksepetiIntegrationPath)]
    public IActionResult Yemeksepeti() => View();

    [HttpGet(PublicSiteUrls.TiklaGelsinIntegrationPath)]
    public IActionResult TiklaGelsin() => View();

    [HttpGet(PublicSiteUrls.MigrosYemekIntegrationPath)]
    public IActionResult MigrosYemek() => View();
}
