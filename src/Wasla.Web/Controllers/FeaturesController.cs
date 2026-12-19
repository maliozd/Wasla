using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Controllers;

/// <summary>
/// The Wasla Orders feature pages of the public marketing site: order management and receipt printing. They are part
/// of the full marketing site and answer 404 until it is published (<see cref="MarketingSiteOptions"/>), and on every
/// host but the marketing host.
/// </summary>
[AllowAnonymous]
[MarketingHostRequired]
[FullMarketingSiteRequired]
public sealed class FeaturesController : Controller
{
    [HttpGet(PublicSiteUrls.OrderManagementPath)]
    public IActionResult OrderManagement() => View();

    [HttpGet(PublicSiteUrls.ReceiptPrintingPath)]
    public IActionResult ReceiptPrinting() => View();
}
