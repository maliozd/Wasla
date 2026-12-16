namespace Wasla.Web.Models.Marketing;

/// <summary>
/// Search and sharing metadata of a public marketing page, rendered by <c>_PublicLayout</c>: the document title, the
/// meta and Open Graph description, and the canonical path (combined with the marketing origin by
/// <see cref="Routing.PublicSiteUrls.BuildCanonicalUrl"/>).
/// </summary>
/// <param name="BreadcrumbName">
/// The page's name in its schema.org <c>BreadcrumbList</c> (homepage, then this page), or null for a page that declares
/// none (<see cref="MarketingStructuredData"/>).
/// </param>
public sealed record PublicPageMetadata(string Title, string Description, string CanonicalPath, string? BreadcrumbName = null)
{
    /// <summary>The <c>ViewData</c> key under which a view hands its metadata to the layout.</summary>
    public const string ViewDataKey = "PublicPageMetadata";
}
