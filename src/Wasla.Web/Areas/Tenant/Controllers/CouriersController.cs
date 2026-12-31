using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Web.Controllers;
using Wasla.Web.Couriers;
using Wasla.Web.Models.Couriers;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// Deliveries → Couriers (WAS-381): the restaurant's own couriers, their connection codes and phones. The Owner only, and
/// only while the business has the courier package. A connection code is in the answer to the request that made it and
/// nowhere else.
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.TenantOwner)]
[CourierModuleRequired]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("deliveries/couriers")]
public sealed class CouriersController(
    ICurrentTenantService currentTenant,
    ICourierManagementService couriers,
    IStringLocalizer<SharedResource> localizer) : BaseController
{
    [HttpGet("")]
    public Task<IActionResult> Index(CancellationToken ct) => ListAsync(list => View(list), ct);

    /// <summary>The list alone, which the page reads again after a change.</summary>
    [HttpGet("list")]
    public Task<IActionResult> List(CancellationToken ct) => ListAsync(list => PartialView("_CourierList", list), ct);

    [ValidateAntiForgeryToken]
    [HttpPost("")]
    public async Task<IActionResult> Add([FromForm] CourierAddInput input, CancellationToken ct) =>
        CodeResult(await couriers.AddAsync(TenantId, input.Name, input.PhoneNumber, ct));

    [ValidateAntiForgeryToken]
    [HttpPost("{id:guid}/code")]
    public async Task<IActionResult> NewCode(Guid id, CancellationToken ct) =>
        CodeResult(await couriers.CreateCodeAsync(TenantId, id, ct));

    /// <summary>Whether a phone has used the code the page shows.</summary>
    [HttpGet("{id:guid}/code/{codeId:guid}")]
    public async Task<IActionResult> CodeState(Guid id, Guid codeId, CancellationToken ct) =>
        Json(new { state = (await couriers.GetCodeStateAsync(TenantId, id, codeId, ct)).ToString() });

    [ValidateAntiForgeryToken]
    [HttpPost("{id:guid}/disconnect")]
    public async Task<IActionResult> Disconnect(Guid id, CancellationToken ct)
    {
        var outcome = await couriers.DisconnectPhoneAsync(TenantId, id, ct);
        return outcome == CourierOutcome.Done ? Json(new { message = Text("Couriers.Disconnect.Done") }) : Refusal(outcome);
    }

    [ValidateAntiForgeryToken]
    [HttpPost("{id:guid}/remove")]
    public async Task<IActionResult> Remove(Guid id, CancellationToken ct)
    {
        var removal = await couriers.RemoveAsync(TenantId, id, CurrentUserId, ct);
        if (removal.Outcome != CourierOutcome.Done)
            return Refusal(removal.Outcome);

        return Json(new
        {
            message = Text(removal switch
            {
                { ReturnedPackages: 0, PackagesOnTheWay: 0 } => "Couriers.Remove.Done",
                { PackagesOnTheWay: 0 } => "Couriers.Remove.DoneReturned",
                { ReturnedPackages: 0 } => "Couriers.Remove.DoneOnTheWay",
                _ => "Couriers.Remove.DoneBoth"
            })
        });
    }

    private Guid TenantId => currentTenant.CurrentTenant!.Id;

    private async Task<IActionResult> ListAsync(Func<CourierListViewModel, IActionResult> show, CancellationToken ct) =>
        await couriers.ListAsync(TenantId, ct) is { } list
            ? show(new CourierListViewModel(list.Select(CourierRowViewModel.From).ToList()))
            : NotFound();

    private IActionResult CodeResult(CourierCodeResult result) =>
        result.Code is { } code
            ? Json(new CourierCodeResponse(
                code.CourierId,
                code.CourierName,
                code.CodeId,
                code.Digits,
                CourierQrCode.ToDataUri(code.QrText),
                localizer["Couriers.Code.Title", code.CourierName].Value,
                localizer["Couriers.Connected.Title", code.CourierName].Value))
            : Refusal(result.Outcome);

    /// <summary>A closed module answers 404, as every courier address does; anything else says what to do.</summary>
    private IActionResult Refusal(CourierOutcome outcome) => outcome switch
    {
        CourierOutcome.ModuleClosed => NotFound(),
        CourierOutcome.NameRequired => BadRequest(new CourierRefusalResponse(Text("Couriers.Error.NameRequired"), "name")),
        CourierOutcome.NameTooLong => BadRequest(new CourierRefusalResponse(localizer["Couriers.Error.NameTooLong", CourierLimits.NameLength].Value, "name")),
        CourierOutcome.PhoneNumberInvalid => BadRequest(new CourierRefusalResponse(Text("Couriers.Error.PhoneInvalid"), "phoneNumber")),
        CourierOutcome.Busy => Conflict(new CourierRefusalResponse(Text("Couriers.Remove.Busy"))),
        _ => Conflict(new CourierRefusalResponse(Text("Couriers.Error.NotFound")))
    };

    private string Text(string key) => localizer[key].Value;
}
