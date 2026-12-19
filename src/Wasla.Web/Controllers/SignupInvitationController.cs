using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Wasla.Application.Abstractions.Onboarding.PilotInvitations;
using Wasla.Application.Abstractions.Onboarding.RegistrationDrafts;
using Wasla.Infrastructure.Security.RateLimiting;
using Wasla.Web.Models.Signup;
using Wasla.Web.Security;

namespace Wasla.Web.Controllers;

/// <summary>
/// The pilot invitation link (<c>/signup/invite/{token}</c> on the marketing host). A valid, unexpired, unused
/// invitation whose restaurant panel is prepared starts (or continues) a signup draft bound to it and opens the existing
/// signup form, even while public signup is closed. Opening the link never uses the invitation; only a completed form
/// does. An unknown, malformed, expired or used invitation gets a localized page that says which, and creates nothing.
/// </summary>
/// <remarks>
/// The token travels only in this request: the answer is a redirect to <c>/signup</c> with
/// <c>Referrer-Policy: no-referrer</c>, so it does not stay in the address bar or reach another site. Opening the link is
/// limited per client network like draft creation (<see cref="AuthenticationRateLimitPolicies.SignupDraftCreation"/>).
/// </remarks>
[AllowAnonymous]
[Route("signup/invite")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SignupInvitationController : Controller, IAuthenticationRateLimitResponder
{
    public const string UnavailableViewName = "Unavailable";

    private readonly IPilotInvitationService _invitations;
    private readonly SignupDraftCookie _draftCookie;

    public SignupInvitationController(
        IPilotInvitationService invitations,
        IDataProtectionProvider dataProtection,
        IWebHostEnvironment environment)
    {
        _invitations = invitations;
        _draftCookie = new SignupDraftCookie(dataProtection, environment);
    }

    [AuthenticationRateLimit(AuthenticationRateLimitPolicies.SignupDraftCreation)]
    [HttpGet("{token}")]
    public async Task<IActionResult> Open(string token, CancellationToken ct)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        var result = await _invitations.OpenAsync(token, _draftCookie.Read(Request), ct);
        if (result is { Outcome: PilotInvitationOpenOutcome.Opened, DraftId: { } draftId, DraftExpiresAtUtc: { } expiresAt })
        {
            _draftCookie.Issue(HttpContext, draftId, new DateTimeOffset(DateTime.SpecifyKind(expiresAt, DateTimeKind.Utc)));
            return Redirect(Url.Action(nameof(SignupController.Index), "Signup")!);
        }

        return Unavailable(result.Outcome switch
        {
            PilotInvitationOpenOutcome.Expired => SignupErrorCodes.InvitationExpired,
            PilotInvitationOpenOutcome.Used => SignupErrorCodes.InvitationUsed,
            PilotInvitationOpenOutcome.NotReady => SignupErrorCodes.InvitationNotReady,
            _ => SignupErrorCodes.InvitationInvalid
        });
    }

    Task<IActionResult> IAuthenticationRateLimitResponder.RateLimitedAsync(ActionExecutingContext context)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        return Task.FromResult<IActionResult>(Unavailable(SignupErrorCodes.TooManyAttempts));
    }

    private ViewResult Unavailable(string code)
    {
        var view = View(UnavailableViewName, new SignupInvitationUnavailableViewModel { Code = code });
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
