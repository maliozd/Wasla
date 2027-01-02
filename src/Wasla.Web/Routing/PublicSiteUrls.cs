using Wasla.Application.Onboarding;

namespace Wasla.Web.Routing;

/// <summary>
/// URLs of the public marketing site (WAS-155). The canonical host of the site is the configured apex domain: a request
/// on <c>www.</c> names the apex as canonical, and the permanent redirect from <c>www.</c> belongs to the deployment
/// (WAS-76). Application and tenant hosts (WAS-66) are built by <see cref="TenantWelcomeUrlBuilder"/>.
/// </summary>
public static class PublicSiteUrls
{
    /// <summary>The confirmed Wasla Instagram account, the only social destination published so far.</summary>
    public const string InstagramUrl = "https://www.instagram.com/app.wasla.tr/";

    /// <summary>The Instagram handle, shown as the link text.</summary>
    public const string InstagramHandle = "app.wasla.tr";

    /// <summary>The marketing page of Wasla POS.</summary>
    public const string PosPath = "/pos";

    /// <summary>The contact page: who runs Wasla and how to reach them, and the contact form on the full site.</summary>
    public const string ContactPath = "/contact";

    /// <summary>The privacy notice (KVKK Aydınlatma Metni) of the contact form.</summary>
    public const string PrivacyNoticePath = "/privacy-notice";

    /// <summary>The pilot restaurant application form (WAS-217), open only while <see cref="PilotApplicationGate.IsOpenAsync"/>.</summary>
    public const string PilotPath = "/pilot";

    /// <summary>The privacy notice (KVKK Aydınlatma Metni) of the pilot application form.</summary>
    public const string PilotPrivacyNoticePath = "/pilot/privacy-notice";

    /// <summary>The terms of use (<c>LegalController</c>, WAS-314).</summary>
    public const string TermsPath = "/terms";

    /// <summary>The data processing terms, the annex of the terms of use (<c>LegalController</c>).</summary>
    public const string DataProcessingPath = "/data-processing-terms";

    /// <summary>The cookie policy of the site and the panel (<c>LegalController</c>).</summary>
    public const string CookiePolicyPath = "/cookie-policy";

    /// <summary>The privacy notice (KVKK Aydınlatma Metni) for business owners and staff (<c>LegalController</c>).</summary>
    public const string UserPrivacyNoticePath = "/user-privacy-notice";

    /// <summary>The about page (<c>LegalController</c>), part of the full site.</summary>
    public const string AboutPath = "/about";

    /// <summary>The delivery and refund terms of paid subscriptions (<c>LegalController</c>), part of the full site.</summary>
    public const string DeliveryTermsPath = "/delivery-and-refund-terms";

    /// <summary>The distance sales contract (<c>LegalController</c>), part of the full site.</summary>
    public const string SalesContractPath = "/distance-sales-contract";

    /// <summary>The Trendyol GO Yemek integration page (<c>IntegrationsController</c>).</summary>
    public const string TrendyolGoIntegrationPath = "/integrations/trendyol-go";

    /// <summary>The Yemeksepeti integration page (<c>IntegrationsController</c>).</summary>
    public const string YemeksepetiIntegrationPath = "/integrations/yemeksepeti";

    /// <summary>The Tıkla Gelsin integration page (<c>IntegrationsController</c>).</summary>
    public const string TiklaGelsinIntegrationPath = "/integrations/tikla-gelsin";

    /// <summary>The Migros Yemek integration page (<c>IntegrationsController</c>).</summary>
    public const string MigrosYemekIntegrationPath = "/integrations/migros-yemek";

    /// <summary>The order management (Live Screen, Orders, reports) feature page (<c>FeaturesController</c>).</summary>
    public const string OrderManagementPath = "/features/order-management";

    /// <summary>The receipt printing (Wasla Print Bridge) feature page (<c>FeaturesController</c>).</summary>
    public const string ReceiptPrintingPath = "/features/receipt-printing";

    /// <summary>The crawler rules of the marketing host (<c>SearchEngineController</c>).</summary>
    public const string RobotsPath = "/robots.txt";

    /// <summary>The sitemap of the marketing host (<c>SearchEngineController</c>).</summary>
    public const string SitemapPath = "/sitemap.xml";

    /// <summary>The 512 px PNG of the app icon, the logo named in the homepage's Organization structured data.</summary>
    public const string OrganizationLogoPath = "/images/brand/wasla-app-icon-512.png";

    /// <summary>The published contact email address.</summary>
    public const string ContactEmail = "iletisim@wasla.tr";

    /// <summary>
    /// The absolute canonical URL of <paramref name="path"/> on the configured marketing domain (the apex, WAS-66): the
    /// request's scheme, its port only in Development and Staging, and no query string or fragment. The host never comes
    /// from the request, except that in Development a request on <c>localhost</c> or an IP address (a local run) keeps
    /// that host.
    /// </summary>
    public static string BuildCanonicalUrl(
        HttpRequest request,
        IWebHostEnvironment environment,
        string marketingBaseDomain,
        string path)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(marketingBaseDomain);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!path.StartsWith('/'))
            throw new ArgumentException("The canonical path must start with '/'.", nameof(path));

        var requestHost = request.Host.Host.Trim().TrimEnd('.').ToLowerInvariant();
        var isLocalRun = environment.IsDevelopment() && WaslaHostClassifier.IsLocalHost(requestHost);

        var builder = new UriBuilder
        {
            Scheme = request.Scheme,
            Host = isLocalRun ? requestHost : WaslaHostClassifier.NormalizeDomain(marketingBaseDomain),
            Port = TenantWelcomeUrlBuilder.ResolvePort(request, environment),
            Path = path
        };

        return builder.Uri.AbsoluteUri;
    }

    /// <summary>
    /// A marketing page for a link on another host, in <paramref name="culture"/>. The language cookie is host-only, so
    /// the link goes through <c>/culture/set</c> of the marketing host; without that the page would open in Turkish.
    /// </summary>
    public static string BuildUrlInLanguage(
        HttpRequest request,
        IWebHostEnvironment environment,
        string marketingBaseDomain,
        string path,
        string culture)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var setLanguage = BuildCanonicalUrl(request, environment, marketingBaseDomain, "/culture/set");
        return $"{setLanguage}?culture={Uri.EscapeDataString(culture)}&returnUrl={Uri.EscapeDataString(path)}";
    }
}
