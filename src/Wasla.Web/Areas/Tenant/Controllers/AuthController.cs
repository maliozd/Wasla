using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Auth;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.Security;
using Wasla.Infrastructure.Security.RateLimiting;
using Wasla.Web.Localization;
using Wasla.Web.Models.Auth;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

[Area(AreaNames.Tenant)]
[Route("auth")]
public sealed class AuthController : Controller
{
    private static readonly Regex Base64UrlTokenRegex = new(@"^[A-Za-z0-9_-]{43}$", RegexOptions.Compiled);

    /// <summary>The <c>Retry-After</c> of a forgot-password request the full queue refused (WAS-99).</summary>
    private const string ForgotPasswordRetryAfterSeconds = "60";

    private readonly ICurrentTenantService _currentTenant;
    private readonly IAuthValidationService _authValidation;
    private readonly IAccountAuthenticationBackoff _backoff;
    private readonly ITenantLoginRecorder _loginRecorder;
    private readonly ITenantSessionRegistry _sessions;
    private readonly ISignupCompletionTokenService _signupCompletionTokens;
    private readonly ITenantPasswordResetService _passwordReset;
    private readonly ITenantPasswordResetRequestQueue _passwordResetRequests;
    private readonly ITenantLandingPageResolver _landingPages;
    private readonly IWebHostEnvironment _environment;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public AuthController(
        ICurrentTenantService currentTenant,
        IAuthValidationService authValidation,
        IAccountAuthenticationBackoff backoff,
        ITenantLoginRecorder loginRecorder,
        ITenantSessionRegistry sessions,
        ISignupCompletionTokenService signupCompletionTokens,
        ITenantPasswordResetService passwordReset,
        ITenantPasswordResetRequestQueue passwordResetRequests,
        ITenantLandingPageResolver landingPages,
        IWebHostEnvironment environment,
        IStringLocalizer<SharedResource> localizer)
    {
        _currentTenant = currentTenant;
        _authValidation = authValidation;
        _backoff = backoff;
        _loginRecorder = loginRecorder;
        _sessions = sessions;
        _signupCompletionTokens = signupCompletionTokens;
        _passwordReset = passwordReset;
        _passwordResetRequests = passwordResetRequests;
        _landingPages = landingPages;
        _environment = environment;
        _localizer = localizer;
    }

    [AllowAnonymous]
    [HttpGet("login")]
    public async Task<IActionResult> Login([FromQuery] string? returnUrl = null)
    {
        var tenant = _currentTenant.CurrentTenant;
        var auth = await HttpContext.AuthenticateAsync(AuthSchemes.Tenant);
        if (auth.Succeeded
            && auth.Principal?.Identity?.IsAuthenticated == true
            && tenant is not null
            && Guid.TryParse(auth.Principal.FindFirstValue("TenantId"), out var claimTenantId)
            && claimTenantId == tenant.Id)
        {
            // Already signed in: go where the user may go. With no such page the form is shown, so this never loops.
            var destination = await _landingPages.ResolveAsync(auth.Principal, returnUrl, HttpContext);
            if (destination is not null)
                return Redirect(destination);
        }

        return View(new LoginViewModel { ReturnUrl = returnUrl });
    }

    /// <summary>The landing page of this browser's session when it is signed in on this tenant; null otherwise.</summary>
    private async Task<string?> SignedInLandingPageAsync(Guid tenantId)
    {
        var auth = await HttpContext.AuthenticateAsync(AuthSchemes.Tenant);
        return auth.Succeeded
               && auth.Principal?.Identity?.IsAuthenticated == true
               && Guid.TryParse(auth.Principal.FindFirstValue("TenantId"), out var claimTenantId)
               && claimTenantId == tenantId
            ? await _landingPages.GetLandingPageAsync(auth.Principal, HttpContext)
            : null;
    }

    [Authorize(AuthenticationSchemes = AuthSchemes.Tenant)]
    [HttpGet("access-denied")]
    public async Task<IActionResult> AccessDenied()
    {
        // The recovery link is the user's own landing page; the denied path (ReturnUrl) is not shown or followed.
        return View(new AccessDeniedViewModel
        {
            LandingPageUrl = await _landingPages.GetLandingPageAsync(User, HttpContext)
        });
    }

    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    [CredentialAttemptLimit(AuthenticationRateLimitPolicies.TenantLogin)]
    [HttpPost("login")]
    public async Task<IActionResult> Login(LoginViewModel model, CancellationToken ct)
    {
        if (!ModelState.IsValid) return View(model);

        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null)
        {
            ModelState.AddModelError(string.Empty, _localizer["Auth.TenantContextMissing"].Value);
            return View(model);
        }

