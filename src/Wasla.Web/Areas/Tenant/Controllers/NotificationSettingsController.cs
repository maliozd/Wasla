using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Notifications;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Web.Controllers;
using Wasla.Web.Models.Notifications;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant)]
[Route("notification-settings")]
public sealed class NotificationSettingsController : BaseController
{
    private readonly ICurrentTenantService _currentTenant;
    private readonly IUserNotificationSettingsService _settings;
    private readonly IValidator<UpdateNotificationSettingsCommand> _validator;
    private readonly IWebHostEnvironment _env;
    private readonly IStringLocalizer<SharedResource> _localizer;
    private readonly IFileVersionProvider _fileVersions;

    public NotificationSettingsController(
        ICurrentTenantService currentTenant,
        IUserNotificationSettingsService settings,
        IValidator<UpdateNotificationSettingsCommand> validator,
        IWebHostEnvironment env,
        IStringLocalizer<SharedResource> localizer,
        IFileVersionProvider fileVersions)
    {
        _currentTenant = currentTenant;
        _settings = settings;
        _validator = validator;
        _env = env;
        _localizer = localizer;
        _fileVersions = fileVersions;
    }

    [HttpGet("")]
    public async Task<IActionResult> Get(CancellationToken ct = default)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var s = await _settings.GetAsync(tenant.Id, CurrentUserId, ct);
        var sounds = ResolveSounds();

        var vm = new NotificationSettingsViewModel
        {
            NewOrderSoundEnabled = s.NewOrderSoundEnabled,
            NewOrderSoundName = s.NewOrderSoundName,
            NewOrderSoundRepeatCount = s.NewOrderSoundRepeatCount,
            NewOrderSoundVolumePercent = ToPercent(s.NewOrderSoundVolume),
            ShowBrowserNotification = s.ShowBrowserNotification,
            NewOrderHighlightColor = s.NewOrderHighlightColor,
            NewOrderHighlightBehavior = s.NewOrderHighlightBehavior,
            NewOrderHighlightDurationSeconds = s.NewOrderHighlightDurationSeconds,
            AvailableSounds = sounds
        };

