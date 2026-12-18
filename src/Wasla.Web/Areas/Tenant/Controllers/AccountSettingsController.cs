using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Auth;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.Branding;
using Wasla.Domain.Enums;
using Wasla.Web.Controllers;
using Wasla.Web.Models.Settings;
using Wasla.Web.Routing;
using Wasla.Web.Security;
using Wasla.Web.Ui;

namespace Wasla.Web.Areas.Tenant.Controllers;

[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManageTenantSettings)]
[Route("settings/account")]
public sealed class AccountSettingsController : BaseController
{
    // Room for the multipart envelope around an oversized logo: a file up to about this size gets the localized
    // "too large" message; a larger request is refused before it is read.
    private const long LogoRequestLimitBytes = 8 * 1024 * 1024;

    private readonly ICurrentTenantService _currentTenant;
    private readonly IRestaurantLogoService _logos;
    private readonly IUserEmailLanguageService _emailLanguages;
    private readonly ITenantUserRoleService _users;
    private readonly IAuthorizationService _authorization;
    private readonly IStringLocalizer<Wasla.Web.SharedResource> _localizer;

    public AccountSettingsController(
        ICurrentTenantService currentTenant,
        IRestaurantLogoService logos,
        IUserEmailLanguageService emailLanguages,
        ITenantUserRoleService users,
        IAuthorizationService authorization,
        IStringLocalizer<Wasla.Web.SharedResource> localizer)
    {
        _currentTenant = currentTenant;
        _logos = logos;
        _emailLanguages = emailLanguages;
        _users = users;
        _authorization = authorization;
        _localizer = localizer;
    }

    /// <summary>
    /// The signed-in user's own profile and preferences, then the Restaurant section (WAS-301). The profile is read
    /// for the session's user only. The Restaurant section, and the logo read behind it, is decided here by the
    /// <c>CanManageTenantSettings</c> policy, not only by the page's own policy, so opening the page to more roles
    /// later does not open the restaurant's settings with it.
    /// </summary>
    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var user = await _users.GetUserAsync(tenant.Id, CurrentUserId, ct).ConfigureAwait(false);
        if (user is null) return NotFound();

        var canManageRestaurant = (await _authorization.AuthorizeAsync(User, TenantPolicies.CanManageTenantSettings).ConfigureAwait(false)).Succeeded;
        var canOpenOrderSettings = (await _authorization.AuthorizeAsync(User, TenantPolicies.TenantManagerOrOwner).ConfigureAwait(false)).Succeeded;
        var logo = canManageRestaurant ? await _logos.GetCurrentAsync(tenant.Id, ct).ConfigureAwait(false) : null;
        var emailLanguage = await _emailLanguages.GetAsync(tenant.Id, CurrentUserId, ct).ConfigureAwait(false);
        return View(new AccountSettingsViewModel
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
            HasSavedEmailLanguage = emailLanguage?.Saved is not null
        });
    }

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
