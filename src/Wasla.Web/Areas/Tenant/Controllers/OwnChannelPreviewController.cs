using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.Orders;
using Wasla.Application.OwnChannel;
using Wasla.Application.OwnChannel.MenuImport;
using Wasla.Domain.Enums;
using Wasla.Web.Controllers;
using Wasla.Web.Models.OwnChannel;
using Wasla.Web.OwnChannel;
using Wasla.Web.OwnChannel.MenuImport;
using Wasla.Web.Routing;
using Wasla.Web.Security;
using Wasla.Web.Ui;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// The restaurant's own look at its order page beside the setup (WAS-410): the real page's view with its logo, menu, photos and
/// hours, and with the open form laid over them (<see cref="OwnChannelPreviewPage"/>). Owner and Manager of a business with the
/// right; for everybody else the page stays what <see cref="StorefrontController"/> answers. Nothing sent here is stored.
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.TenantManagerOrOwner)]
[OwnChannelRequired]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("own-channel/preview")]
public sealed class OwnChannelPreviewController(
    ICurrentTenantService currentTenant,
    OwnChannelPreviewPage preview,
    IOwnChannelSettingsService settings,
    IOwnChannelPublishingService publishing,
    IRestaurantLogoService logos,
    IDataProtectionProvider dataProtection,
    TimeProvider time,
    IStringLocalizer<SharedResource> localizer) : BaseController
{
    /// <summary>The field that names the open form (<see cref="OwnChannelSetupViewModel.Draft"/>).</summary>
    public const string Draft = "for";

    private const string Folder = "~/Areas/Tenant/Views/Storefront/";
    private const int SampleNumber = 1;

    /// <summary>The page as it is stored. A page the restaurant stopped is shown closed, as its customers see it.</summary>
    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        return await publishing.GetStoppedAsync(Tenant.Id, ct) is { } stopped
            ? View($"{Folder}Closed.cshtml", new StorefrontClosedModel(await HeaderAsync(null, ct), stopped.ContactPhone, IsPreview: true))
            : await PageAsync(await preview.StoredAsync(Tenant.Id, ct), ct);
    }

    /// <summary>The page with what is typed in the open form. The form is sent as it would be saved.</summary>
    /// <param name="product">The edited product.</param>
    /// <param name="category">The edited category.</param>
    /// <param name="photo">Whether the form holds a new photo, has taken the stored one out, or neither.</param>
    [ValidateAntiForgeryToken]
    [RequestFormLimits(ValueCountLimit = MenuImportForm.MaxFields)]
    [HttpPost("")]
    public async Task<IActionResult> Typed([FromForm(Name = Draft)] string? draft, [FromForm] Guid? product, [FromForm] Guid? category, [FromForm] bool? photo, CancellationToken ct)
    {
        switch (draft)
        {
            case null or "":
                return await Index(ct);
            case OwnChannelPreviewDraft.Product:
                var form = new CatalogProductForm();
                await TryUpdateModelAsync(form);
                return await PageAsync(await preview.WithProductAsync(Tenant.Id, product, form, photo, ct), ct);
            case OwnChannelPreviewDraft.Category:
                return await PageAsync(await preview.WithCategoryAsync(Tenant.Id, category, (await Request.ReadFormAsync(ct))["name"], ct), ct);
            case OwnChannelPreviewDraft.Import:
                return ReadList(await Request.ReadFormAsync(ct)) is { } list ? await PageAsync(await preview.WithListAsync(Tenant.Id, list, ct), ct) : BadRequest();
        }

        if (!Enum.TryParse<OwnChannelSetupStep>(draft, out var step) || !Enum.IsDefined(step))
            return BadRequest();
        if (step == OwnChannelSetupStep.Menu)
            return await PageAsync(await preview.StoredAsync(Tenant.Id, ct), ct);

        // A time that is not complete yet is a typing state, not an error: what cannot be read keeps its stored value.
        var typed = new OwnChannelSettingsForm();
        await TryUpdateModelAsync(typed);
        return await PageAsync(await preview.WithSettingsAsync(Tenant.Id, step, typed, ct), ct);
    }

    /// <summary>
    /// What a customer sees after sending the order. The page's script sends what it shows, and it comes back as the status page
    /// writes it, to the person who sent it and to nobody else.
    /// </summary>
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(64 * 1024)]
    [HttpPost("order")]
    public async Task<IActionResult> Order([FromBody] StorefrontPreviewOrder? order, CancellationToken ct)
    {
        if (order is null || order.Lines.Count > OwnChannelLimits.OrderLines)
            return BadRequest();

        var asked = new StorefrontOrderInput { Mode = order.Mode, Payment = order.Payment, Brand = order.Brand, CashGiven = order.CashGiven }.ToRequest();
        var stored = (await settings.GetAsync(Tenant.Id, ct)).Settings;
        var delivers = asked.Mode == OrderFulfillmentMode.RestaurantCourier;
        var fee = delivers ? order.DeliveryFee : 0m;
        var total = order.Lines.Sum(l => l.Total) + fee;
        var payment = asked.Payment ?? PaymentMethod.Cash;
        var now = time.GetUtcNow().UtcDateTime;
        return PartialView($"{Folder}_PreviewStatus.cshtml", new StorefrontOrderStatus(
            SampleNumber, now, OrderStatus.New, asked.Mode, payment, payment == PaymentMethod.MealCard ? asked.MealCard : null,
            CashHandover.For(payment, PaymentStatus.Pending, asked.CashGiven, total), now + OrderAcceptDeadline.TimeToAccept(FoodPlatform.OwnChannel),
            CancellationOrigin: null, CancellationReasonCode: null, fee, total, stored.ContactPhone, delivers ? null : stored.PickupAddress,
            order.Lines.Select(l => new StorefrontOrderStatusLine(l.Name ?? string.Empty, l.Quantity, l.Total, l.Options)).ToList(), Photos: []));
    }

    private ResolvedTenantDto Tenant => currentTenant.CurrentTenant!;

    private async Task<StorefrontHeaderModel> HeaderAsync(string? hours, CancellationToken ct) =>
        new(Tenant.Name, Url.RestaurantLogo((await logos.GetCurrentAsync(Tenant.Id, ct))?.Version), hours);

    private async Task<ViewResult> PageAsync((StorefrontView Page, StorefrontPreview Preview) shown, CancellationToken ct) =>
        // Before the hours are set "closed today" would be wrong, so nothing is said.
        View($"{Folder}Index.cshtml", new StorefrontPageModel(
            await HeaderAsync(shown.Page.Settings.OpeningHours.IsEmpty ? null : localizer.TodayText(shown.Page.Today), ct), shown.Page, shown.Preview));

    /// <summary>The list under review as it is typed (<see cref="OwnChannelMenuImportController"/>), or null when it is not one.</summary>
    private MenuImportList? ReadList(IFormCollection form) =>
        new MenuImportToken(dataProtection).Open(Tenant.Id, CurrentUserId, form[MenuImportForm.Token].ToString()) is { } asRead
            ? MenuImportForm.Read(asRead, form, MenuImportForm.ReadAppliedPercent(form))
            : null;
}
