using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Domain.Enums;
using Wasla.Web.Controllers;
using Wasla.Web.Models.Deliveries;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// Deliveries → Assignment (WAS-384): ready orders are given to the restaurant's own couriers, and the steps
/// a restaurant takes for a courier. Everyone who may manage orders, and only while the business has the courier package;
/// closing an undelivered order works without it and is the order's (<see cref="OrdersController.CloseUndelivered"/>).
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManageOrders)]
[CourierModuleRequired]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("deliveries")]
public sealed class DeliveriesController(
    ICurrentTenantService currentTenant,
    IDeliveryReader reader,
    IDeliveryService deliveries,
    IAuthorizationService authorization,
    IStringLocalizer<SharedResource> localizer) : BaseController
{
    /// <summary>A courier carries far fewer; it keeps one request from holding many orders.</summary>
    internal const int MaxOrdersPerRequest = 30;

    [HttpGet("")]
    public Task<IActionResult> Index([FromQuery] Guid? order, CancellationToken ct) => BoardAsync(board => View(board), order, ct);

    /// <summary>The board alone, which the page reads again every few seconds and after a step.</summary>
    [HttpGet("board")]
    public Task<IActionResult> Board(CancellationToken ct) => BoardAsync(board => PartialView("_Board", board), chosen: null, ct);

    /// <summary>Each order is decided on its own: one that is already with a courier does not stop the others.</summary>
    [ValidateAntiForgeryToken]
    [HttpPost("assign")]
    public async Task<IActionResult> Assign([FromForm] Guid courierId, [FromForm] Guid[] orderIds, CancellationToken ct)
    {
        var ids = orderIds.Distinct().ToList();
        if (ids.Count is 0 or > MaxOrdersPerRequest)
            return BadRequest(new DeliveryAnswer(Text("Couriers.Error.Failed"), "error"));

        var results = await deliveries.AssignAsync(TenantId, courierId, ids, CurrentUserId, ct);
        if (results.Any(r => r.Outcome == DeliveryOutcome.ModuleClosed))
            return NotFound();
        if (results.All(r => r.Outcome == DeliveryOutcome.CourierNotFound))
            return Conflict(new DeliveryAnswer(Text("Couriers.Error.NotFound"), "error"));

        return await SummaryAsync("Deliveries.Given", results.Select(r => (r.OrderId, r.Outcome)).ToList());
    }

    /// <summary>Takes back the packages the page showed at the courier; one that left meanwhile stays.</summary>
    [ValidateAntiForgeryToken]
    [HttpPost("withdraw")]
    public async Task<IActionResult> Withdraw([FromForm] Guid[] deliveryIds, [FromForm] Guid[] orderIds, CancellationToken ct)
    {
        if (deliveryIds.Length is 0 or > MaxOrdersPerRequest || deliveryIds.Length != orderIds.Length)
            return BadRequest(new DeliveryAnswer(Text("Couriers.Error.Failed"), "error"));

        var results = new List<(Guid OrderId, DeliveryOutcome Outcome)>();
        for (var i = 0; i < deliveryIds.Length; i++)
        {
            var outcome = await deliveries.WithdrawAsync(TenantId, deliveryIds[i], CurrentUserId, ct);
            if (outcome == DeliveryOutcome.ModuleClosed)
                return NotFound();
            results.Add((orderIds[i], outcome));
        }

        return await SummaryAsync("Deliveries.TakenBack", results);
    }

    /// <summary>One package is taken back, from the order's details.</summary>
    [ValidateAntiForgeryToken]
    [HttpPost("{id:guid}/withdraw")]
    public async Task<IActionResult> WithdrawOne(Guid id, CancellationToken ct) =>
        StepResult(await deliveries.WithdrawAsync(TenantId, id, CurrentUserId, ct), "Deliveries.Order.TakeBack.Done");

    /// <summary>
    /// The courier leaves again with a package that came back. The first departure is the order's own step
    /// (<see cref="OrdersController.HandToCourier"/>).
    /// </summary>
    [ValidateAntiForgeryToken]
    [HttpPost("{id:guid}/leave")]
    public async Task<IActionResult> Leave(Guid id, [FromForm] Guid courierId, CancellationToken ct)
    {
        var departures = await deliveries.StartTripAsync(TenantId, courierId, [id], DeliveryActor.Restaurant(CurrentUserId), ct);
        return StepResult(departures[0].Outcome, "Deliveries.Order.Leave.Done");
    }

    /// <summary>The courier told the restaurant that the package could not be handed over.</summary>
    [ValidateAntiForgeryToken]
    [HttpPost("{id:guid}/undelivered")]
    public async Task<IActionResult> Undelivered(Guid id, [FromForm] UndeliveredReason reason, CancellationToken ct) =>
        StepResult(
            await deliveries.ReportUndeliveredAsync(TenantId, id, reason, DeliveryActor.Restaurant(CurrentUserId), ct),
            "Deliveries.Order.Undelivered.Done");

    private Guid TenantId => currentTenant.CurrentTenant!.Id;

    private async Task<IActionResult> BoardAsync(Func<DeliveryBoardViewModel, IActionResult> show, Guid? chosen, CancellationToken ct)
    {
        if (await reader.GetBoardAsync(TenantId, ct) is not { } board)
            return NotFound();

        var managesCouriers = (await authorization.AuthorizeAsync(User, TenantPolicies.TenantOwner)).Succeeded;
        return show(new DeliveryBoardViewModel(board, managesCouriers, chosen));
    }

    /// <summary>What was done, then every order it was not done for with its reason.</summary>
    private async Task<IActionResult> SummaryAsync(string doneKey, IReadOnlyList<(Guid OrderId, DeliveryOutcome Outcome)> results)
    {
        // The steps are taken; reading the names no longer follows the request.
        var codes = await reader.GetOrderCodesAsync(TenantId, results.Select(r => r.OrderId).ToList(), CancellationToken.None);
        string Code(Guid id) => codes.TryGetValue(id, out var code) ? code : "—";
        var done = results.Where(r => r.Outcome == DeliveryOutcome.Done).Select(r => Code(r.OrderId)).ToList();
        var failed = results.Where(r => r.Outcome != DeliveryOutcome.Done).ToList();

        var sentences = failed.Select(r => localizer[
            r.Outcome switch
            {
                DeliveryOutcome.AlreadyWithCourier => "Deliveries.Fail.AlreadyWithCourier",
                DeliveryOutcome.OrderNotReady => "Deliveries.Fail.NotReady",
                DeliveryOutcome.NotDeliveredByRestaurant => "Deliveries.Fail.NotOwnCourier",
                DeliveryOutcome.InvalidStatus => "Deliveries.Fail.Changed",
                DeliveryOutcome.Busy => "Deliveries.Fail.Busy",
                _ => "Deliveries.Fail.NotFound"
            },
            DeliveryText.Isolated(Code(r.OrderId))].Value);
        if (done.Count > 0)
            sentences = sentences.Prepend(DeliveryText.Orders(doneKey, done, localizer));

        var answer = new DeliveryAnswer(string.Join(" ", sentences), failed.Count == 0 ? "success" : done.Count > 0 ? "warning" : "error");
        return done.Count > 0 ? Json(answer) : Conflict(answer);
    }

    private IActionResult StepResult(DeliveryOutcome outcome, string doneKey) => outcome switch
    {
        DeliveryOutcome.Done or DeliveryOutcome.DoneWithoutPlatformAnswer => Json(new DeliveryAnswer(Text(doneKey), "success")),
        DeliveryOutcome.ModuleClosed => NotFound(),
        DeliveryOutcome.Busy => Conflict(new DeliveryAnswer(Text("Deliveries.Fail.OrderBusy"), "error")),
        _ => Conflict(new DeliveryAnswer(Text("Deliveries.Fail.OrderChanged"), "error"))
    };

    private string Text(string key) => localizer[key].Value;
}
