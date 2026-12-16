using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Wasla.Infrastructure.Options;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Controllers;

/// <summary>
/// <c>/robots.txt</c> and <c>/sitemap.xml</c> of the public marketing site. They answer only on the marketing host
/// (<see cref="MarketingHostRequiredAttribute"/>) and 404 on every other host, so an application or tenant host never
/// advertises the marketing pages. Their URLs are the canonical URLs of the pages
/// (<see cref="PublicSiteUrls.BuildCanonicalUrl"/>), on the configured marketing domain, never the request host.
/// </summary>
[AllowAnonymous]
[MarketingHostRequired]
public sealed class SearchEngineController : Controller
{
    private readonly TenantOnboardingOptions _onboarding;
    private readonly MarketingSiteOptions _marketingSite;
    private readonly IWebHostEnvironment _environment;

    public SearchEngineController(
        IOptions<TenantOnboardingOptions> onboarding,
        IOptions<MarketingSiteOptions> marketingSite,
        IWebHostEnvironment environment)
    {
        _onboarding = onboarding.Value;
        _marketingSite = marketingSite.Value;
        _environment = environment;
    }

    [HttpGet(PublicSiteUrls.RobotsPath)]
    public IActionResult Robots() =>
        Content(PublicSiteSearchIndex.BuildRobotsTxt(CanonicalUrl(PublicSiteUrls.SitemapPath)), "text/plain; charset=utf-8");

    [HttpGet(PublicSiteUrls.SitemapPath)]
    public IActionResult Sitemap()
    {
        var urls = PublicSiteSearchIndex.SitemapPaths(_marketingSite.FullSiteEnabled).Select(CanonicalUrl);
        return Content(PublicSiteSearchIndex.BuildSitemap(urls), "application/xml; charset=utf-8");
    }

    private string CanonicalUrl(string path) =>
        PublicSiteUrls.BuildCanonicalUrl(Request, _environment, _onboarding.MarketingBaseDomain, path);
}
