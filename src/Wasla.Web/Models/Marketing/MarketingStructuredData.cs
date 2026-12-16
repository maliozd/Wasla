using System.Text.Json;
using System.Text.Json.Serialization;
using Wasla.Web.Routing;

namespace Wasla.Web.Models.Marketing;

/// <summary>
/// The schema.org JSON-LD documents of the public marketing pages, written by <c>_MarketingStructuredData</c> into
/// <c>&lt;script type="application/ld+json"&gt;</c> elements of the page head:
/// <list type="bullet">
/// <item>the <c>Organization</c> on the homepage (the coming-soon page or the full homepage, canonical path <c>/</c>),
/// so search engines can tie the site to the Wasla name, logo, e-mail and Instagram account;</item>
/// <item>a <c>BreadcrumbList</c> (homepage, then the page) on a page whose <see cref="PublicPageMetadata.BreadcrumbName"/>
/// is set.</item>
/// </list>
/// The default encoder of System.Text.Json escapes <c>&lt;</c>, <c>&gt;</c> and <c>&amp;</c>, so the text can be
/// written into a script element as it is: no value can close the element.
/// </summary>
public static class MarketingStructuredData
{
    private const string SchemaContext = "https://schema.org";

    /// <summary>The homepage's name in every breadcrumb trail.</summary>
    public const string HomeBreadcrumbName = "Wasla";

    /// <summary>The <c>Organization</c> document.</summary>
    /// <param name="siteUrl">The canonical URL of the homepage.</param>
    /// <param name="logoUrl">The absolute URL of the logo image (at least 112 × 112 px).</param>
    public static string BuildOrganizationJson(string siteUrl, string logoUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siteUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(logoUrl);

        return JsonSerializer.Serialize(new Organization(
            SchemaContext,
            "Organization",
            "Wasla",
            siteUrl,
            logoUrl,
            PublicSiteUrls.ContactEmail,
            [PublicSiteUrls.InstagramUrl]));
    }

    /// <summary>
    /// A two-item <c>BreadcrumbList</c>: the homepage, then the page. The marketing site has no hub pages, so no level
    /// lies between them.
    /// </summary>
    /// <param name="homeUrl">The canonical URL of the homepage.</param>
    /// <param name="pageName">The page's name in the trail, in the page's language.</param>
    /// <param name="pageUrl">The canonical URL of the page.</param>
    public static string BuildBreadcrumbJson(string homeUrl, string pageName, string pageUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(homeUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(pageName);
        ArgumentException.ThrowIfNullOrWhiteSpace(pageUrl);

        return JsonSerializer.Serialize(new BreadcrumbList(
            SchemaContext,
            "BreadcrumbList",
            [
                new ListItem("ListItem", 1, HomeBreadcrumbName, homeUrl),
                new ListItem("ListItem", 2, pageName, pageUrl)
            ]));
    }

    private sealed record Organization(
        [property: JsonPropertyName("@context")] string Context,
        [property: JsonPropertyName("@type")] string Type,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("url")] string Url,
        [property: JsonPropertyName("logo")] string Logo,
        [property: JsonPropertyName("email")] string Email,
        [property: JsonPropertyName("sameAs")] IReadOnlyList<string> SameAs);

    private sealed record BreadcrumbList(
        [property: JsonPropertyName("@context")] string Context,
        [property: JsonPropertyName("@type")] string Type,
        [property: JsonPropertyName("itemListElement")] IReadOnlyList<ListItem> Items);

    private sealed record ListItem(
        [property: JsonPropertyName("@type")] string Type,
        [property: JsonPropertyName("position")] int Position,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("item")] string Item);
}
