using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Net.Http.Headers;

namespace Wasla.Web.Routing;

/// <summary>
/// The static files of Wasla.Web, with one rule of their own: an email picture (<c>wwwroot/images/email</c>) may be kept
/// for a year without asking again. That is safe only because such a file never changes; a new picture gets a new name
/// (docs/operations/email.md, Pictures). Every other static file keeps the framework's default.
/// </summary>
public static class EmailPictureFiles
{
    /// <summary>The path the email templates ask for (<c>EmailTemplateRenderer.ImagePath</c>).</summary>
    public const string Path = "/images/email";

    public const string CacheControl = "public, max-age=31536000, immutable";

    public static StaticFileOptions StaticFileOptions() => new()
    {
        OnPrepareResponse = static file =>
        {
            if (file.Context.Request.Path.StartsWithSegments(Path))
                file.Context.Response.Headers[HeaderNames.CacheControl] = CacheControl;
        }
    };
}
