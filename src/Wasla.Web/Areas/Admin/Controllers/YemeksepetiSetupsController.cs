using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Admin;
using Wasla.Web.Areas.Admin.Models;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Admin.Controllers;

/// <summary>
/// Connecting restaurants to Yemeksepeti, the Wasla operator's side (WAS-328, Figma 2812:6043, 2840:6054, 2838:6378,
/// 2840:6125). The list shows every open setup, those that wait for an operator first, and the orders that arrived with a
/// Remote ID no restaurant holds. A setup's page shows what to send to Yemeksepeti (restaurant, Remote ID, restaurant
/// code, country, flow) and the steps the operator records: sent, mapped, or a problem. No step touches a server setting
/// or restarts a service, and no plugin credential is shown. Every step is posted with the antiforgery token and checked
/// again on the server against the setup's current state.
/// </summary>
[Area(AreaNames.Admin)]
[Authorize(AuthenticationSchemes = AuthSchemes.CentralAdmin)]
[AdminNotFoundPage]
[Route("admin/yemeksepeti")]
public sealed class YemeksepetiSetupsController(
    ICentralAdminYemeksepetiService service,
    TimeProvider time,
    IStringLocalizer<SharedResource> localizer) : Controller
{
    /// <summary>How many unknown-Remote-ID orders the list shows.</summary>
    public const int UnroutedOrdersShown = 100;

    public const string SuccessKey = "Admin.Yemeksepeti.Success";
    public const string ErrorKey = "Admin.Yemeksepeti.Error";

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var setups = await service.ListAsync(ct);
        var unrouted = await service.ListUnroutedOrdersAsync(UnroutedOrdersShown, ct);
        return View(new AdminYemeksepetiListViewModel(setups, unrouted, time.GetUtcNow().UtcDateTime));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Details(Guid id, CancellationToken ct)
    {
        var setup = await service.GetAsync(id, ct);
        if (setup is null)
            return NotFound();

        return View(new AdminYemeksepetiDetailViewModel(setup, time.GetUtcNow().UtcDateTime));
    }

    [ValidateAntiForgeryToken]
    [HttpPost("{id:guid}/sent")]
    public Task<IActionResult> MarkSent(Guid id, CancellationToken ct) =>
        StepAsync(id, service.MarkSentAsync, "Admin.Yemeksepeti.Done.Sent", ct);

    [ValidateAntiForgeryToken]
    [HttpPost("{id:guid}/mapped")]
    public Task<IActionResult> MarkMapped(Guid id, CancellationToken ct) =>
        StepAsync(id, service.MarkMappedAsync, "Admin.Yemeksepeti.Done.Mapped", ct);

    [ValidateAntiForgeryToken]
    [HttpPost("{id:guid}/problem")]
    public Task<IActionResult> ReportProblem(Guid id, CancellationToken ct) =>
        StepAsync(id, service.ReportProblemAsync, "Admin.Yemeksepeti.Done.Problem", ct);

    private async Task<IActionResult> StepAsync(
        Guid id, Func<Guid, CancellationToken, Task<AdminYemeksepetiActionResult>> step, string doneKey, CancellationToken ct)
    {
        switch (await step(id, ct))
        {
            case AdminYemeksepetiActionResult.Done:
                TempData[SuccessKey] = localizer[doneKey].Value;
                break;
            case AdminYemeksepetiActionResult.NotAllowed:
                // Another operator, or the restaurant, moved the setup on since the page was opened.
                TempData[ErrorKey] = localizer["Admin.Yemeksepeti.NotAllowed"].Value;
                break;
            default:
                return NotFound();
        }

        return RedirectToAction(nameof(Details), new { id });
    }
}
