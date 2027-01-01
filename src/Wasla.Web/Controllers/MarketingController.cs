using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Wasla.Web.Legal;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Controllers;

/// <summary>
/// Public marketing pages other than the homepage (WAS-155). Wasla POS has no implementation in this solution; its
/// page describes the product as coming soon and links only to existing flows. Both pages are part of the full
/// marketing site and answer 404 until it is published (<see cref="MarketingSiteOptions"/>), and on every host but the
/// marketing host (<see cref="MarketingHostRequiredAttribute"/>), so no tenant address repeats them.
/// </summary>
[AllowAnonymous]
[MarketingHostRequired]
[FullMarketingSiteRequired]
public sealed class MarketingController : Controller
{
    [HttpGet(PublicSiteUrls.PosPath)]
    public IActionResult Pos() => View();

    /// <summary>
    /// The privacy notice (KVKK Aydınlatma Metni) the contact form links to; 404 until its facts are configured
    /// (<see cref="LegalTexts.ContactNoticeIsOpen"/>, WAS-314).
    /// </summary>
    [HttpGet(PublicSiteUrls.PrivacyNoticePath)]
    public IActionResult PrivacyNotice([FromServices] IOptions<LegalTextOptions> options, [FromServices] IWebHostEnvironment environment)
    {
        var texts = new LegalTexts(options, environment);
        return texts.ContactNoticeIsOpen ? View(texts) : NotFound();
    }
}