        // The account is the tenant resolved from the host and the submitted email, whether or not such a user exists
        // (WAS-99). A cooling-down account gets the page of the per-network limit, before any tenant database read; when the
        // backoff cannot be read in time (CentralDb), the password is checked under the per-network limit only.
        var account = AuthenticationAccount.Tenant(tenant.Id, model.Email);
        var clientNetwork = AuthenticationRateLimiting.ClientNetwork(HttpContext);
        // Disposing the check ends it without a verdict if the request is cancelled or the check throws.
        await using var check = await _backoff.BeginAsync(account, clientNetwork, ct);
        if (check.Decision.Refused)
            return WebAuthenticationRateLimiting.AccountCoolingDown(this, model, AuthenticationRateLimitPolicies.TenantLogin, check.Decision);

        var session = await _authValidation.ValidateAsync(tenant.Id, model.Email, model.Password, ct);
        if (session is null)
        {
            await check.RecordFailureAsync();
            ModelState.AddModelError(string.Empty, _localizer["Auth.InvalidCredentials"].Value);
            return View(model);
        }

        // A verified password uses no failure of the account or of the network.
        await check.RecordSuccessAsync();
        CredentialAttempts.Complete(HttpContext, CredentialAttemptResult.Succeeded);

        ExpireTenantAuthCookies();
        var principal = await SignInSessionAsync(session, model.RememberMe, ct);

        // A login is a password sign-in that established the session. Credential checks alone
        // (/api/auth/validate), the signup welcome link and cookie authentication do not record one.
        await _loginRecorder.RecordSuccessfulLoginAsync(tenant.Id, session.UserId, ct);

