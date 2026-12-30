using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Web.Controllers;
using Wasla.Web.Models.PlatformConnections;
using Wasla.Web.Routing;
using Wasla.Web.Security;
using Wasla.Web.Ui;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// The restaurant's store change request (WAS-347). Once a connection's store is locked (after its first connection),
/// the restaurant asks the Wasla team for another store here and may withdraw a request that is still open; the team
/// decides in Central Admin. Owners only, like every platform connection screen. The tenant always comes from the
/// server-side context, so another tenant's connection id is not found; every write posts the antiforgery token and is
/// checked again on the server.
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManageTenantSettings)]
[Route("platform-connections/{id:guid}/store-change")]
public sealed class StoreChangeRequestsController(
    ICurrentTenantService currentTenant,
    IStoreChangeRequestService storeChanges,
    IStringLocalizer<Wasla.Web.SharedResource> localizer) : BaseController
{
    [HttpGet("")]
    public async Task<IActionResult> Create(Guid id, CancellationToken ct)
    {
        var tenant = currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var context = await storeChanges.GetContextAsync(tenant.Id, id, ct);
        if (context is null) return NotFound();

        // Nothing to ask while the restaurant can still change the store itself, or while a request is open: its page
        // says so.
        if (!context.StoreLocked || context.Latest is { IsOpen: true })
            return Redirect(PlatformConnectionListPresentation.PageUrl(context.Platform, id));

        return View("Create", Form(context, new StoreChangeRequestFormViewModel()));
    }

    [ValidateAntiForgeryToken]
    [HttpPost("")]
    public async Task<IActionResult> Create(Guid id, StoreChangeRequestFormViewModel model, CancellationToken ct)
    {
        var tenant = currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var context = await storeChanges.GetContextAsync(tenant.Id, id, ct);
        if (context is null) return NotFound();

        if (!ModelState.IsValid)
            return View("Create", Form(context, model));

        var result = await storeChanges.RequestAsync(
            tenant.Id,
            id,
            CurrentUserId,
            new StoreChangeRequestInput(model.StoreId, model.SupplierId, model.RestaurantReference, model.Reason),
            ct);

        switch (result.Error)
        {
            case StoreChangeRequestError.None:
                TempData["Success"] = localizer["PlatformConnections.StoreChange.Sent"].Value;
                return Redirect(PlatformConnectionListPresentation.PageUrl(context.Platform, id));
            case StoreChangeRequestError.NotFound:
                return NotFound();
            case StoreChangeRequestError.NotLocked:
            case StoreChangeRequestError.AlreadyOpen:
                TempData["Error"] = localizer[StoreChangePresentation.ErrorKey(result.Error)!].Value;
                return Redirect(PlatformConnectionListPresentation.PageUrl(context.Platform, id));
            case StoreChangeRequestError.Invalid when result.MessageKey is not null:
                ModelState.AddModelError(FieldOf(result.MessageKey, context), localizer[result.MessageKey].Value);
                return View("Create", Form(context, model));
            default:
                ModelState.AddModelError(
                    context.Platform == Wasla.Domain.Enums.FoodPlatform.Yemeksepeti
                        ? nameof(StoreChangeRequestFormViewModel.RestaurantReference)
                        : nameof(StoreChangeRequestFormViewModel.StoreId),
                    localizer[StoreChangePresentation.ErrorKey(result.Error) ?? "PlatformConnections.UpdateFailed"].Value);
                return View("Create", Form(context, model));
        }
    }

    [ValidateAntiForgeryToken]
    [HttpPost("withdraw")]
    public async Task<IActionResult> Withdraw(Guid id, CancellationToken ct)
    {
        var tenant = currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var context = await storeChanges.GetContextAsync(tenant.Id, id, ct);
        if (context is null) return NotFound();

        var result = await storeChanges.WithdrawAsync(tenant.Id, id, ct);
        if (result.Error == StoreChangeRequestError.NotFound) return NotFound();

        if (result.Succeeded)
            TempData["Success"] = localizer["PlatformConnections.StoreChange.Withdrawn"].Value;
        else
            TempData["Error"] = localizer[StoreChangePresentation.ErrorKey(result.Error) ?? "PlatformConnections.UpdateFailed"].Value;

        return Redirect(PlatformConnectionListPresentation.PageUrl(context.Platform, id));
    }

    private static StoreChangeRequestFormViewModel Form(StoreChangeContext context, StoreChangeRequestFormViewModel model)
    {
        model.ConnectionId = context.ConnectionId;
        model.Platform = context.Platform;
        model.CurrentStoreId = context.CurrentStoreId;
        model.CurrentSupplierId = context.CurrentSupplierId;
        model.CurrentReference = context.CurrentReference;
        return model;
    }

    /// <summary>The form field a validation message belongs to.</summary>
    private static string FieldOf(string messageKey, StoreChangeContext context) => messageKey switch
    {
        _ when messageKey.StartsWith("PlatformConnections.StoreChange.Error.Reason", StringComparison.Ordinal) => nameof(StoreChangeRequestFormViewModel.Reason),
        "Validation.SupplierIdMaxLength" => nameof(StoreChangeRequestFormViewModel.SupplierId),
        _ when context.Platform == Wasla.Domain.Enums.FoodPlatform.Yemeksepeti => nameof(StoreChangeRequestFormViewModel.RestaurantReference),
        _ => nameof(StoreChangeRequestFormViewModel.StoreId)
    };
}
