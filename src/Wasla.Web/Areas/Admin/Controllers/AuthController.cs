using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Abstractions.Auth;
using Wasla.Application.Security;
using Wasla.Infrastructure.Security.RateLimiting;
using Wasla.Web.Areas.Admin.Models;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Admin.Controllers;

[Area(AreaNames.Admin)]
[Route("admin")]
public sealed class AuthController : Controller
{
    private readonly ICentralAdminAuthService _centralAuth;
    private readonly IAccountAuthenticationBackoff _backoff;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public AuthController(
        ICentralAdminAuthService centralAuth,
        IAccountAuthenticationBackoff backoff,
        IStringLocalizer<SharedResource> localizer)
    {
        _centralAuth = centralAuth;
        _backoff = backoff;
        _localizer = localizer;
    }

    [AllowAnonymous]
    [HttpGet("login")]
    public async Task<IActionResult> Login([FromQuery] string? returnUrl = null)
    {
        var auth = await HttpContext.AuthenticateAsync(AuthSchemes.CentralAdmin).ConfigureAwait(false);
        if (auth.Succeeded && auth.Principal?.Identity?.IsAuthenticated == true)
        {
            if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
                return Redirect(returnUrl);

            return Redirect("/admin");
        }

        return View(new AdminLoginViewModel { ReturnUrl = returnUrl });
    }

    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    [CredentialAttemptLimit(AuthenticationRateLimitPolicies.CentralAdminLogin)]
    [HttpPost("login")]
    public async Task<IActionResult> Login(AdminLoginViewModel model, CancellationToken ct)
    {
        if (!ModelState.IsValid) return View(model);

        // The account is the submitted email, whether or not such an admin exists (WAS-99). A cooling-down account gets
        // the page of the per-network limit before the admin is read; when the backoff cannot be read in time, the password
        // is checked under the per-network limit only.
        var account = AuthenticationAccount.CentralAdmin(model.Email);
        var clientNetwork = AuthenticationRateLimiting.ClientNetwork(HttpContext);
        // Disposing the check ends it without a verdict if the request is cancelled or the check throws.
        var check = await _backoff.BeginAsync(account, clientNetwork, ct).ConfigureAwait(false);
        await using var _ = check.ConfigureAwait(false);
        if (check.Decision.Refused)
            return WebAuthenticationRateLimiting.AccountCoolingDown(this, model, AuthenticationRateLimitPolicies.CentralAdminLogin, check.Decision);

        var result = await _centralAuth.ValidateAsync(model.Email, model.Password, ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            await check.RecordFailureAsync().ConfigureAwait(false);
            var code = result.ErrorCode ?? "Admin.InvalidCredentials";
            ModelState.AddModelError(string.Empty, _localizer[code].Value);
            return View(model);
        }

        // A verified password uses no failure of the account or of the network.
        await check.RecordSuccessAsync().ConfigureAwait(false);
        CredentialAttempts.Complete(HttpContext, CredentialAttemptResult.Succeeded);

        // Every request of this session is checked against the admin's current row in CentralDb (CentralAdminCookieEvents).
        var claims = CentralAdminSessionClaims.Create(
            result.UserId!.Value,
            result.Email!,
            result.DisplayName ?? "Central Admin",
            result.SecurityStamp!.Value);

        var identity = new ClaimsIdentity(claims, AuthSchemes.CentralAdmin);
        var principal = new ClaimsPrincipal(identity);

        await HttpContext.SignInAsync(
            AuthSchemes.CentralAdmin,
            principal,
            AuthCookiePersistence.Create(model.RememberMe, AuthCookiePersistence.CentralAdminPersistentDuration))
            .ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(model.ReturnUrl) && Url.IsLocalUrl(model.ReturnUrl))
            return Redirect(model.ReturnUrl);

        return Redirect("/admin");
    }

    [Authorize(AuthenticationSchemes = AuthSchemes.CentralAdmin)]
    [ValidateAntiForgeryToken]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(AuthSchemes.CentralAdmin).ConfigureAwait(false);
        ExpireCentralAdminAuthCookies();
        return Redirect("/admin/login");
    }

    private void ExpireCentralAdminAuthCookies()
    {
        var options = new CookieOptions
        {
            HttpOnly = true,
            Path = "/",
            SameSite = SameSiteMode.Lax
        };

        Response.Cookies.Delete(CentralAdminAuthCookieNames.Active, options);
    }
}

