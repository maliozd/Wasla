using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Web.Models.OwnChannel;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// The restaurant's own order page under its address (WAS-416, WAS-418, WAS-419): the menu, placing an order and following it.
/// Customers have no account, so everything here is anonymous. The restaurant comes from tenant resolution, and
/// <see cref="IOwnChannelStorefront"/> decides what is shown and taken.
/// </summary>
/// <remarks>
/// The key of an order's status page is in the address after <c>#</c> and in a request header, never in a path or a query:
/// it must not reach logs or other sites.
/// </remarks>
[Area(AreaNames.Tenant)]
[AllowAnonymous]
[EnableRateLimiting(RateLimitPolicies.StorefrontRead)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("order")]
public sealed class StorefrontController(
    ICurrentTenantService currentTenant,
    IOwnChannelStorefront storefront,
    IOwnChannelGate gate,
    IRestaurantLogoService logos,
    IStringLocalizer<SharedResource> localizer) : Controller
{
    public const string StatusKeyHeader = "X-Order-Key";
    private const int MaxOrderBytes = 64 * 1024;

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        if (currentTenant.CurrentTenant is not { } tenant)
            return NotFound();

        if (await storefront.ReadAsync(tenant.Id, ct) is not { } page)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return View("Closed", new StorefrontHeaderModel(tenant.Name, null));
        }

        return View(new StorefrontPageModel(new StorefrontHeaderModel(tenant.Name, await LogoUrlAsync(tenant.Id, ct)), page));
    }

    [HttpGet("logo")]
    public async Task<IActionResult> Logo([FromQuery(Name = "v")] string? version, CancellationToken ct)
    {
        if (currentTenant.CurrentTenant is not { } tenant || !await gate.IsOpenAsync(tenant.Id, ct))
            return NotFound();

        return RestaurantLogoResponse.For(this, await logos.GetAsync(tenant.Id, ct), version);
    }

    [HttpPost("submit")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.StorefrontOrder)]
    [RequestSizeLimit(MaxOrderBytes)]
    public async Task<IActionResult> Submit([FromBody] StorefrontOrderInput? input, CancellationToken ct)
    {
        if (currentTenant.CurrentTenant is not { } tenant)
            return NotFound();
        if (input is null)
            return BadRequest(new StorefrontRefusal(nameof(StorefrontOrderOutcome.Invalid), Text("OwnChannel.Store.Error.Invalid")));

        var result = await storefront.PlaceOrderAsync(tenant.Id, input.ToRequest(), ct);
        if (result.Outcome == StorefrontOrderOutcome.Placed)
            return Json(new { statusUrl = Url.Action(nameof(Status)) + "#" + result.StatusKey, statusKey = result.StatusKey });

        // 409 for every definite refusal: nothing was stored, and the customer may change the order and send it again.
        return Conflict(new StorefrontRefusal(
            result.Outcome.ToString(),
            Text($"OwnChannel.Store.Error.{result.Outcome}"),
            result.InvalidFields?.ToDictionary(f => f.ToString(), f => Text($"OwnChannel.Store.Error.Field.{f}"))));
    }

    /// <summary>The page is the same for every order; its script reads the order with the key.</summary>
    [HttpGet("status")]
    public IActionResult Status() =>
        currentTenant.CurrentTenant is { } tenant ? View(new StorefrontHeaderModel(tenant.Name, null)) : NotFound();

    [HttpGet("status/data")]
    public async Task<IActionResult> StatusData([FromHeader(Name = StatusKeyHeader)] string? key, CancellationToken ct) =>
        currentTenant.CurrentTenant is { } tenant && await storefront.ReadOrderAsync(tenant.Id, key, ct) is { } order
            ? PartialView("_OrderStatus", order)
            : NotFound();

    private async Task<string?> LogoUrlAsync(Guid tenantId, CancellationToken ct) =>
        await logos.GetCurrentAsync(tenantId, ct) is { } logo ? Url.Action(nameof(Logo), new { v = logo.Version }) : null;

    private string Text(string key) => localizer[key].Value;
}
