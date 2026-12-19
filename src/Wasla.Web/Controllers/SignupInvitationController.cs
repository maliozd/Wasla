using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Onboarding.PilotInvitations;
using Wasla.Application.Abstractions.Onboarding.RegistrationDrafts;
using Wasla.Application.Abstractions.Plans;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Security.RateLimiting;
using Wasla.Web.Models.Signup;
using Wasla.Web.Security;

namespace Wasla.Web.Controllers;

/// <summary>
/// The pilot invitation link (<c>/signup/invite?token=…</c> on the marketing host). A valid, unexpired, unused
/// invitation whose restaurant panel is prepared starts (or continues) a signup draft bound to it and opens the existing
/// signup form, even while public signup is closed. Opening the link never uses the invitation; only a completed form
/// does. An unknown, malformed, expired or used invitation gets a localized page that says which, and creates nothing.
/// </summary>
/// <remarks>
/// <para>The token travels only in this request: the answer is a redirect with <c>Referrer-Policy: no-referrer</c> to the
/// token-free opening page (<c>/signup/welcome</c>), so it does not stay in the address bar or reach another site.
/// Opening the link is limited per client network like draft creation
/// (<see cref="AuthenticationRateLimitPolicies.SignupDraftCreation"/>).</para>
/// <para>The token is a query value, never part of the path, as in the sign-in link (<c>/auth/welcome?token=…</c>):
/// Web's request log and the logging scope ASP.NET Core opens for each request carry the path only, so no log line written
/// while the link is handled holds the token. Nginx drops the query of both links from its access log
/// (<c>deploy/linux/nginx/wasla-https.conf</c>).</para>
/// </remarks>
[AllowAnonymous]
[Route("signup/invite")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SignupInvitationController : Controller, IAuthenticationRateLimitResponder
{
    public const string UnavailableViewName = "Unavailable";

    private readonly IPilotInvitationService _invitations;
    private readonly IRegistrationDraftService _drafts;
    private readonly IWaslaPlanCatalog _planCatalog;
    private readonly IStringLocalizer<SharedResource> _localizer;
    private readonly SignupOptions _signupOptions;
    private readonly SignupDraftCookie _draftCookie;

    public SignupInvitationController(
        IPilotInvitationService invitations,
        IRegistrationDraftService drafts,
        IWaslaPlanCatalog planCatalog,
        IStringLocalizer<SharedResource> localizer,
        IOptions<SignupOptions> signupOptions,
        IDataProtectionProvider dataProtection,
        IWebHostEnvironment environment)
    {
        _invitations = invitations;
        _drafts = drafts;
        _planCatalog = planCatalog;
        _localizer = localizer;
        _signupOptions = signupOptions.Value;
        _draftCookie = new SignupDraftCookie(dataProtection, environment);
    }

    [AuthenticationRateLimit(AuthenticationRateLimitPolicies.SignupDraftCreation)]
    [HttpGet]
    public async Task<IActionResult> Open([FromQuery] string? token, CancellationToken ct)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        var result = await _invitations.OpenAsync(token, _draftCookie.Read(Request), ct);
        if (result is { Outcome: PilotInvitationOpenOutcome.Opened, DraftId: { } draftId, DraftExpiresAtUtc: { } expiresAt })
        {
            _draftCookie.Issue(HttpContext, draftId, new DateTimeOffset(DateTime.SpecifyKind(expiresAt, DateTimeKind.Utc)));
            return RedirectToAction(nameof(Welcome));
        }

        return Unavailable(result.Outcome switch
        {
            PilotInvitationOpenOutcome.Expired => SignupErrorCodes.InvitationExpired,
            PilotInvitationOpenOutcome.Used => SignupErrorCodes.InvitationUsed,
            PilotInvitationOpenOutcome.NotReady => SignupErrorCodes.InvitationNotReady,
            _ => SignupErrorCodes.InvitationInvalid
        });
    }

    /// <summary>
    /// The invitation's opening page (Figma K1–K4), at a token-free address: the restaurant, its owner, the plan and the
    /// panel address from the invitation, and "Open invitation", which continues to the signup form. Only the browser
    /// whose draft was opened from an open invitation sees it; any other gets the invalid-invitation page.
    /// </summary>
    [HttpGet("~/signup/welcome")]
    public async Task<IActionResult> Welcome(CancellationToken ct)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        var draftId = _draftCookie.Read(Request);
        var draft = draftId is { } id && await _invitations.AdmitsDraftAsync(id, ct) ? await _drafts.GetAsync(id, ct) : null;
        if (draft is not { Pilot: { } pilot, IsSubmitted: false })
            return Unavailable(SignupErrorCodes.InvitationInvalid);

        var restaurant = draft.Restaurant ?? pilot.RestaurantPrefill;
        var plan = _planCatalog.FindByCode(draft.Plan?.PlanCode);
        return View("~/Views/Signup/InviteWelcome.cshtml", new PilotInviteWelcomeViewModel
        {
            RestaurantName = restaurant?.BusinessName ?? string.Empty,
            LocationLabel = string.Join(" / ", new[] { restaurant?.District, restaurant?.City }.Where(part => !string.IsNullOrWhiteSpace(part))),
            ContactName = draft.Owner?.FullName ?? pilot.OwnerFullNamePrefill ?? string.Empty,
            PlanName = plan is null ? draft.Plan?.PlanCode ?? string.Empty : _localizer[plan.DisplayNameKey].Value,
            PanelHost = pilot.PrimaryDomain,
            ContinueUrl = Url.Action(nameof(SignupController.Index), "Signup")!,
            LanguageReturnUrl = Url.Action(nameof(Welcome))!
        });
    }

    Task<IActionResult> IAuthenticationRateLimitResponder.RateLimitedAsync(ActionExecutingContext context)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        return Task.FromResult<IActionResult>(Unavailable(SignupErrorCodes.TooManyAttempts));
    }

    private ViewResult Unavailable(string code)
    {
        var view = View(UnavailableViewName, new SignupInvitationUnavailableViewModel { Code = code, SupportEmail = _signupOptions.SupportEmail });
        view.StatusCode = code switch
        {
            SignupErrorCodes.InvitationExpired or SignupErrorCodes.InvitationUsed => StatusCodes.Status410Gone,
            SignupErrorCodes.InvitationNotReady => StatusCodes.Status409Conflict,
            SignupErrorCodes.TooManyAttempts => StatusCodes.Status429TooManyRequests,
            _ => StatusCodes.Status404NotFound
        };
        return view;
    }
}
