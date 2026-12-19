using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Onboarding.PilotInvitations;
using Wasla.Infrastructure.Options;

namespace Wasla.Web.Security;

/// <summary>
/// Closes a signup route that only serves creating a new registration while
/// <c>Wasla:TenantOnboarding:PublicSignupEnabled</c> is false (WAS-76). Without a payment provider a public signup can
/// never be completed, so the signup page explains that online registration is not open yet instead of offering a form.
/// A draft opened from a pilot invitation link is the only exception (see <see cref="IsAdmittedPilotDraftAsync"/>).
/// </summary>
/// <remarks>
/// A resource filter: it runs after the antiforgery check (an authorization filter), so a POST without a valid token is
/// rejected exactly as before, and before model binding, the signup rate limit and the action, so a closed request binds
/// no form, takes no rate-limit permit, hashes nothing and writes nothing. The status page of an existing registration
/// and the checkout pages do not carry it.
/// </remarks>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class PublicSignupRequiredAttribute : Attribute, IAsyncResourceFilter
{
    public const string UnavailableViewName = "Unavailable";

    public PublicSignupRequiredAttribute(bool showUnavailablePage = false)
    {
        ShowUnavailablePage = showUnavailablePage;
    }

    /// <summary>True for the signup page itself; the form's JSON lookups answer 404.</summary>
    public bool ShowUnavailablePage { get; }

    /// <summary>
    /// True only for the routes a pilot invitation's form needs (the page, the draft read, the restaurant and owner
    /// saves, the submit, the address lookups). Every other route stays closed for a pilot draft too.
    /// </summary>
    public bool AdmitsPilotDraft { get; init; }

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var options = context.HttpContext.RequestServices.GetRequiredService<IOptions<TenantOnboardingOptions>>().Value;
        if (options.PublicSignupEnabled || (AdmitsPilotDraft && await IsAdmittedPilotDraftAsync(context.HttpContext)))
        {
            await next();
            return;
        }

        var method = context.HttpContext.Request.Method;
        context.Result = ShowUnavailablePage
            ? new ViewResult
            {
                ViewName = UnavailableViewName,
                // A submitted form gets the same explanation with 404, so no client can take the submission as accepted.
                StatusCode = HttpMethods.IsGet(method) || HttpMethods.IsHead(method)
                    ? StatusCodes.Status200OK
                    : StatusCodes.Status404NotFound
            }
            : new NotFoundResult();
    }

    /// <summary>
    /// The one exception while public signup is closed: on a route marked <see cref="AdmitsPilotDraft"/>, a browser whose
    /// draft was opened from a pilot invitation that is still open (or that this draft completed) gets through, for that
    /// draft only. The draft
    /// comes from the protected draft cookie alone; no request value names an invitation here.
    /// </summary>
    private static async Task<bool> IsAdmittedPilotDraftAsync(HttpContext context)
    {
        var services = context.RequestServices;
        var cookie = new SignupDraftCookie(
            services.GetRequiredService<IDataProtectionProvider>(),
            services.GetRequiredService<IWebHostEnvironment>());
        if (cookie.Read(context.Request) is not { } draftId)
            return false;

        var invitations = services.GetService<IPilotInvitationService>();
        return invitations is not null && await invitations.AdmitsDraftAsync(draftId, context.RequestAborted);
    }
}
