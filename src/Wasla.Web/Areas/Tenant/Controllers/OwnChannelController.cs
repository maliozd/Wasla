using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.OwnChannel;
using Wasla.Infrastructure.Options;
using Wasla.Web.Controllers;
using Wasla.Web.Couriers;
using Wasla.Web.Models.OwnChannel;
using Wasla.Web.OwnChannel;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// The restaurant's own order page (WAS-412): whether it is published, its address with a QR code, and what it offers.
/// Owner and Manager, and only while the business has the right. The first publishing is the Owner's request to the Wasla team
/// (WAS-410), because the page is charged from then on; afterwards both open and close the page.
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.TenantManagerOrOwner)]
[OwnChannelRequired]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("own-channel")]
public sealed class OwnChannelController(
    ICurrentTenantService currentTenant,
    IOwnChannelSettingsService settings,
    IOwnChannelPublishingService publishing,
    IAuthorizationService authorization,
    IWebHostEnvironment environment,
    IOptions<TenantOnboardingOptions> onboarding,
    IStringLocalizer<SharedResource> localizer) : BaseController
{
    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var current = await settings.GetAsync(Tenant.Id, ct);
        return View(await PageAsync(current, OwnChannelSettingsForm.From(current.Settings), ct));
    }

    [ValidateAntiForgeryToken]
    [HttpPost("")]
    public async Task<IActionResult> Save([FromForm] OwnChannelSettingsForm form, CancellationToken ct)
    {
        // The page always sends the whole week; anything else is not its form, and a missing day must not become a closed one.
        if (!ModelState.IsValid || form.Days.Count != OwnChannelOpeningHours.Week.Count)
            return BadRequest();

        var current = await settings.GetAsync(Tenant.Id, ct);
        var input = Read(form, current.Settings);
        if (ModelState.IsValid)
        {
            var result = await settings.SaveAsync(Tenant.Id, input, ct);
            if (result.Succeeded)
            {
                TempData["Success"] = localizer["OwnChannel.Settings.Saved"].Value;
                return RedirectToAction(nameof(Index));
            }

            ViewData["MustStayComplete"] = result.Problems.Any(OwnChannelPageViewModel.IsMissing);
            foreach (var problem in result.Problems)
                ModelState.AddModelError(OwnChannelPageViewModel.FieldOf(problem) ?? string.Empty, localizer.Text(problem));
        }

        return View(nameof(Index), await PageAsync(current, form, ct));
    }

    [ValidateAntiForgeryToken]
    [HttpPost("publish")]
    public async Task<IActionResult> Publish(CancellationToken ct) => Answer(await publishing.PublishAsync(Tenant.Id, ct));

    /// <summary>The first time the page is not published at once: the Wasla team approves it.</summary>
    [ValidateAntiForgeryToken]
    [Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManageTenantSettings)]
    [HttpPost("publish-request")]
    public async Task<IActionResult> RequestPublishing(CancellationToken ct) => Answer(await publishing.RequestAsync(Tenant.Id, CurrentUserId, ct));

    [ValidateAntiForgeryToken]
    [HttpPost("stop")]
    public async Task<IActionResult> Stop(CancellationToken ct)
    {
        await publishing.StopAsync(Tenant.Id, ct);
        TempData["Success"] = localizer["OwnChannel.Stop.Done"].Value;
        return RedirectToAction(nameof(Index));
    }

    [HttpGet("qr")]
    public IActionResult QrCode() => File(CourierQrCode.ToPng(OrderPageUrl()), "image/png", $"{Tenant.Slug}-qr.png");

    private ResolvedTenantDto Tenant => currentTenant.CurrentTenant!;

    private string OrderPageUrl() => TenantWelcomeUrlBuilder.BuildOrderPageUrl(Request, environment, onboarding.Value.OrderPageOf(Tenant.PrimaryDomain));

    private async Task<OwnChannelPageViewModel> PageAsync(OwnChannelSettingsView current, OwnChannelSettingsForm form, CancellationToken ct)
    {
        var url = OrderPageUrl();
        var mayRequest = (await authorization.AuthorizeAsync(User, TenantPolicies.CanManageTenantSettings)).Succeeded;
        return new OwnChannelPageViewModel(
            current.IsPublished, current.Missing, await publishing.GetAsync(Tenant.Id, ct), mayRequest, url, CourierQrCode.ToDataUri(url), form);
    }

    /// <summary>What is missing is on the page itself, and so is the request that waits.</summary>
    private RedirectToActionResult Answer(OwnChannelPublishResult result)
    {
        var (kind, key) = result.Outcome switch
        {
            OwnChannelPublishOutcome.Published => ("Success", "OwnChannel.Publish.Done"),
            OwnChannelPublishOutcome.Requested => ("Success", "OwnChannel.Publish.Requested"),
            _ => ("Error", "OwnChannel.Publish.Refused")
        };
        TempData[kind] = localizer[key].Value;
        return RedirectToAction(nameof(Index));
    }

    /// <summary>The typed settings. What cannot be read becomes an error at its field.</summary>
    private OwnChannelSettingsInput Read(OwnChannelSettingsForm form, OwnChannelSettingsInput stored)
    {
        var fee = stored.DeliveryFee;
        var minimum = stored.MinimumDeliveryAmount;
        var areas = stored.DeliveryAreas;

        // Without delivery its fields are not on the screen, so they keep their stored values and cannot refuse the form.
        if (form.OffersDelivery)
        {
            areas = OwnChannelDeliveryAreas.Parse(form.DeliveryAreas);
            if (!OwnChannelAmount.TryParseOrZero(form.DeliveryFee, out fee))
                ModelState.AddModelError(nameof(form.DeliveryFee), localizer.Text(OwnChannelProblem.DeliveryAmountInvalid));
            if (!OwnChannelAmount.TryParseOrZero(form.MinimumDeliveryAmount, out minimum))
                ModelState.AddModelError(nameof(form.MinimumDeliveryAmount), localizer.Text(OwnChannelProblem.DeliveryAmountInvalid));
        }

        return new OwnChannelSettingsInput(
            form.OffersPickup,
            form.OffersDelivery,
            form.AcceptsCash,
            form.AcceptsCard,
            form.MealCards,
            form.ContactPhone,
            form.PickupAddress,
            fee,
            minimum,
            areas,
            new OwnChannelOpeningHours(ReadWeek(form)));
    }

    private List<KeyValuePair<DayOfWeek, OwnChannelDayHours>> ReadWeek(OwnChannelSettingsForm form)
    {
        var week = new List<KeyValuePair<DayOfWeek, OwnChannelDayHours>>();
        for (var i = 0; i < form.Days.Count; i++)
        {
            var day = form.Days[i];
            if (day.IsClosed)
                continue;
            if (OwnChannelOpeningHours.TryTime(day.Opens, out var opens) && OwnChannelOpeningHours.TryTime(day.Closes, out var closes))
                week.Add(new(OwnChannelOpeningHours.Week[i], new OwnChannelDayHours(opens, closes)));
            else
                ModelState.AddModelError($"{nameof(form.Days)}[{i}].{nameof(day.Opens)}", localizer["OwnChannel.Hours.Invalid"].Value);
        }

        return week;
    }
}
