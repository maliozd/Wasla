using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Wasla.Web.Legal;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Controllers;

/// <summary>
/// The terms of use, the data processing terms annexed to them, the privacy notice for business owners and staff, and the
/// cookie policy (WAS-314). All answer 404 until they may be published (<see cref="LegalTexts.UserTextsAreOpen"/>),
/// whether or not the full marketing site is published, and on every host but the marketing host.
/// </summary>
[AllowAnonymous]
[MarketingHostRequired]
public sealed class LegalController : Controller
{
    private readonly LegalTexts _texts;

    public LegalController(IOptions<LegalTextOptions> options, IWebHostEnvironment environment)
    {
        _texts = new LegalTexts(options, environment);
    }

    /// <param name="text"><c>tr</c> shows the binding Turkish text without changing the visitor's language.</param>
    [HttpGet(PublicSiteUrls.TermsPath)]
    public IActionResult Terms(string? text) => Page(LegalDocument.Terms(_texts.Facts), text);

    /// <inheritdoc cref="Terms"/>
    [HttpGet(PublicSiteUrls.DataProcessingPath)]
    public IActionResult DataProcessing(string? text) => Page(LegalDocument.DataProcessing(_texts.Facts), text);

    /// <inheritdoc cref="Terms"/>
    [HttpGet(PublicSiteUrls.UserPrivacyNoticePath)]
    public IActionResult UserPrivacyNotice(string? text) => Page(LegalDocument.UserNotice(_texts.Facts), text);

    /// <inheritdoc cref="Terms"/>
    [HttpGet(PublicSiteUrls.CookiePolicyPath)]
    public IActionResult CookiePolicy(string? text) => Page(LegalDocument.CookiePolicy(_texts.Facts), text);

    private IActionResult Page(LegalDocument document, string? text) =>
        _texts.UserTextsAreOpen
            ? View("Document", new LegalPageViewModel(document, _texts, string.Equals(text, LegalPageViewModel.TurkishTextValue, StringComparison.OrdinalIgnoreCase)))
            : NotFound();
}
