using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Security;
using Wasla.Web.Areas.Admin.Models;
using Wasla.Web.Routing;
using Wasla.Web.Security;
using Wasla.Web.Ui;

namespace Wasla.Web.Areas.Admin.Controllers;

/// <summary>
/// Store change requests, the Wasla team's side (WAS-347). After a connection's first connection the restaurant can no
/// longer change its store; it asks, and the team applies the change here or turns it down with a note the restaurant
/// sees. Every decision is posted with the antiforgery token and checked again on the server against the request's
/// current state, so a withdrawal or another operator at the same moment is never overwritten.
/// </summary>
[Area(AreaNames.Admin)]
[Authorize(AuthenticationSchemes = AuthSchemes.CentralAdmin)]
[AdminNotFoundPage]
[Route("admin/store-change-requests")]
public sealed class StoreChangesController(
    ICentralAdminStoreChangeRequestService service,
    IStringLocalizer<SharedResource> localizer) : Controller
{
    /// <summary>How many requests the list shows.</summary>
    public const int Shown = 200;

    public const string SuccessKey = "Admin.StoreChanges.Success";
    public const string ErrorKey = "Admin.StoreChanges.Error";

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct) =>
        View(new AdminStoreChangeListViewModel(await service.ListAsync(Shown, ct)));

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Details(Guid id, CancellationToken ct)
    {
        var request = await service.GetAsync(id, ct);
        return request is null ? NotFound() : View(new AdminStoreChangeDetailViewModel(request));
    }

    [ValidateAntiForgeryToken]
    [HttpPost("{id:guid}/apply")]
    public async Task<IActionResult> Apply(Guid id, CancellationToken ct)
    {
        if (!CentralAdminSessionClaims.TryRead(User, out var session))
            return Forbid(AuthSchemes.CentralAdmin);

        var request = await service.GetAsync(id, ct);
        if (request is null)
            return NotFound();

        var result = await service.ApplyAsync(id, session.AdminUserId, ct);
        if (result == AdminStoreChangeResult.NotFound)
            return NotFound();

        TempData[result == AdminStoreChangeResult.Done ? SuccessKey : ErrorKey] =
            localizer[StoreChangePresentation.AdminResultKey(result, request.Platform, applying: true)].Value;
        return RedirectToAction(nameof(Details), new { id });
    }

    [ValidateAntiForgeryToken]
    [HttpPost("{id:guid}/decline")]
    public async Task<IActionResult> Decline(Guid id, [FromForm] string? note, CancellationToken ct)
    {
        if (!CentralAdminSessionClaims.TryRead(User, out var session))
            return Forbid(AuthSchemes.CentralAdmin);

        var request = await service.GetAsync(id, ct);
        if (request is null)
            return NotFound();

        var result = await service.DeclineAsync(id, session.AdminUserId, note, ct);
        switch (result)
        {
            case AdminStoreChangeResult.NotFound:
                return NotFound();
            case AdminStoreChangeResult.NoteRequired or AdminStoreChangeResult.NoteTooLong:
                // The note is kept, so the operator only fixes it.
                ModelState.AddModelError("note", localizer[StoreChangePresentation.AdminResultKey(result, request.Platform, applying: false)].Value);
                return View(nameof(Details), new AdminStoreChangeDetailViewModel(request, note));
            default:
                TempData[result == AdminStoreChangeResult.Done ? SuccessKey : ErrorKey] =
                    localizer[StoreChangePresentation.AdminResultKey(result, request.Platform, applying: false)].Value;
                return RedirectToAction(nameof(Details), new { id });
        }
    }
}
