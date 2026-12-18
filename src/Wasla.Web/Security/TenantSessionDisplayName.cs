using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;

namespace Wasla.Web.Security;

/// <summary>
/// Keeps the display name in the signed-in user's own tenant cookie in step with a name they just saved (WAS-301), so the
/// sidebar shows it at once. Other browsers of the same user show the new name after their next sign-in.
/// </summary>
public static class TenantSessionDisplayName
{
    /// <summary>
    /// Re-issues the request's validated tenant cookie with <paramref name="fullName"/> as its name claim. Every other
    /// claim (tenant, user, role, security stamp, login session) and the cookie's lifetime and persistence are kept, so it
    /// names the same login session and expires when it would have. Does nothing when the request has no valid tenant
    /// session.
    /// </summary>
    public static async Task RefreshAsync(HttpContext context, string fullName)
    {
        // The cookie handler has already authenticated and validated this request; the result is cached for it, so the
        // session is not read again.
        var result = await context.AuthenticateAsync(AuthSchemes.Tenant);
        if (!result.Succeeded || result.Principal is null || result.Properties is null)
            return;

        var claims = result.Principal.Claims
            .Where(claim => claim.Type != ClaimTypes.Name)
            .Select(claim => new Claim(claim.Type, claim.Value, claim.ValueType, claim.Issuer, claim.OriginalIssuer))
            .Append(new Claim(ClaimTypes.Name, fullName));
        var identity = new ClaimsIdentity(claims, AuthSchemes.Tenant);

        // A sign-in in this request replaces a sliding renewal that may be due, so only this cookie is written.
        await context.SignInAsync(AuthSchemes.Tenant, new ClaimsPrincipal(identity), result.Properties);
    }
}
