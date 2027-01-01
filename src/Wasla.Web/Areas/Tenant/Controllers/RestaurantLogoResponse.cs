using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using Wasla.Application.Abstractions.Tenant;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// The answer to a request for the restaurant's logo. A request for the current version may be cached by the browser for
/// good; any other request (an old version, or none) must be revalidated, so a replaced or removed logo is never shown
/// from cache by a freshly rendered page.
/// </summary>
internal static class RestaurantLogoResponse
{
    public static IActionResult For(ControllerBase controller, RestaurantLogoContent? logo, string? version)
    {
        // The stored bytes were checked to be a PNG, JPEG or WebP image; these headers keep the browser from treating
        // them as anything else, even when opened directly.
        var headers = controller.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";

        if (logo is null)
        {
            headers.CacheControl = "no-store";
            return controller.NotFound();
        }

        headers.CacheControl = string.Equals(version, logo.Version, StringComparison.Ordinal)
            ? "private, max-age=31536000, immutable"
            : "private, no-cache";
        return controller.File(logo.Content, logo.ContentType, lastModified: null, entityTag: new EntityTagHeaderValue($"\"{logo.Version}\""));
    }
}
