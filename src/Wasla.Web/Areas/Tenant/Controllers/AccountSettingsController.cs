using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Auth;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.Branding;
using Wasla.Application.Security;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Security.RateLimiting;
using Wasla.Web.Controllers;
using Wasla.Web.Models.Settings;
using Wasla.Web.Routing;
using Wasla.Web.Security;
using Wasla.Web.Ui;

namespace Wasla.Web.Areas.Tenant.Controllers;

[Area(AreaNames.Tenant)]
// Every role opens its own account settings (WAS-301); the Restaurant section and its writes are the Owner's, checked here
// on the server by CanManageTenantSettings.
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.AuthenticatedTenantUser)]
[Route("settings/account")]
public sealed class AccountSettingsController : BaseController, IAuthenticationRateLimitResponder
{
    // Room for the multipart envelope around an oversized logo: a file up to about this size gets the localized
    // "too large" message; a larger request is refused before it is read.
    private const long LogoRequestLimitBytes = 8 * 1024 * 1024;

    private readonly ICurrentTenantService _currentTenant;
    private readonly IRestaurantLogoService _logos;
    private readonly IUserEmailLanguageService _emailLanguages;
    private readonly ITenantUserRoleService _users;
    private readonly ITenantOwnAccountService _ownAccount;
    private readonly IAccountAuthenticationBackoff _backoff;
    private readonly IAuthorizationService _authorization;
    private readonly IStringLocalizer<Wasla.Web.SharedResource> _localizer;

    public AccountSettingsController(
        ICurrentTenantService currentTenant,
        IRestaurantLogoService logos,
        IUserEmailLanguageService emailLanguages,
        ITenantUserRoleService users,
        ITenantOwnAccountService ownAccount,
        IAccountAuthenticationBackoff backoff,
        IAuthorizationService authorization,
        IStringLocalizer<Wasla.Web.SharedResource> localizer)
    {
        _currentTenant = currentTenant;
        _logos = logos;
        _emailLanguages = emailLanguages;
        _users = users;
        _ownAccount = ownAccount;
        _backoff = backoff;
        _authorization = authorization;
        _localizer = localizer;
    }

