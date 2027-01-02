using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.OwnChannel;
using Wasla.Infrastructure.Options;
using Wasla.Web.Couriers;
using Wasla.Web.Models.OwnChannel;
using Wasla.Web.OwnChannel;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// The setup page of the restaurant's own order page (WAS-410): four steps, publishing, and the address to share. Owner and
/// Manager, and only while the business has the right. The first publishing is the Owner's request to the Wasla team, because
/// the page is charged from then on; afterwards both open and close the page. The menu step's changes are
/// <see cref="OwnChannelMenuController"/>'s.
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.TenantManagerOrOwner)]
[OwnChannelRequired]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("own-channel")]
public sealed class OwnChannelController(
    OwnChannelSetupPage page,
    ICurrentTenantService currentTenant,
    IOwnChannelSettingsService settings,
    IOwnChannelPublishingService publishing,
    IWebHostEnvironment environment,
    IOptions<TenantOnboardingOptions> onboarding,
    IStringLocalizer<SharedResource> localizer) : OwnChannelSetupController(page)
{
    /// <param name="product">The menu's product whose form is open.</param>
    /// <param name="add">The category a new product is written for.</param>
    /// <param name="category">The category whose name is open, or <see cref="OwnChannelSetupPage.NewCategory"/>.</param>
    /// <param name="typing">The restaurant writes its first products itself.</param>
    /// <param name="saved">What was just saved, to be shown.</param>
    /// <param name="domain">The row for the restaurant's own domain is open: <see cref="OwnChannelSetupUrls.OwnDomain"/> or <see cref="OwnChannelSetupUrls.NewDomain"/>.</param>
    [HttpGet("")]
    public async Task<IActionResult> Index(
        [FromQuery] OwnChannelSetupStep? step, [FromQuery] Guid? product, [FromQuery] Guid? add, [FromQuery] string? category, [FromQuery] bool typing, [FromQuery] Guid? saved,
        [FromQuery] string? domain, CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return NotFound();

        var categoryId = Guid.TryParse(category, out var id) ? id : (Guid?)null;
        return await SetupAsync(new OwnChannelSetupRequest(step)
        {
            ProductId = product,
            NewProductIn = add,
            Category = categoryId is not null || category == OwnChannelSetupPage.NewCategory ? new CategoryFormModel(categoryId, null) : null,
            IsTyping = typing,
            Saved = saved,
            Domain = domain is OwnChannelSetupUrls.OwnDomain or OwnChannelSetupUrls.NewDomain ? new OwnChannelDomainForm(domain == OwnChannelSetupUrls.OwnDomain) : null
        }, ct);
    }

    /// <summary>Saves one step of the settings and goes on to the next one that misses something.</summary>
    /// <param name="look">The page brings back what the tab kept over a reload or a change of language: shown, not saved.</param>
    [ValidateAntiForgeryToken]
    [HttpPost("steps/{step}")]
    public async Task<IActionResult> Save(OwnChannelSetupStep step, [FromForm] OwnChannelSettingsForm form, [FromForm] bool look, CancellationToken ct)
    {
        // The hours always come as a whole week; anything else is not the page's form, and a missing day must not become a closed one.
        if (!ModelState.IsValid || step == OwnChannelSetupStep.Menu || (step == OwnChannelSetupStep.Hours && form.Days.Count != OwnChannelOpeningHours.Week.Count))
            return BadRequest();
        if (look)
            return await SetupAsync(new OwnChannelSetupRequest(step) { Form = form }, ct);

        var current = await settings.GetAsync(Tenant.Id, ct);
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var input = OwnChannelSettingsReader.Read(step, form, current.Settings, errors, localizer);
        if (errors.Count == 0)
        {
            var result = await settings.SaveAsync(Tenant.Id, step, input, ct);
            if (result.Succeeded)
            {
                // A page that is public already changed for its customers, so that is said; during the setup the next step says it.
                if (current.IsPublished)
                    TempData["Success"] = localizer["OwnChannel.Settings.Saved"].Value;
                return ToStep(null);
            }

            foreach (var problem in result.Problems)
                errors[OwnChannelSettingsForm.FieldOf(problem) ?? string.Empty] = localizer.Text(problem);
        }

        form.Errors = errors;
        return await SetupAsync(new OwnChannelSetupRequest(step) { Form = form }, ct);
    }

    [ValidateAntiForgeryToken]
    [HttpPost("publish")]
    public async Task<IActionResult> Publish(CancellationToken ct) => Answer(await publishing.PublishAsync(Tenant.Id, ct));

    /// <summary>
    /// Opens a stopped page again from the Panel, which is shown again, or from the Live Screen, which stays and learns only
    /// whether it was done. When something is missing meanwhile, the Panel's user is taken to this page, which names it.
    /// </summary>
    [ValidateAntiForgeryToken]
    [HttpPost("reopen")]
    public async Task<IActionResult> Reopen(CancellationToken ct)
    {
        var result = await publishing.PublishAsync(Tenant.Id, ct);
        if (Request.Headers.XRequestedWith == "XMLHttpRequest")
            return result.Outcome == OwnChannelPublishOutcome.Published ? NoContent() : Conflict();

        var answer = Answer(result);
        return result.Outcome == OwnChannelPublishOutcome.Published ? RedirectToAction("Index", "Dashboard") : answer;
    }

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
        return ToStep(null);
    }

    [HttpGet("qr")]
    public IActionResult QrCode() => File(
        CourierQrCode.ToPng(TenantWelcomeUrlBuilder.BuildOrderPageUrl(Request, environment, onboarding.Value.OrderPageOf(Tenant.PrimaryDomain))),
        "image/png",
        $"{Tenant.Slug}-qr.png");

    private ResolvedTenantDto Tenant => currentTenant.CurrentTenant!;

    /// <summary>What is missing is on the page itself, and so is the request that waits.</summary>
    private RedirectToActionResult Answer(OwnChannelPublishResult result)
    {
        if (result.Outcome == OwnChannelPublishOutcome.Published)
            TempData["Success"] = localizer["OwnChannel.Publish.Done"].Value;
        else if (result.Outcome != OwnChannelPublishOutcome.Requested)
            TempData["Error"] = localizer["OwnChannel.Publish.Refused"].Value;
        return ToStep(null);
    }
}
