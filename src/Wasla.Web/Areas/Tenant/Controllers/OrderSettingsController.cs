using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.Abstractions.Plans;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Domain.Enums;
using Wasla.Web.Controllers;
using Wasla.Web.Models.Settings;
using Wasla.Web.Plans;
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
    private readonly IPlatformConnectionService _connections;
    private readonly IAuthorizationService _authorization;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public OrderSettingsController(
        ICurrentTenantService currentTenant,
        ITenantOrderSettingsService orderSettings,
        IPlatformConnectionService connections,
        IAuthorizationService authorization,
        IStringLocalizer<SharedResource> localizer)
    {
        _currentTenant = currentTenant;
        _orderSettings = orderSettings;
        _connections = connections;
        _authorization = authorization;
        _localizer = localizer;
    }

    /// <summary>
    /// The page with the saved order-flow settings already in place (one read of the tenant's settings row,
    /// and one of its connections for the setting only Trendyol GO uses). Changes go
    /// through the existing endpoints under <c>/orders</c>, which keep their own Manager/Owner policy. A business whose
    /// package has no automatic approval reads in that row what it is part of, in place of the switch.
    /// </summary>
    [HttpGet("")]
    public async Task<IActionResult> Index([FromServices] IPackageGate packages, [FromServices] PackageOfferReader offers, CancellationToken ct)
    {
        var tenant = _currentTenant.CurrentTenant;
        if (tenant is null) return NotFound();

        var settings = await _orderSettings.GetAsync(tenant.Id, ct);
        var canManageReceiptSettings = (await _authorization.AuthorizeAsync(User, TenantPolicies.CanManageTenantSettings)).Succeeded;
        var hasTrendyolGo = (await _connections.GetListAsync(tenant.Id, ct)).Any(c => c.Platform == FoodPlatform.TrendyolYemek);
        var offer = await packages.IncludesAsync(tenant.Id, PackageFeature.AutomaticApproval, ct) ? null : await offers.ReadAsync(User, ct);
        return View(OrderSettingsPageViewModel.From(settings, OrderNumberingText.Pending(settings, _localizer), canManageReceiptSettings, hasTrendyolGo, offer));
    }

    [HttpGet("/settings/order")]
    [HttpGet("/settings/order-automation")]
    public IActionResult LegacyRedirect() => RedirectPermanent("/settings/orders");
}
