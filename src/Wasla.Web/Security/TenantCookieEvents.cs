using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Wasla.Application.Abstractions.Auth;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Infrastructure.Security;

namespace Wasla.Web.Security;

/// <summary>
/// An action whose success ends the user's own sessions, such as their password change. Sent again without a session, it may
/// follow a first request that succeeded, so the user is never told that nothing was saved.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class EndsOwnSessionsAttribute : Attribute;

/// <summary>
/// Web's tenant session revalidation: the shared <see cref="TenantSessionCookieEvents"/>, with the cookie handler's
/// default challenge and forbid behavior (redirects to the scheme's <c>LoginPath</c> and <c>AccessDeniedPath</c> on the
/// same host) except for a script's request and a sent form (<see cref="RedirectToLogin"/>), and a logout that never
/// renews the cookie. A tenant database failure surfaces as
/// <see cref="TenantSessionUnavailableException"/> to the global exception handler, or for a logout to
/// <see cref="Middleware.TenantLogoutFailureMiddleware"/>.
/// </summary>
public sealed class TenantCookieEvents(
    ICurrentTenantService currentTenant,
    ITenantSessionValidator validator,
    TenantPageEndpointMatcher pages,
    ILogger<TenantCookieEvents> logger)
    : TenantSessionCookieEvents(currentTenant, validator, logger)
{
    /// <summary>
    /// Marks the page a user comes back to after signing in again: <c>1</c> when what they sent before was not saved,
    /// <see cref="PasswordMayHaveChanged"/> when that is not known.
    /// </summary>
    public const string NotSavedQueryKey = "notSaved";

    private const string PasswordMayHaveChanged = "password";

    /// <summary>Whether the sign-in page should say that the password may have changed. The return URL survives a refused sign-in.</summary>
    public static bool PasswordMayHaveChangedBefore(string? returnUrl) =>
        returnUrl?.EndsWith($"?{NotSavedQueryKey}={PasswordMayHaveChanged}", StringComparison.Ordinal) == true;

    /// <summary>
    /// A request of a page script is answered 401, never with the sign-in page, which the script would put into the page or
    /// fail to read. The cookie handler does that for <c>XMLHttpRequest</c>; the pages also send <c>fetch</c>. A form that
    /// was sent without a session comes back, after signing in, to the page it is on, with the mark that nothing was saved.
    /// </summary>
    public override async Task RedirectToLogin(RedirectContext<CookieAuthenticationOptions> context)
    {
        if (string.Equals(context.Request.Headers.XRequestedWith, "fetch", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (HttpMethods.IsPost(context.Request.Method) && await FormPageAsync(context.HttpContext) is { } page)
        {
            var mark = context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<EndsOwnSessionsAttribute>() is null ? "1" : PasswordMayHaveChanged;
            var returnUrl = QueryString.Create(context.Options.ReturnUrlParameter, $"{page}?{NotSavedQueryKey}={mark}");
            context.RedirectUri = new UriBuilder(context.RedirectUri) { Query = returnUrl.Value }.Uri.AbsoluteUri;
        }

        await base.RedirectToLogin(context);
    }

    /// <summary>
    /// The page a posted form belongs to: the nearest address, from the posted one upwards, that is a signed-in page of its
    /// own (<c>/settings/account/name</c> belongs to <c>/settings/account</c>). Whether the user may open it is decided
    /// after they have signed in.
    /// </summary>
    private async Task<string?> FormPageAsync(HttpContext http)
    {
        for (var path = http.Request.Path.ToUriComponent(); path.Length > 1; path = path[..path.LastIndexOf('/')])
        {
            if (!TenantReturnUrl.TryGetLocalPath(path, out var decoded))
                return null;
            var endpoint = await pages.MatchGetAsync(decoded, http);
            if (endpoint?.Metadata.GetMetadata<ControllerActionDescriptor>() is not null
                && endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null)
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>
    /// The logout itself (a POST to an action marked <see cref="TenantLogoutAttribute"/>) never renews the cookie
    /// (WAS-186). A logout that succeeds signs out, which cancels renewal anyway. One whose revocation cannot be stored gets
    /// the logout failure page, and the handler writes a requested renewal when the response starts, after the failure
    /// page has cleared the response: it would re-issue a session whose logout is unconfirmed, possibly already revoked.
    /// So renewal is not requested for this request at all. Every other request renews a due session as usual, the logout
    /// page included.
    /// </summary>
    public override async Task ValidatePrincipal(CookieValidatePrincipalContext context)
    {
        await base.ValidatePrincipal(context);

        if (context.ShouldRenew
            && HttpMethods.IsPost(context.Request.Method)
            && context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<TenantLogoutAttribute>() is not null)
        {
            context.ShouldRenew = false;
        }
    }
}