    /// <summary>The signed-in user's own account settings (WAS-301); see <see cref="BuildPageAsync"/>.</summary>
    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var page = await BuildPageAsync(PageForm.None, nameDraft: null, ct).ConfigureAwait(false);
        return page is null ? NotFound() : View(page);
    }

    /// <summary>
    /// Saves the signed-in user's own full name (WAS-301). Only the name changes: not the role, the active state or the
    /// security stamp, so no session ends. The user comes from the session, never from the request. The session's own
    /// cookie is re-issued with the new name, so the sidebar shows it at once. A refused name shows the page again with
    /// the name form open.
    /// </summary>
    [ValidateAntiForgeryToken]
    [HttpPost("name")]
    public async Task<IActionResult> ChangeName(AccountNameInput input, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();
        if (!TenantSessionClaims.TryRead(User, out var session))
            return Challenge(AuthSchemes.Tenant);

        if (ModelState.IsValid)
        {
            var result = await _ownAccount.ChangeNameAsync(tenant.Id, session.ToActor(), input.FullName!, ct).ConfigureAwait(false);
            if (result.Outcome == TenantOwnAccountOutcome.SessionNotCurrent)
                return await EndSessionAsync(passwordChanged: false).ConfigureAwait(false);

            if (result.Succeeded)
            {
                await TenantSessionDisplayName.RefreshAsync(HttpContext, input.FullName!.Trim()).ConfigureAwait(false);
                TempData["Success"] = _localizer["Settings.Profile.Name.Saved"].Value;
                return RedirectToAction(nameof(Index));
            }

            ModelState.AddModelError(nameof(AccountNameInput.FullName), _localizer["Validation.FullNameRequired"].Value);
        }

        return await PageAsync(PageForm.Name, input.FullName, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Changes the signed-in user's own password (WAS-301), every role alike. It needs the current password and a new one
    /// that meets the password policy, typed twice. Two limits apply, as at the login: per client network
    /// (<see cref="AuthenticationRateLimitPolicies.TenantPasswordChange"/>) and the account's cooldown, which the login
    /// shares because both check the same password. The new password is checked first, so a refused one uses no
    /// failure and reveals nothing about the current one. A changed password gets a new security stamp, which ends every
    /// session of the user, this one included: the browser is signed out and sent to the login page. Refusals show the
    /// page again with the password form open; the passwords are never sent back.
    /// </summary>
    [ValidateAntiForgeryToken]
    [CredentialAttemptLimit(AuthenticationRateLimitPolicies.TenantPasswordChange)]
    [EndsOwnSessions]
    [HttpPost("password")]
    public async Task<IActionResult> ChangePassword(AccountPasswordInput input, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();
        if (!TenantSessionClaims.TryRead(User, out var session))
            return Challenge(AuthSchemes.Tenant);

        if (!ModelState.IsValid)
            return await RefusedBeforeCheckAsync(ct).ConfigureAwait(false);

        // The same account as the login: the tenant resolved from the host and the email the session was signed in with.
        var email = User.FindFirstValue(ClaimTypes.Email);
        if (string.IsNullOrWhiteSpace(email))
        {
            // Every sign-in issues the email; a session without it is not one to change a password with.
            CredentialAttempts.Complete(HttpContext, CredentialAttemptResult.NotChecked);
            return await EndSessionAsync(passwordChanged: false).ConfigureAwait(false);
        }

        // Disposing the check ends it without a verdict if the request is cancelled, the check throws, or no password is
        // checked.
        await using var check = await _backoff.BeginAsync(
            AuthenticationAccount.Tenant(tenant.Id, email),
            AuthenticationRateLimiting.ClientNetwork(HttpContext),
            ct).ConfigureAwait(false);
        if (check.Decision.Refused)
        {
            WebAuthenticationRateLimiting.RefuseCoolingDownAccount(this, AuthenticationRateLimitPolicies.TenantPasswordChange, check.Decision);
            return await TooManyPasswordAttemptsAsync(ct).ConfigureAwait(false);
        }

        var result = await _ownAccount
            .ChangePasswordAsync(tenant.Id, session.ToActor(), input.CurrentPassword!, input.NewPassword!, ct)
            .ConfigureAwait(false);
        switch (result.Outcome)
        {
            case TenantOwnAccountOutcome.Updated:
                await check.RecordSuccessAsync().ConfigureAwait(false);
                CredentialAttempts.Complete(HttpContext, CredentialAttemptResult.Succeeded);
                return await EndSessionAsync(passwordChanged: true).ConfigureAwait(false);

            case TenantOwnAccountOutcome.WrongCurrentPassword:
                // Counts for the account and, by default, as a failure of the network.
                await check.RecordFailureAsync().ConfigureAwait(false);
                ModelState.AddModelError(nameof(AccountPasswordInput.CurrentPassword), _localizer["Settings.Password.WrongCurrent"].Value);
                return await PageAsync(PageForm.Password, nameDraft: null, ct).ConfigureAwait(false);

            case TenantOwnAccountOutcome.InvalidPassword:
                foreach (var error in result.PasswordErrors)
                    ModelState.AddModelError(nameof(AccountPasswordInput.NewPassword), _localizer[error].Value);
                return await RefusedBeforeCheckAsync(ct).ConfigureAwait(false);

            default:
                // The session ended in the meantime; no password was checked.
                CredentialAttempts.Complete(HttpContext, CredentialAttemptResult.NotChecked);
                return await EndSessionAsync(passwordChanged: false).ConfigureAwait(false);
        }
    }

    /// <summary>The page for a password change the network limit refused: the form open with the too-many-attempts message.</summary>
    async Task<IActionResult> IAuthenticationRateLimitResponder.RateLimitedAsync(ActionExecutingContext context) =>
        await TooManyPasswordAttemptsAsync(context.HttpContext.RequestAborted).ConfigureAwait(false);

    /// <summary>
    /// Saves the signed-in user's own email language (WAS-300): the language of their password reset and account emails.
    /// The UI language is not changed. Only <c>tr</c>, <c>en</c> and <c>ar</c> are accepted; anything else is refused
    /// with 400 and changes nothing. The user comes from the session, never from the request.
    /// </summary>
    [ValidateAntiForgeryToken]
    [HttpPost("email-language")]
    public async Task<IActionResult> SetEmailLanguage([FromForm(Name = "emailLanguage")] string? emailLanguage, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();
        if (!EmailLanguages.TryParseCode(emailLanguage, out var language))
            return BadRequest();

        if (!await _emailLanguages.SetAsync(tenant.Id, CurrentUserId, language, ct).ConfigureAwait(false))
            return NotFound();

        TempData["Success"] = _localizer["Settings.EmailLanguage.Saved"].Value;
        return RedirectToAction(nameof(Index));
    }

    /// <summary>
    /// Changes what the Live Screen header draws behind the current logo. Only the four style tokens are accepted;
    /// anything else is refused with 400 and changes nothing. The image and its URL stay the same.
    /// </summary>
    [Authorize(Policy = TenantPolicies.CanManageTenantSettings)]
    [ValidateAntiForgeryToken]
    [HttpPost("logo/background")]
    public async Task<IActionResult> SetLogoBackground([FromForm(Name = "background")] string? background, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();
        if (!RestaurantLogoBackgrounds.TryParse(background, out var value))
            return BadRequest();

        if (await _logos.SetBackgroundAsync(tenant.Id, value, ct).ConfigureAwait(false))
            TempData["Success"] = _localizer["Settings.RestaurantLogo.Background.Saved"].Value;
        else
            TempData["Error"] = _localizer["Settings.RestaurantLogo.Background.NoLogo"].Value;
        return RedirectToAction(nameof(Index));
    }

    [Authorize(Policy = TenantPolicies.CanManageTenantSettings)]
    [ValidateAntiForgeryToken]
    [HttpPost("logo")]
    [RequestSizeLimit(LogoRequestLimitBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = LogoRequestLimitBytes)]
    public async Task<IActionResult> UploadLogo(IFormFile? logo, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        RestaurantLogoError error;
        if (logo is null || logo.Length == 0)
        {
            error = RestaurantLogoError.Empty;
        }
        else if (logo.Length > RestaurantLogoImage.MaxBytes)
        {
            error = RestaurantLogoError.TooLarge;
        }
        else
        {
            // The file name and the browser's media type are ignored; the service checks the bytes themselves.
            using var buffer = new MemoryStream((int)logo.Length);
            await logo.CopyToAsync(buffer, ct).ConfigureAwait(false);
            error = (await _logos.SaveAsync(tenant.Id, buffer.ToArray(), ct).ConfigureAwait(false)).Error;
        }

        if (error == RestaurantLogoError.None)
            TempData["Success"] = _localizer["Settings.RestaurantLogo.Saved"].Value;
        else
            TempData["Error"] = ErrorMessage(error);
        return RedirectToAction(nameof(Index));
    }

    [Authorize(Policy = TenantPolicies.CanManageTenantSettings)]
    [ValidateAntiForgeryToken]
    [HttpPost("logo/remove")]
    public async Task<IActionResult> RemoveLogo(CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        await _logos.RemoveAsync(tenant.Id, ct).ConfigureAwait(false);
        TempData["Success"] = _localizer["Settings.RestaurantLogo.Removed"].Value;
        return RedirectToAction(nameof(Index));
    }

    private enum PageForm
    {
        None,
        Name,
        Password
    }

    /// <summary>
    /// The signed-in user's own profile, security and preferences, then the Restaurant section (WAS-301). Every role opens
    /// the page; the profile is read for the session's user only. The Restaurant section, and the logo read behind it, is
    /// decided here by the <c>CanManageTenantSettings</c> policy (the Owner), as its writes are, so the other roles never
    /// see or change the restaurant's settings. Null when there is no tenant or no such user.
    /// </summary>
    private async Task<AccountSettingsViewModel?> BuildPageAsync(PageForm openForm, string? nameDraft, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return null;

        var user = await _users.GetUserAsync(tenant.Id, CurrentUserId, ct).ConfigureAwait(false);
        if (user is null) return null;

        var canManageRestaurant = (await _authorization.AuthorizeAsync(User, TenantPolicies.CanManageTenantSettings).ConfigureAwait(false)).Succeeded;
        var canOpenOrderSettings = (await _authorization.AuthorizeAsync(User, TenantPolicies.TenantManagerOrOwner).ConfigureAwait(false)).Succeeded;
        var logo = canManageRestaurant ? await _logos.GetCurrentAsync(tenant.Id, ct).ConfigureAwait(false) : null;
        var emailLanguage = await _emailLanguages.GetAsync(tenant.Id, CurrentUserId, ct).ConfigureAwait(false);
        return new AccountSettingsViewModel
        {
            FullName = user.FullName,
            Email = user.Email,
            Role = user.Role,
            LastLoginAt = user.LastLoginAt,
            CanManageRestaurant = canManageRestaurant,
            CanOpenOrderSettings = canOpenOrderSettings,
            RestaurantName = canManageRestaurant ? tenant.Name : string.Empty,
            RestaurantLogoUrl = Url.RestaurantLogo(logo?.Version),
            RestaurantLogoBackground = logo?.Background ?? RestaurantLogoBackground.ThemeAware,
            EmailLanguage = emailLanguage?.Resolved ?? EmailLanguages.Default,
            HasSavedEmailLanguage = emailLanguage?.Saved is not null,
            NameFormOpen = openForm == PageForm.Name,
            NameDraft = openForm == PageForm.Name ? nameDraft : user.FullName,
            PasswordFormOpen = openForm == PageForm.Password
        };
    }

    /// <summary>The page again with one form open and the model state's errors; the response status is kept.</summary>
    private async Task<IActionResult> PageAsync(PageForm openForm, string? nameDraft, CancellationToken ct)
    {
        var page = await BuildPageAsync(openForm, nameDraft, ct).ConfigureAwait(false);
        return page is null ? NotFound() : View(nameof(Index), page);
    }

    /// <summary>A password change refused for its form or new password, before any password was checked.</summary>
    private Task<IActionResult> RefusedBeforeCheckAsync(CancellationToken ct)
    {
        CredentialAttempts.Complete(HttpContext, CredentialAttemptResult.NotChecked);
        return PageAsync(PageForm.Password, nameDraft: null, ct);
    }

    /// <summary>
    /// The page for a password change refused by a limit: status 429 and <c>Retry-After</c> are already set; the form is
    /// open with the too-many-attempts message, the same whichever limit applied.
    /// </summary>
    private async Task<IActionResult> TooManyPasswordAttemptsAsync(CancellationToken ct)
    {
        ModelState.AddModelError(AccountPasswordInput.FormErrorKey, _localizer["Settings.Password.TooManyAttempts"].Value);
        var page = await BuildPageAsync(PageForm.Password, nameDraft: null, ct).ConfigureAwait(false);
        if (page is null) return NotFound();

        var view = View(nameof(Index), page);
        view.StatusCode = StatusCodes.Status429TooManyRequests;
        return view;
    }

    /// <summary>
    /// Signs this browser out and sends it to the login page: after its own password change (every session of the user
    /// has ended), or when the session ended while the request ran.
    /// </summary>
    private async Task<IActionResult> EndSessionAsync(bool passwordChanged)
    {
        await HttpContext.SignOutAsync(AuthSchemes.Tenant).ConfigureAwait(false);
        if (passwordChanged)
            TempData["AuthSuccess"] = _localizer["Settings.Password.Changed"].Value;
        return Redirect("/auth/login");
    }

    private string ErrorMessage(RestaurantLogoError error) => error switch
    {
        RestaurantLogoError.TooLarge => _localizer["Settings.RestaurantLogo.Error.TooLarge",
            (RestaurantLogoImage.MaxBytes / (1024 * 1024)).ToString(CultureInfo.CurrentCulture)].Value,
        RestaurantLogoError.UnsupportedFormat => _localizer["Settings.RestaurantLogo.Error.UnsupportedFormat"].Value,
        RestaurantLogoError.InvalidImage => _localizer["Settings.RestaurantLogo.Error.Invalid"].Value,
        RestaurantLogoError.DimensionsTooLarge => _localizer["Settings.RestaurantLogo.Error.Dimensions",
            RestaurantLogoImage.MaxDimension.ToString(CultureInfo.CurrentCulture)].Value,
        _ => _localizer["Settings.RestaurantLogo.Error.Required"].Value
    };
}
