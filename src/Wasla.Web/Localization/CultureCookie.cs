using Microsoft.AspNetCore.Localization;

namespace Wasla.Web.Localization;

/// <summary>
/// The language cookie the request localization reads first. It is a host-only cookie: a choice made on the marketing host
/// does not reach a restaurant's own host, so a hand-off between hosts carries the culture and writes it again there.
/// </summary>
internal static class CultureCookie
{
    public static void Append(HttpContext context, IWebHostEnvironment environment, string culture)
    {
        context.Response.Cookies.Append(
            CookieRequestCultureProvider.DefaultCookieName,
            CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)),
            new CookieOptions
            {
                Expires = DateTimeOffset.UtcNow.AddYears(1),
                IsEssential = true,
                HttpOnly = false,
                SameSite = SameSiteMode.Lax,
                Secure = !environment.IsDevelopment() || context.Request.IsHttps
            });
    }
}
