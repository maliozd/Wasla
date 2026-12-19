using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Wasla.Web.Routing;

/// <summary>
/// What the marketing host tells search engines: the pages it lists in its sitemap, the sitemap itself and the crawler
/// rules of <c>robots.txt</c>. The URLs are the pages' canonical URLs (<see cref="PublicSiteUrls.BuildCanonicalUrl"/>).
/// </summary>
public static class PublicSiteSearchIndex
{
    /// <summary>The sitemaps.org namespace of the <c>urlset</c> document.</summary>
    public const string SitemapNamespace = "http://www.sitemaps.org/schemas/sitemap/0.9";

    /// <summary>
    /// The canonical paths of the published marketing pages that are listed in the sitemap: the homepage always (the
    /// coming-soon page while the full site is closed), and <c>/pos</c>, <c>/contact</c> and the integration and feature
    /// pages only while <see cref="MarketingSiteOptions.FullSiteEnabled"/> publishes them. The privacy notices and the
    /// pilot application are not listed.
    /// </summary>
    public static IReadOnlyList<string> SitemapPaths(bool fullSiteEnabled) =>
        fullSiteEnabled
            ?
            [
                "/",
                PublicSiteUrls.PosPath,
                PublicSiteUrls.ContactPath,
                PublicSiteUrls.TrendyolGoIntegrationPath,
                PublicSiteUrls.YemeksepetiIntegrationPath,
                PublicSiteUrls.TiklaGelsinIntegrationPath,
                PublicSiteUrls.MigrosYemekIntegrationPath,
                PublicSiteUrls.OrderManagementPath,
                PublicSiteUrls.ReceiptPrintingPath
            ]
            : ["/"];

    /// <summary>A sitemaps.org <c>urlset</c> with one <c>url/loc</c> per absolute URL, in the given order, as UTF-8 XML.</summary>
    public static string BuildSitemap(IEnumerable<string> absoluteUrls)
    {
        ArgumentNullException.ThrowIfNull(absoluteUrls);

        XNamespace ns = SitemapNamespace;
        var document = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(ns + "urlset", absoluteUrls.Select(url => new XElement(ns + "url", new XElement(ns + "loc", url)))));

        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true }))
            document.Save(writer);

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Crawler rules that allow every user agent everywhere and name the sitemap by its absolute URL.</summary>
    public static string BuildRobotsTxt(string sitemapUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sitemapUrl);
        return "User-agent: *\nAllow: /\n\nSitemap: " + sitemapUrl + "\n";
    }
}
