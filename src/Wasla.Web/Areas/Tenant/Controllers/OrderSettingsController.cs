using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Web.Controllers;
using Wasla.Web.Models.Settings;
using Wasla.Web.Routing;
using Wasla.Web.Security;
using Wasla.Web.Ui;

namespace Wasla.Web.Areas.Tenant.Controllers;

[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.TenantManagerOrOwner)]
[Route("settings/orders")]
public sealed class OrderSettingsController : BaseController
{
    private readonly ICurrentTenantService _currentTenant;
    private readonly ITenantOrderSettingsService _orderSettings;
    private readonly IAuthorizationService _authorization;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public OrderSettingsController(
        ICurrentTenantService currentTenant,
        ITenantOrderSettingsService orderSettings,
        IAuthorizationService authorization,
        IStringLocalizer<SharedResource> localizer)
    {
        _currentTenant = currentTenant;
        _orderSettings = orderSettings;
        _authorization = authorization;
        _localizer = localizer;
    }

    /// <summary>
    /// The page with the saved order-flow settings already in place (one read of the tenant's settings row). Changes go
    /// through the existing endpoints under <c>/orders</c>, which keep their own Manager/Owner policy.
    /// </summary>
    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var settings = await _orderSettings.GetAsync(tenant.Id, ct);
        var canManageReceiptSettings = (await _authorization.AuthorizeAsync(User, TenantPolicies.CanManageTenantSettings)).Succeeded;
        return View(OrderSettingsPageViewModel.From(settings, OrderNumberingText.Pending(settings, _localizer), canManageReceiptSettings));
    }

    [HttpGet("/settings/order")]
    [HttpGet("/settings/order-automation")]
    public IActionResult LegacyRedirect() => RedirectPermanent("/settings/orders");
}
