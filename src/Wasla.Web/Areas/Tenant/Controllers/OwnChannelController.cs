using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.OwnChannel;
using Wasla.Web.Controllers;
using Wasla.Web.Couriers;
using Wasla.Web.Models.OwnChannel;
using Wasla.Web.OwnChannel;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// The restaurant's own order page (WAS-412): whether it is published, its address with a QR code, and what it offers.
/// Owner and Manager, and only while the business has the right.
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.TenantManagerOrOwner)]
[OwnChannelRequired]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("own-channel")]
public sealed class OwnChannelController(
    ICurrentTenantService currentTenant,
    IOwnChannelSettingsService settings,
    IWebHostEnvironment environment,
    IStringLocalizer<SharedResource> localizer) : BaseController
{
    /// <summary>The customers' order page on the restaurant's own host.</summary>
    internal const string OrderPagePath = "/order";

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var current = await settings.GetAsync(Tenant.Id, ct);
        return View(Page(current, OwnChannelSettingsForm.From(current.Settings)));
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

        return View(nameof(Index), Page(current, form));
    }

    [ValidateAntiForgeryToken]
    [HttpPost("publish")]
    public async Task<IActionResult> Publish(CancellationToken ct)
    {
        // What is missing is on the page itself.
        var published = (await settings.PublishAsync(Tenant.Id, ct)).Succeeded;
        TempData[published ? "Success" : "Error"] = localizer[published ? "OwnChannel.Publish.Done" : "OwnChannel.Publish.Refused"].Value;
        return RedirectToAction(nameof(Index));
    }

    [ValidateAntiForgeryToken]
    [HttpPost("stop")]
    public async Task<IActionResult> Stop(CancellationToken ct)
    {
        await settings.StopAsync(Tenant.Id, ct);
        TempData["Success"] = localizer["OwnChannel.Stop.Done"].Value;
        return RedirectToAction(nameof(Index));
    }

    [HttpGet("qr")]
    public IActionResult QrCode() => File(CourierQrCode.ToPng(OrderPageUrl()), "image/png", $"{Tenant.Slug}-qr.png");

    private ResolvedTenantDto Tenant => currentTenant.CurrentTenant!;

    private string OrderPageUrl() => TenantWelcomeUrlBuilder.BuildTenantAddressUrl(Request, environment, Tenant.PrimaryDomain) + OrderPagePath;

    private OwnChannelPageViewModel Page(OwnChannelSettingsView current, OwnChannelSettingsForm form)
    {
        var url = OrderPageUrl();
        return new OwnChannelPageViewModel(current.IsPublished, current.Missing, url, CourierQrCode.ToDataUri(url), form);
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