        return PartialView("_NotificationSettingsModal", vm);
    }

    [HttpGet("current")]
    public async Task<IActionResult> Current(CancellationToken ct = default)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var s = await _settings.GetAsync(tenant.Id, CurrentUserId, ct);
        var percent = ToPercent(s.NewOrderSoundVolume);
        var sounds = ResolveSounds();
        return Ok(new
        {
            newOrderSoundEnabled = s.NewOrderSoundEnabled,
            newOrderSoundName = s.NewOrderSoundName,
            newOrderSoundRepeatCount = s.NewOrderSoundRepeatCount,
            newOrderSoundVolume = s.NewOrderSoundVolume,
            newOrderSoundVolumePercent = percent,
            showBrowserNotification = s.ShowBrowserNotification,
            newOrderHighlightColor = s.NewOrderHighlightColor,
            newOrderHighlightBehavior = s.NewOrderHighlightBehavior,
            newOrderHighlightDurationSeconds = s.NewOrderHighlightDurationSeconds,
            availableSounds = sounds.Select(x => new { name = x.Name, label = x.Label, url = x.Url })
        });
    }

    [ValidateAntiForgeryToken]
    [HttpPost("")]
    public async Task<IActionResult> Post([FromForm] NotificationSettingsViewModel model, CancellationToken ct = default)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        if (!IsValidPercent(model.NewOrderSoundVolumePercent))
        {
            ModelState.AddModelError(nameof(model.NewOrderSoundVolumePercent), _localizer["Notification.Validation.VolumePercentInvalid"].Value);
        }

        var volume = model.NewOrderSoundVolumePercent / 100m;

        var cmd = new UpdateNotificationSettingsCommand
        {
            NewOrderSoundEnabled = model.NewOrderSoundEnabled,
            NewOrderSoundName = model.NewOrderSoundName ?? "bell1",
            NewOrderSoundRepeatCount = model.NewOrderSoundRepeatCount,
            NewOrderSoundVolume = volume,
            ShowBrowserNotification = model.ShowBrowserNotification,
            NewOrderHighlightColor = model.NewOrderHighlightColor,
            NewOrderHighlightBehavior = model.NewOrderHighlightBehavior,
            NewOrderHighlightDurationSeconds = model.NewOrderHighlightDurationSeconds
        };

        if (!ModelState.IsValid)
        {
            model.AvailableSounds = ResolveSounds();
            if (WantsSettingsJsonResponse()) Response.StatusCode = StatusCodes.Status400BadRequest;
            return PartialView("_NotificationSettingsModal", model);
        }

        var validation = await _validator.ValidateAsync(cmd, ct);
        if (!validation.IsValid)
        {
            foreach (var e in validation.Errors)
                ModelState.AddModelError(e.PropertyName, _localizer[e.ErrorMessage].Value);
            model.AvailableSounds = ResolveSounds();
            if (WantsSettingsJsonResponse()) Response.StatusCode = StatusCodes.Status400BadRequest;
            return PartialView("_NotificationSettingsModal", model);
        }

        await _settings.UpdateAsync(tenant.Id, CurrentUserId, cmd, ct);

        if (WantsSettingsJsonResponse())
            return Json(new { success = true });

        model.AvailableSounds = ResolveSounds();
        return PartialView("_NotificationSettingsModal", model);
    }

    private bool WantsSettingsJsonResponse() =>
        string.Equals(Request.Headers["X-Requested-With"], "fetch", StringComparison.OrdinalIgnoreCase);

    [ValidateAntiForgeryToken]
    [HttpPost("enable")]
    public async Task<IActionResult> Enable([FromForm] NotificationSettingsViewModel model, CancellationToken ct = default)
    {
        model.NewOrderSoundEnabled = true;
        return await Post(model, ct);
    }

    [ValidateAntiForgeryToken]
    [HttpPost("disable")]
    public async Task<IActionResult> Disable([FromForm] NotificationSettingsViewModel model, CancellationToken ct = default)
    {
        model.NewOrderSoundEnabled = false;
        return await Post(model, ct);
    }

    private static bool IsValidPercent(int v) => v is 25 or 50 or 75 or 100;

    private static int ToPercent(decimal volume)
    {
        var p = (int)Math.Round(volume * 100m, MidpointRounding.AwayFromZero);
        if (p <= 25) return 25;
        if (p <= 50) return 50;
        if (p <= 75) return 75;
        return 100;
    }

    // Read through the provider UseStaticFiles serves from. WebRootPath is null when the content
    // root has no wwwroot (WAS-122); the provider is then empty and the .mp3 defaults apply.
    private IReadOnlyList<NotificationSettingsViewModel.SoundOption> ResolveSounds()
    {
        var soundFiles = _env.WebRootFileProvider.GetDirectoryContents("sounds")
            .Where(f => !f.IsDirectory)
            .Select(f => f.Name)
            .ToList();
        var result = new List<NotificationSettingsViewModel.SoundOption>();

        for (var i = 0; i < NotificationSoundOptions.AllowedNames.Count; i++)
        {
            var name = NotificationSoundOptions.AllowedNames[i];
            var match = soundFiles.FirstOrDefault(f => f.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase));

            var fileName = match ?? (name + ".mp3");
            // The content version, as asp-append-version adds it: a replaced sound keeps its name, and
            // without the version a browser could go on playing the old file from its cache.
            var url = _fileVersions.AddFileVersionToPath(Request.PathBase, "/sounds/" + fileName);

            result.Add(new NotificationSettingsViewModel.SoundOption
            {
                Name = name,
                // The stored name (bell1…) is an identifier; people see the sound's own name in their language.
                Label = _localizer["Notification.Sound." + name].Value,
                Url = url
            });
        }

        return result;
    }
}

