using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.PlatformConnections;
using Wasla.Application.PlatformConnections.Yemeksepeti;
using Wasla.Domain.Enums;
using Wasla.Web.Controllers;
using Wasla.Web.Models.PlatformConnections;
using Wasla.Web.PlatformManagement;
using Wasla.Web.Routing;
using Wasla.Web.Security;
using Wasla.Web.Ui;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// The restaurant's Yemeksepeti page (WAS-328, Figma 2812:5535): without a connection, the form that asks only for the
/// restaurant's Yemeksepeti link or code; then the setup's steps ("Onay bekliyor", "Sipariş bekleniyor", "Bağlı" with the
/// last order, or a problem with its reason and next step), what the restaurant asked with, order intake on or off, and
/// removal. Owners only, like every platform connection screen; the tenant always comes from the server-side context. The
/// page never shows the Remote ID or a credential.
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanManageTenantSettings)]
[Route("platform-connections/yemeksepeti")]
public sealed class YemeksepetiConnectionController(
    ICurrentTenantService currentTenant,
    IYemeksepetiConnectionService yemeksepeti,
    IPlatformConnectionService connections,
    IStoreChangeRequestService storeChanges,
    IStringLocalizer<Wasla.Web.SharedResource> localizer) : BaseController
{
    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var tenant = currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var view = await yemeksepeti.GetAsync(tenant.Id, ct);
        if (view?.ConnectionId is not { } connectionId)
            return View("Connect", new YemeksepetiConnectFormViewModel());

        return View("Index", await PageAsync(tenant.Id, connectionId, view, ct));
    }

    /// <summary>The form again, filled with what the restaurant gave, while it may still correct it.</summary>
    [HttpGet("correct")]
    public async Task<IActionResult> Correct(CancellationToken ct)
    {
        var tenant = currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var view = await yemeksepeti.GetAsync(tenant.Id, ct);
        if (view?.Setup is not { RestaurantMayCorrect: true } setup)
            return Redirect(PlatformConnectionListPresentation.YemeksepetiPageUrl);

        return View("Connect", new YemeksepetiConnectFormViewModel { RestaurantReference = setup.RestaurantReference, IsCorrection = true });
    }

    [ValidateAntiForgeryToken]
    [HttpPost("")]
    public async Task<IActionResult> Submit(YemeksepetiConnectFormViewModel model, CancellationToken ct)
    {
        var tenant = currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        if (!ModelState.IsValid)
            return View("Connect", model);

        var result = await yemeksepeti.RequestAsync(tenant.Id, model.RestaurantReference, ct);
        if (!result.Succeeded)
        {
            if (result.Error == YemeksepetiRequestError.NotFound)
                return NotFound();

            ModelState.AddModelError(nameof(YemeksepetiConnectFormViewModel.RestaurantReference), localizer[YemeksepetiSetupPresentation.ErrorKey(result)].Value);
            return View("Connect", model);
        }

        TempData["Success"] = localizer[model.IsCorrection
            ? "PlatformConnections.Yemeksepeti.Corrected"
            : "PlatformConnections.Yemeksepeti.Requested"].Value;
        return Redirect(PlatformConnectionListPresentation.YemeksepetiPageUrl);
    }

    private async Task<YemeksepetiConnectionPageViewModel> PageAsync(
        Guid tenantId, Guid connectionId, YemeksepetiSetupView view, CancellationToken ct)
    {
        // The state the list shows for this connection, from the same rule.
        var connection = (await connections.GetListAsync(tenantId, ct)).First(c => c.Id == connectionId);
        var item = PlatformConnectionListRules.DescribeYemeksepeti(connection, view);
        var setup = view.Setup;
        var progress = setup is null ? null : YemeksepetiSetupSteps.ForRestaurant(setup.Status, setup.Problem);

        // WAS-347: once mapped, the restaurant can no longer correct its link or code; another store is a request to the
        // Wasla team.
        StoreChangeCardModel? storeChange = null;
        if (PlatformStoreLockRules.IsYemeksepetiLocked(setup))
        {
            var latest = await storeChanges.GetLatestAsync(tenantId, connectionId, ct);
            storeChange = new StoreChangeCardModel(
                connectionId, latest, latest is null ? null : PlatformBranchCardPresenter.Time(latest.RequestedAtUtc));
        }

        return new YemeksepetiConnectionPageViewModel
        {
            ConnectionId = connectionId,
            State = item.State,
            Problem = setup?.Status == YemeksepetiLinkStatus.Problem ? setup.Problem : null,
            Steps = progress?.Steps ?? [],
            RestaurantReference = setup?.RestaurantReference,
            RequestedAt = setup is null ? null : PlatformBranchCardPresenter.Time(setup.RequestedAtUtc),
            LastOrderAt = view.LastOrderAtUtc is { } last ? PlatformBranchCardPresenter.Time(last) : null,
            MayCorrect = setup?.RestaurantMayCorrect ?? false,
            StoreChange = storeChange
        };
    }
}
