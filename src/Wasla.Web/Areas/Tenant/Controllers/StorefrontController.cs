using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.OwnChannel;
using Wasla.Web.Models.OwnChannel;
using Wasla.Web.Routing;
using Wasla.Web.Security;
using Wasla.Web.Ui;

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
            return View("Closed", await HeaderAsync(tenant, ct));
        }

        return View(new StorefrontPageModel(await HeaderAsync(tenant, ct) with { Hours = HoursText(page.Today) }, page));
    }

    [HttpGet("logo")]
    public async Task<IActionResult> Logo([FromQuery(Name = "v")] string? version, CancellationToken ct)
    {
        if (currentTenant.CurrentTenant is not { } tenant || !await gate.IsOpenAsync(tenant.Id, ct))
            return NotFound();

        var logo = await logos.GetAsync(tenant.Id, ct);
        return VersionedImageResponse.For(this, logo?.Content, logo?.ContentType, logo?.Version, version);
    }

    /// <summary>A product's photo (WAS-427), only while the page is published. Its address is <see cref="StorefrontPhotoUrls"/>.</summary>
    [HttpGet("photos/{product:guid}")]
    [EnableRateLimiting(RateLimitPolicies.StorefrontPhoto)]
    public async Task<IActionResult> Photo(Guid product, [FromQuery] bool large, [FromQuery(Name = "v")] string? version, CancellationToken ct)
    {
        if (currentTenant.CurrentTenant is not { } tenant)
            return NotFound();

        var photo = await storefront.ReadPhotoAsync(tenant.Id, product, large, ct);
        return VersionedImageResponse.For(this, photo?.Content, photo?.ContentType, photo?.Version, version);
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
    public async Task<IActionResult> Status(CancellationToken ct) =>
        currentTenant.CurrentTenant is { } tenant ? View(await HeaderAsync(tenant, ct)) : NotFound();

    [HttpGet("status/data")]
    public async Task<IActionResult> StatusData([FromHeader(Name = StatusKeyHeader)] string? key, CancellationToken ct) =>
        currentTenant.CurrentTenant is { } tenant && await storefront.ReadOrderAsync(tenant.Id, key, ct) is { } order
            ? PartialView("_OrderStatus", order)
            : NotFound();

    /// <summary>The name, with the logo while the restaurant has the right: without it <see cref="Logo"/> answers 404.</summary>
    private async Task<StorefrontHeaderModel> HeaderAsync(ResolvedTenantDto tenant, CancellationToken ct) =>
        new(tenant.Name, await gate.IsOpenAsync(tenant.Id, ct) && await logos.GetCurrentAsync(tenant.Id, ct) is { } logo
            ? Url.Action(nameof(Logo), new { v = logo.Version })
            : null);

    private string HoursText(OwnChannelDayHours? today) => today switch
    {
        null => Text("OwnChannel.Store.Today.Closed"),
        _ when today.Opens == today.Closes => Text("OwnChannel.Store.Today.AllDay"),
        _ => localizer["OwnChannel.Store.Today", $"{today.Opens:t} – {today.Closes:t}"].Value
    };

    private string Text(string key) => localizer[key].Value;
}