        // A safe local ReturnUrl the new session may open, otherwise the role's landing page (WAS-113). A session that
        // may open neither (obsolete Staff) goes back to the login page, where its rejected cookie is not followed.
        return Redirect(await _landingPages.ResolveAsync(principal, model.ReturnUrl, HttpContext) ?? "/auth/login");
    }

    [AllowAnonymous]
    [HttpGet("welcome")]
    public async Task<IActionResult> Welcome([FromQuery] string? token, [FromQuery] string? culture, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null)
        {
            return Redirect("/tenant-address-required");
        }

        // The language the signup form was filled in: its cookie stayed on the signup host, so it is written again here.
        if (SupportedCultures.NormalizeOrNull(culture) is { } language)
            CultureCookie.Append(HttpContext, _environment, language);

        var payload = _signupCompletionTokens.ValidateAndConsume(token);
        // The session is built from the user's current row (role, active state, security stamp), not from the
        // values the link was issued with.
        var session = payload is null || payload.TenantId != tenant.Id
            ? null
            : await _authValidation.GetActiveSessionAsync(tenant.Id, payload.UserId, ct);
        if (session is null)
        {
            // A used link opened again by a browser that the first use already signed in (a second tab, "Go to panel"
            // and the page's own redirect at once) goes to the panel with no error. Any other browser gets the
            // sign-in page, where an activated account signs in normally.
            if (await SignedInLandingPageAsync(tenant.Id) is { } landing)
                return Redirect(landing);

            TempData["AuthMessage"] = _localizer["Auth.WelcomeInvalid"].Value;
            return Redirect("/auth/login");
        }

        var principal = await SignInSessionAsync(session, rememberMe: false, ct);
        return Redirect(await _landingPages.GetLandingPageAsync(principal, HttpContext) ?? "/auth/login");
    }

    [AllowAnonymous]
    [HttpGet("forgot-password")]
    public IActionResult ForgotPassword()
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null)
            return Redirect("/tenant-address-required");

        return View(new ForgotPasswordViewModel());
    }

    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    [AuthenticationRateLimit(AuthenticationRateLimitPolicies.TenantForgotPassword)]
    [HttpPost("forgot-password")]
    public IActionResult ForgotPassword(ForgotPasswordViewModel model)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null)
            return Redirect("/tenant-address-required");

        if (!ModelState.IsValid)
            return View(model);

        // WAS-99: the request is queued and the page answers at once; the account lookup, the token and the email come
        // later in the background (TenantPasswordResetEmailService). Only an active user of this tenant gets a token and
        // an email, in that account's email language (WAS-300), and no more than the per-account limit allows (WAS-298).
        // The page is the same confirmation for every email, so neither its content nor its timing reveals whether an
        // account exists or reached its limit.
        var queued = _passwordResetRequests.TryEnqueue(new TenantPasswordResetRequest(
            tenant.Id,
            model.Email,
            TenantWelcomeUrlBuilder.PasswordResetUrlFactory(Request, _environment, tenant.PrimaryDomain)));
        if (!queued)
        {
            // A full or stopping queue: the same answer for every email, asking to try again. Nothing was looked up.
            ModelState.AddModelError(string.Empty, _localizer["Auth.ForgotPassword.TryAgain"].Value);
            Response.Headers.RetryAfter = ForgotPasswordRetryAfterSeconds;
            var retry = View(model);
            retry.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return retry;
        }

        return View(new ForgotPasswordViewModel { EmailSent = true });
    }

    [AllowAnonymous]
    [HttpGet("reset-password")]
    public IActionResult ResetPassword([FromQuery] string? token)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null)
            return Redirect("/tenant-address-required");

        if (IsClearlyMalformedResetToken(token))
        {
            return View(new ResetPasswordViewModel
            {
                IsInvalidToken = true
            });
        }

        return View(new ResetPasswordViewModel { Token = token!.Trim() });
    }

    // WAS-296: every submission counts against the tenant and client network's limit; one over it gets this form again
    // with status 429 before the token is looked up or anything is written.
    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    [AuthenticationRateLimit(AuthenticationRateLimitPolicies.TenantResetPassword)]
    [HttpPost("reset-password")]
    public async Task<IActionResult> ResetPassword(ResetPasswordViewModel model, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null)
            return Redirect("/tenant-address-required");

        if (!ModelState.IsValid)
            return View(model);

        var result = await _passwordReset
            .ResetPasswordAsync(tenant.Id, model.Token, model.NewPassword, ct)
            .ConfigureAwait(false);

        if (result.IsSuccess)
        {
            TempData["AuthSuccess"] = _localizer["Auth.ResetPassword.Updated"].Value;
            return RedirectToAction(nameof(Login));
        }

        if (result.Outcome == TenantPasswordResetOutcome.InvalidPassword)
        {
            foreach (var error in result.ValidationErrors)
                ModelState.AddModelError(nameof(model.NewPassword), _localizer[error].Value);

            return View(model);
        }

        model.IsInvalidToken = true;
        ModelState.AddModelError(string.Empty, _localizer["Auth.ResetPassword.InvalidOrExpired"].Value);
        return View(model);
    }

    /// <summary>
    /// The one sign-in of the password login and the signup welcome link. The login session is stored in the tenant
    /// database first; if that fails, <see cref="TenantSessionUnavailableException"/> propagates and no cookie is issued.
    /// </summary>
    private async Task<ClaimsPrincipal> SignInSessionAsync(AuthSessionResult session, bool rememberMe, CancellationToken ct)
    {
        var sessionId = await _sessions.CreateAsync(session.TenantId, session.UserId, ct);

        // Tenant, user, role, security stamp and the stored login session are revalidated on every request
        // (TenantCookieEvents).
        var claims = new List<Claim>(TenantSessionClaims.Create(
            session.TenantId,
            session.UserId,
            session.Role,
            session.SecurityStamp,
            sessionId))
        {
            new("Email", session.Email),
            new(ClaimTypes.Email, session.Email),
            new(ClaimTypes.Name, session.FullName),
        };

        var identity = new ClaimsIdentity(claims, AuthSchemes.Tenant);
        var principal = new ClaimsPrincipal(identity);

        await HttpContext.SignInAsync(
            AuthSchemes.Tenant,
            principal,
            AuthCookiePersistence.Create(rememberMe, AuthCookiePersistence.TenantPersistentDuration));
        return principal;
    }

    private static bool IsClearlyMalformedResetToken(string? token)
    {
        return string.IsNullOrWhiteSpace(token) || !Base64UrlTokenRegex.IsMatch(token.Trim());
    }

    /// <summary>
    /// The logout page, which the logout failure page links to as its "Try again" (WAS-186). It shows the same
    /// antiforgery-protected logout form as the menu, for the signed-in session; opening it revokes and signs out
    /// nothing. Like any page, it renews a cookie whose sliding renewal is due. A session that is no longer valid is
    /// signed out and challenged by the cookie scheme as on any page, so the browser lands on the login page.
    /// </summary>
    [Authorize(AuthenticationSchemes = AuthSchemes.Tenant)]
    [TenantLogout]
    [HttpGet("logout")]
    public IActionResult Logout() => View(new LogoutViewModel());

    /// <summary>
    /// Ends this login session on the server, then in the browser. The session is the authenticated cookie's own, for
    /// the tenant resolved from the host and the cookie's user; no request value names it. Its revocation is stored
    /// before the response, so every copy of the cookie, including a renewed one, is rejected from then on. Other
    /// sessions of the user are untouched. If the revocation cannot be stored (<see cref="TenantSessionUnavailableException"/>),
    /// nothing is signed out and the cookie is kept, not renewed either (<see cref="TenantCookieEvents"/>):
    /// <see cref="Middleware.TenantLogoutFailureMiddleware"/> shows the logout failure page, from which logout can be
    /// tried again.
    /// </summary>
    [Authorize(AuthenticationSchemes = AuthSchemes.Tenant)]
    [ValidateAntiForgeryToken]
    [TenantLogout]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        // The cookie scheme has just validated this principal for this tenant; anything else is not a session to end.
        if (tenant is null || !TenantSessionClaims.TryRead(User, out var session) || session.TenantId != tenant.Id)
            return Challenge(AuthSchemes.Tenant);

        await _sessions.RevokeAsync(tenant.Id, session.UserId, session.SessionId, ct);

        await HttpContext.SignOutAsync(AuthSchemes.Tenant);
        ExpireTenantAuthCookies();
        return Redirect("/auth/login");
    }

    private void ExpireTenantAuthCookies()
    {
        var options = new CookieOptions
        {
            HttpOnly = true,
            Path = "/",
            SameSite = SameSiteMode.Lax
        };

        Response.Cookies.Delete(TenantAuthCookieNames.Active, options);
    }
}

