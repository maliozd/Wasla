using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Security;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Web.Areas.Admin.Models;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Admin.Controllers;

/// <summary>
/// What businesses ask the team for in their own order channel: to publish their order page for the first time (WAS-410), or a
/// domain of their own for it (WAS-424). Approving publishes the page; a domain request is closed once the team spoke with the
/// business. Turning down needs a reason the business reads. Every decision is posted with the antiforgery token and
/// checked again on the server against the request's current state.
/// </summary>
[Area(AreaNames.Admin)]
[Authorize(AuthenticationSchemes = AuthSchemes.CentralAdmin)]
[AdminNotFoundPage]
[Route("admin/own-channel-requests")]
public sealed class OwnChannelRequestsController(
    ICentralAdminOwnChannelRequestService requests, IStringLocalizer<SharedResource> localizer, TimeProvider time) : Controller
{
    /// <summary>How many requests the list shows, the oldest first.</summary>
    public const int Shown = 200;

    public const string SuccessKey = "Admin.OwnChannelRequests.Success";
    public const string ErrorKey = "Admin.OwnChannelRequests.Error";

    private const string Approved = "Done.Approved";

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct) =>
        View(new AdminOwnChannelRequestsViewModel(await requests.ListWaitingAsync(Shown, ct), time.GetUtcNow().UtcDateTime));

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Details(Guid id, CancellationToken ct) =>
        await requests.GetAsync(id, ct) is { } request ? View(new AdminOwnChannelRequestViewModel(request)) : NotFound();

    [ValidateAntiForgeryToken]
    [HttpPost("{id:guid}/approve")]
    public async Task<IActionResult> Approve(Guid id, CancellationToken ct) =>
        CentralAdminSessionClaims.TryRead(User, out var session)
            ? await AnswerAsync(id, await requests.ApproveAsync(id, session.AdminUserId, ct), Approved, note: null, ct)
            : Forbid(AuthSchemes.CentralAdmin);

    [ValidateAntiForgeryToken]
    [HttpPost("{id:guid}/decline")]
    public async Task<IActionResult> Decline(Guid id, [FromForm] string? note, CancellationToken ct) =>
        CentralAdminSessionClaims.TryRead(User, out var session)
            ? await AnswerAsync(id, await requests.DeclineAsync(id, session.AdminUserId, note, ct), "Done.Declined", note, ct)
            : Forbid(AuthSchemes.CentralAdmin);

    private async Task<IActionResult> AnswerAsync(Guid id, AdminOwnChannelDecision decision, string done, string? note, CancellationToken ct)
    {
        switch (decision.Outcome)
        {
            case AdminOwnChannelOutcome.NotFound:
                return NotFound();
            case AdminOwnChannelOutcome.Done:
                TempData[SuccessKey] = Text(done == Approved && await requests.GetAsync(id, ct) is { Kind: OwnChannelRequestKind.Domain } ? "Done.Spoken" : done);
                return RedirectToAction(nameof(Details), new { id });
            case AdminOwnChannelOutcome.NotOpen:
                TempData[ErrorKey] = Text("Error.NotOpen");
                return RedirectToAction(nameof(Details), new { id });
        }

        // What is missing and the typed reason belong to this answer only, so the page comes back with them.
        if (await requests.GetAsync(id, ct) is not { } request)
            return NotFound();
        if (decision.Outcome != AdminOwnChannelOutcome.Incomplete)
            ModelState.AddModelError(nameof(note), Text($"Error.{decision.Outcome}"));
        return View(nameof(Details), new AdminOwnChannelRequestViewModel(request, decision.Missing, note));
    }

    private string Text(string key) => localizer["Admin.OwnChannelRequests." + key, OwnChannelRequest.DecisionNoteMaxLength].Value;
}
