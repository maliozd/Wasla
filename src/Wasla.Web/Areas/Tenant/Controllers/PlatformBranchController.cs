using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Domain.Enums;
using Wasla.Web.Controllers;
using Wasla.Web.Models.PlatformManagement;
using Wasla.Web.PlatformManagement;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// The branch card of one platform connection (WAS-273). <see cref="Card"/> reads the branch from the provider and
/// answers the card's body; <see cref="SetStatus"/> opens or closes the branch through
/// <see cref="IPlatformCommandService"/> only and answers the card's status region with the recorded result, without
/// reading the provider again. While a command is under way, <see cref="FollowStatus"/> answers the status region again
/// from the database only (WAS-280). All answer partial HTML that the page's script puts into the card; no SignalR
/// (decision record <c>docs/integrations/platform-store-management.md</c>, "Screens and live updates").
/// </summary>
/// <remarks>
/// A tenant that is not on Orders, an unknown connection and another tenant's connection all answer 404 without a body. The
/// connection is always the tenant's own: no store or supplier id is taken from the request.
/// </remarks>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManagePlatformStoreAndMenu)]
[PlatformManagementRequired]
[Route("platform-management/connections/{connectionId:guid}/branch")]
public sealed class PlatformBranchController : BaseController
{
    internal const string BodyView = "~/Areas/Tenant/Views/PlatformManagement/_BranchCardBody.cshtml";
    internal const string StatusView = "~/Areas/Tenant/Views/PlatformManagement/_BranchStatus.cshtml";
    internal const string NoticeView = "~/Areas/Tenant/Views/PlatformManagement/_BranchNotice.cshtml";

    private readonly ICurrentTenantService _currentTenant;
    private readonly IPlatformBranchQuery _branches;
    private readonly IPlatformCommandService _commands;
    private readonly TimeProvider _time;

    public PlatformBranchController(
        ICurrentTenantService currentTenant,
        IPlatformBranchQuery branches,
        IPlatformCommandService commands,
        TimeProvider time)
    {
        _currentTenant = currentTenant;
        _branches = branches;
        _commands = commands;
        _time = time;
    }

    /// <summary>The card's read address.</summary>
    public static string CardPath(Guid connectionId) => $"/platform-management/connections/{connectionId:D}/branch";

    /// <summary>The Open and Close form's address; a GET of it is the follow-up check (WAS-280).</summary>
    public static string StatusPath(Guid connectionId) => $"{CardPath(connectionId)}/status";

    [HttpGet("")]
    public async Task<IActionResult> Card(Guid connectionId, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var result = await _branches.ReadAsync(tenant.Id, connectionId, ct);
        NoStore();
        return result switch
        {
            { Answer: PlatformBranchReadAnswer.Read, Branch: { } branch } =>
                PartialView(BodyView, PlatformBranchCardPresenter.Body(branch, StatusPath(connectionId), PlatformCommandIdempotencyKey.New(), Now())),
            { Answer: PlatformBranchReadAnswer.ConnectionInactive } =>
                PartialView(NoticeView, new PlatformBranchNoticeViewModel(PlatformBranchText.ConnectionInactive, NotSupported: false)),
            { Answer: PlatformBranchReadAnswer.CapabilityNotSupported } =>
                PartialView(NoticeView, new PlatformBranchNoticeViewModel(PlatformBranchText.NotOffered, NotSupported: true)),
            _ => NotFound()
        };
    }

