using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// The answer to a request for a picture the restaurant uploaded: its logo or a product's photo. A request for the current
/// version may be cached by the browser for good; any other request (an old version, or none) must be revalidated, so a
/// replaced or removed picture is never shown from cache by a freshly rendered page.
/// </summary>
internal static class VersionedImageResponse
{
    /// <param name="content">Null when there is no such picture.</param>
    /// <param name="current">The version of <paramref name="content"/>.</param>
    /// <param name="asked">The version in the address.</param>
    public static IActionResult For(ControllerBase controller, byte[]? content, string? contentType, string? current, string? asked)
    {
        // The stored bytes were checked to be an image of their type; these headers keep the browser from treating them as
        // anything else, even when opened directly.
        var headers = controller.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";

        if (content is null)
        {
            headers.CacheControl = "no-store";
            return controller.NotFound();
        }

        // A controller that stores nothing has set this as well, and Chrome then keeps the picture for no time at all.
        headers.Remove(HeaderNames.Pragma);
        headers.CacheControl = string.Equals(asked, current, StringComparison.Ordinal)
            ? "private, max-age=31536000, immutable"
            : "private, no-cache";
        return controller.File(content, contentType!, lastModified: null, entityTag: new EntityTagHeaderValue($"\"{current}\""));
    }
}
