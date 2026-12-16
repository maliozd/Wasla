using System.Text.Json;
using System.Text.Json.Serialization;
using Wasla.Web.Routing;

namespace Wasla.Web.Models.Marketing;

/// <summary>
/// The schema.org <c>Organization</c> that the homepage (the coming-soon page or the full homepage, canonical path
/// <c>/</c>) declares in a <c>&lt;script type="application/ld+json"&gt;</c> element of its head, so search engines can
/// tie the site to the Wasla name, logo, e-mail and Instagram account.
/// </summary>
public static class OrganizationStructuredData
{
    /// <summary>
    /// The JSON-LD document. The default encoder of System.Text.Json escapes <c>&lt;</c>, <c>&gt;</c> and <c>&amp;</c>, so
    /// the text can be written into a script element as it is: no value can close the element.
    /// </summary>
    /// <param name="siteUrl">The canonical URL of the homepage.</param>
    /// <param name="logoUrl">The absolute URL of the logo image (at least 112 × 112 px).</param>
    public static string BuildJson(string siteUrl, string logoUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siteUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(logoUrl);

        return JsonSerializer.Serialize(new Organization(
            "https://schema.org",
            "Organization",
            "Wasla",
            siteUrl,
            logoUrl,
            PublicSiteUrls.ContactEmail,
            [PublicSiteUrls.InstagramUrl]));
    }

    private sealed record Organization(
        [property: JsonPropertyName("@context")] string Context,
        [property: JsonPropertyName("@type")] string Type,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("url")] string Url,
        [property: JsonPropertyName("logo")] string Logo,
        [property: JsonPropertyName("email")] string Email,
        [property: JsonPropertyName("sameAs")] IReadOnlyList<string> SameAs);
}