    /// <summary>
    /// Opens or closes the branch. The form carries <c>targetStatus</c> (Open or Closed) and the idempotency key the card
    /// was rendered with; a repeated post of the same form returns the command the first one recorded. A close on a
    /// platform whose close takes a reason and a duration (WAS-334) also carries <c>closeReason</c> and
    /// <c>closeDuration</c>, which an open ignores; a close without them, or with values that do not parse, is 400.
    /// </summary>
    [HttpPost("status")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetStatus(
        Guid connectionId,
        [FromForm] string? targetStatus,
        [FromForm(Name = PlatformCommandIdempotencyKey.FieldName)] string? idempotencyKey,
        [FromForm(Name = PlatformBranchClosingForm.ReasonField)] string? closeReason,
        [FromForm(Name = PlatformBranchClosingForm.DurationField)] string? closeDuration,
        CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        PlatformTargetStatus? target = targetStatus switch
        {
            "Open" => PlatformTargetStatus.Open,
            "Closed" => PlatformTargetStatus.Closed,
            _ => null
        };
        if (target is null || string.IsNullOrWhiteSpace(idempotencyKey))
            return BadRequest();

        PlatformBranchClosingRequest? closing = null;
        if (target == PlatformTargetStatus.Closed && !PlatformBranchClosingForm.TryParse(closeReason, closeDuration, out closing))
            return BadRequest();

        var answer = await _commands.SetBranchStatusAsync(
            new PlatformBranchCommandRequest(tenant.Id, connectionId, CurrentUserId, target.Value, idempotencyKey, closing),
            ct);
        var status = PlatformCommandFeedback.StatusCodeFor(answer.Answer);
        if (status != StatusCodes.Status200OK)
            return StatusCode(status);

        // The recorded result, read back from the database only: the command's own request has just read the provider.
        var stored = await _branches.ReadStoredAsync(tenant.Id, connectionId, ct);
        NoStore();
        return stored switch
        {
            { Answer: PlatformBranchReadAnswer.Read, Branch: { } branch } =>
                PartialView(StatusView, PlatformBranchCardPresenter.Status(branch, StatusPath(connectionId), PlatformCommandIdempotencyKey.New(), answer, Now())),
            { Answer: PlatformBranchReadAnswer.ConnectionInactive } =>
                PartialView(NoticeView, new PlatformBranchNoticeViewModel(PlatformBranchText.ConnectionInactive, NotSupported: false)),
            { Answer: PlatformBranchReadAnswer.CapabilityNotSupported } =>
                PartialView(NoticeView, new PlatformBranchNoticeViewModel(PlatformBranchText.NotOffered, NotSupported: true)),
            _ => NotFound()
        };
    }

    /// <summary>
    /// The card's check while a command is under way (WAS-280): the status region again, from what Wasla stored only. It
    /// sends nothing to the platform and reads nothing from it; the Worker's verification reads keep the stored state
    /// current. <paramref name="command"/> is the command the card follows: while it is the branch's latest, its message is
    /// shown as the answer. The region says whether to ask again (<c>data-branch-follow-url</c>).
    /// </summary>
    [HttpGet("status")]
    public async Task<IActionResult> FollowStatus(Guid connectionId, Guid? command, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var stored = await _branches.ReadStoredAsync(tenant.Id, connectionId, ct);
        NoStore();
        return stored switch
        {
            { Answer: PlatformBranchReadAnswer.Read, Branch: { } branch } =>
                PartialView(StatusView, PlatformBranchCardPresenter.Status(
                    branch,
                    StatusPath(connectionId),
                    PlatformCommandIdempotencyKey.New(),
                    answer: null,
                    Now(),
                    followedCommandId: command)),
            { Answer: PlatformBranchReadAnswer.ConnectionInactive } =>
                PartialView(NoticeView, new PlatformBranchNoticeViewModel(PlatformBranchText.ConnectionInactive, NotSupported: false)),
            { Answer: PlatformBranchReadAnswer.CapabilityNotSupported } =>
                PartialView(NoticeView, new PlatformBranchNoticeViewModel(PlatformBranchText.NotOffered, NotSupported: true)),
            _ => NotFound()
        };
    }

    /// <summary>A card shows a state at one moment; neither the browser nor a proxy may answer a later read with it.</summary>
    private void NoStore() => Response.Headers.CacheControl = "no-store";

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;
}
