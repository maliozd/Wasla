using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Dashboard;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Plans;
using Wasla.Application.Abstractions.Setup;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Web.Controllers;
using Wasla.Web.Models.Dashboard;
using Wasla.Web.Routing;
using Wasla.Web.Security;
using Wasla.Web.Ui;

namespace Wasla.Web.Areas.Tenant.Controllers;

[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.CanViewReports)]
[Route("dashboard")]
public sealed class DashboardController : BaseController
{
    private readonly ICurrentTenantService _currentTenant;
    private readonly IDashboardPanelService _panel;
    private readonly ITenantSetupStatusService _setup;
    private readonly IAuthorizationService _authorization;
    private readonly IStringLocalizer<SharedResource> _localizer;
    private readonly ILogger<DashboardController> _logger;

    public DashboardController(
        ICurrentTenantService currentTenant,
        IDashboardPanelService panel,
        ITenantSetupStatusService setup,
        IAuthorizationService authorization,
        IStringLocalizer<SharedResource> localizer,
        ILogger<DashboardController> logger)
    {
        _currentTenant = currentTenant;
        _panel = panel;
        _setup = setup;
        _authorization = authorization;
        _localizer = localizer;
        _logger = logger;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index([FromServices] IOrderRefundReader refunds, [FromServices] NoPlatformReader noPlatform, [FromServices] IPackageGate packages, [FromServices] OwnChannelStoppedReader ownPage, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var panel = await _panel.GetAsync(tenant.Id, ct);
        // Refund requests stand beside the figures (WAS-379); a failed read shows the page without them.
        var waitingRefunds = await refunds.GetWaitingAsync(tenant.Id, ct);
        var refundStates = panel.RecentOrders is { Count: > 0 } recent
            ? await refunds.GetStatesAsync(tenant.Id, recent.Select(o => o.Id).ToList(), ct)
            : null;

        var user = new DashboardUser(
            MayApprove: await MayAsync(TenantPolicies.CanManageOrders),
            MayManageConnections: await MayAsync(TenantPolicies.CanManageTenantSettings),
            MayOpenDevices: await MayAsync(TenantPolicies.CanManagePrintBridgeDevices),
            HasReports: await packages.IncludesAsync(tenant.Id, PackageFeature.Reports, ct));
        var model = new DashboardPresenter(_localizer, user).Build(panel, await NextStartStepAsync(tenant.Id, ct), waitingRefunds, refundStates, await ownPage.ReadAsync(User, tenant.Id, ct));
        // The reader also knows the restaurant's own order page; asked only when the notice would be shown.
        if (model.NoPlatform is not null && await noPlatform.ReadAsync(User, tenant.Id, ct) is null)
            model.NoPlatform = null;
        return View("Index", model);
    }

    [ValidateAntiForgeryToken]
    [Authorize(Policy = TenantPolicies.CanManageTenantSettings)]
    [HttpPost("complete-setup")]
    public async Task<IActionResult> CompleteSetup(CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null)
            return NotFound();

        if (!await _setup.CompleteGuidanceAsync(tenant.Id, ct))
            TempData["Error"] = _localizer["Setup.GuidanceCompleteFailed"].Value;

        return Redirect("/dashboard");
    }

    /// <summary>
    /// The step of the start strip: the platform first, then the printer, and only for a user who may do it. The strip ends
    /// for good, for the whole business, once both are done or when it is closed; what is disconnected or switched off later
    /// does not bring it back. A failed read shows no strip.
    /// </summary>
    private async Task<DashboardStartStep?> NextStartStepAsync(Guid tenantId, CancellationToken ct)
    {
        if (!await MayAsync(TenantPolicies.CanManageTenantSettings))
            return null;

        try
        {
            var status = await _setup.GetAsync(tenantId, ct);
            if (status.IsFinished)
                return null;

            if (status.IsReady)
            {
                await _setup.CompleteGuidanceAsync(tenantId, ct);
                return null;
            }

            if (status.Platform.IsMissing)
                return DashboardStartStep.ConnectPlatform;

            return status.Platform.IsComplete && status.Printer.IsMissing && await MayAsync(TenantPolicies.CanManageDeviceSecurity)
                ? DashboardStartStep.ConnectPrinter
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("The start steps could not be read: {ExceptionType}", ex.GetType().Name);
            return null;
        }
    }

    private async Task<bool> MayAsync(string policy) =>
        (await _authorization.AuthorizeAsync(User, resource: null, policy)).Succeeded;
}
