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

    /// <summary>The contact page: the contact form and the direct channels.</summary>
    public const string ContactPath = "/contact";

    /// <summary>The privacy notice (KVKK Aydınlatma Metni) of the contact form.</summary>
    public const string PrivacyNoticePath = "/privacy-notice";

    /// <summary>The pilot restaurant application form (WAS-217), open only while <see cref="PilotApplicationGate.IsOpenAsync"/>.</summary>
    public const string PilotPath = "/pilot";

    /// <summary>The privacy notice (KVKK Aydınlatma Metni) of the pilot application form.</summary>
    public const string PilotPrivacyNoticePath = "/pilot/privacy-notice";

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
    public const string ContactEmail = "mehmetaliozdemir@wasla.tr";

    /// <summary>The published contact phone number, as shown.</summary>
    public const string ContactPhoneDisplay = "+90 544 669 56 91";

    /// <summary>The published contact phone number as a <c>tel:</c> link.</summary>
    public const string ContactPhoneHref = "tel:+905446695691";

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
}
