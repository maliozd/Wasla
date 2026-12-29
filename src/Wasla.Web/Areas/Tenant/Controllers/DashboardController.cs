using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Dashboard;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Setup;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Web.Controllers;
using Wasla.Web.GuidedSetup;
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
    private readonly IDashboardService _dashboard;
    private readonly ITenantSetupStatusService _setup;
    private readonly IAuthorizationService _authorization;
    private readonly IGuidedSetupCoordinator _guidedSetup;
    private readonly IStringLocalizer<SharedResource> _localizer;
    private readonly ILogger<DashboardController> _logger;

    public DashboardController(
        ICurrentTenantService currentTenant,
        IDashboardService dashboard,
        ITenantSetupStatusService setup,
        IAuthorizationService authorization,
        IGuidedSetupCoordinator guidedSetup,
        IStringLocalizer<SharedResource> localizer,
        ILogger<DashboardController> logger)
    {
        _currentTenant = currentTenant;
        _dashboard = dashboard;
        _setup = setup;
        _authorization = authorization;
        _guidedSetup = guidedSetup;
        _localizer = localizer;
        _logger = logger;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index([FromServices] IOrderRefundReader refunds, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var dto = await _dashboard.GetTodayAsync(tenant.Id, ct);
        var vm = new DashboardViewModel
        {
            TodayOrderCount = dto.TodayOrderCount,
            TodayOrderValue = dto.TodayOrderValue,
            ActiveOrderCount = dto.ActiveOrderCount,
            CancelledOrderCount = dto.CancelledOrderCount,
            PlatformSummary = dto.PlatformSummary
                .Select(p => new DashboardViewModel.PlatformSummaryRow { Platform = p.Platform, Count = p.Count, OrderValue = p.OrderValue })
                .ToList(),
            RecentOrders = dto.RecentOrders
                .Select(o => new DashboardViewModel.RecentOrderRow
                {
                    Id = o.Id,
                    Platform = o.Platform,
                    ExternalOrderCode = o.ExternalOrderCode,
                    WaslaOrderNumber = o.WaslaOrderNumber,
                    ShortOrderCode = o.ShortOrderCode,
                    Status = o.Status,
                    CustomerName = o.CustomerName,
                    CustomerDataRemoved = o.CustomerDataRemoved,
                    TotalAmount = o.TotalAmount,
                    OrderedAtUtc = o.OrderedAtUtc,
                    OrderedAtIsFromPlatform = o.OrderedAtIsFromPlatform
                })
                .ToList()
        };

        // Refund requests stand beside the figures (WAS-379); a failed read shows the page without them.
        vm.WaitingRefunds = await refunds.GetWaitingAsync(tenant.Id, ct) ?? [];
        if (await refunds.GetStatesAsync(tenant.Id, vm.RecentOrders.Select(o => o.Id).ToList(), ct) is { } refundStates)
        {
            foreach (var order in vm.RecentOrders)
                order.RefundState = refundStates.TryGetValue(order.Id, out var state) ? state : null;
        }

        var guidedSetup = GuidedSetupDashboard.None;
        var userIdValue = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("UserId");
        if (Guid.TryParse(userIdValue, out var userId))
        {
            // Fails closed inside the coordinator: a read error hides guidance, never the Dashboard.
            guidedSetup = await _guidedSetup.GetDashboardAsync(tenant.Id, userId, User, ct);
        }

        vm.GuidedSetup = guidedSetup.Card;
        // One next step at a time: the guided-setup card, while there is one, is it.
        vm.StartStep = guidedSetup.Card is null ? await NextStartStepAsync(tenant.Id, ct) : null;

        return View("Index", vm);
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
    /// The start card's step: the platform first, then the printer, and only a step this user may do. The card ends for
    /// good, for the whole business, once both are done or when it is closed; what is disconnected or switched off later
    /// does not bring it back. A failed read shows no card.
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
            _logger.LogWarning("The start card could not be read: {ExceptionType}", ex.GetType().Name);
            return null;
        }
    }

    private async Task<bool> MayAsync(string policy) =>
        (await _authorization.AuthorizeAsync(User, resource: null, policy)).Succeeded;
}
