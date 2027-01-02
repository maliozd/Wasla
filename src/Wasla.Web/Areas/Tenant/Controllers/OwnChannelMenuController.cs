using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.OwnChannel;
using Wasla.Application.OwnChannel.MenuImport;
using Wasla.Web.Models.OwnChannel;
using Wasla.Web.OwnChannel;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// What the menu step of the setup page changes (WAS-415): the categories and products of the restaurant's own order page. Owner
/// and Manager, and only while the business has the right. It is Wasla's own catalog; no platform menu is read or written here.
/// Filling it from Trendyol Go or an Excel file is <see cref="OwnChannelMenuImportController"/>'s.
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.TenantManagerOrOwner)]
[OwnChannelRequired]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("own-channel/menu")]
public sealed class OwnChannelMenuController(
    OwnChannelSetupPage page,
    ICurrentTenantService currentTenant,
    ICatalogService catalog,
    IStringLocalizer<SharedResource> localizer,
    IProductPhotoService photos) : OwnChannelSetupController(page)
{
    /// <summary>A new category's first product is asked for next.</summary>
    [ValidateAntiForgeryToken]
    [HttpPost("categories")]
    public async Task<IActionResult> AddCategory([FromForm] string? name, [FromForm] bool look, CancellationToken ct)
    {
        if (look)
            return await CategoryAsync(null, name, null, ct);
        var result = await catalog.AddCategoryAsync(TenantId, name, ct);
        return result.Problem is { } problem
            ? await CategoryAsync(null, name, await TextAsync(problem, null, name, ct), ct)
            : ToStep(OwnChannelSetupStep.Menu, new { add = result.Id });
    }

    [ValidateAntiForgeryToken]
    [HttpPost("categories/{id:guid}/rename")]
    public async Task<IActionResult> RenameCategory(Guid id, [FromForm] string? name, [FromForm] bool look, CancellationToken ct)
    {
        if (look)
            return await CategoryAsync(id, name, null, ct);
        var result = await catalog.RenameCategoryAsync(TenantId, id, name, ct);
        return result.Problem is { } problem && problem != CatalogProblem.NotFound
            ? await CategoryAsync(id, name, await TextAsync(problem, id, name, ct), ct)
            : ToMenu(result, id);
    }

    [ValidateAntiForgeryToken]
    [HttpPost("categories/{id:guid}/remove")]
    public async Task<IActionResult> RemoveCategory(Guid id, CancellationToken ct) => ToMenu(await catalog.RemoveCategoryAsync(TenantId, id, ct), null);

    /// <summary>The category's name stays open, so that it can be moved on.</summary>
    [ValidateAntiForgeryToken]
    [HttpPost("categories/{id:guid}/move")]
    public async Task<IActionResult> MoveCategory(Guid id, [FromForm] bool? up, CancellationToken ct) =>
        up is not { } direction ? BadRequest()
        : await catalog.MoveCategoryAsync(TenantId, id, direction, ct) is { Succeeded: false } refused ? ToMenu(refused, id)
        : ToStep(OwnChannelSetupStep.Menu, new { category = id });

    [ValidateAntiForgeryToken]
    [HttpPost("products/{id:guid}/move")]
    public async Task<IActionResult> MoveProduct(Guid id, [FromForm] bool? up, CancellationToken ct) =>
        up is not { } direction ? BadRequest()
        : await catalog.MoveProductAsync(TenantId, id, direction, ct) is { Succeeded: false } refused ? ToMenu(refused, id)
        : ToStep(OwnChannelSetupStep.Menu, new { product = id });

    [ValidateAntiForgeryToken]
    [HttpPost("products/{id:guid}/sold-out")]
    public async Task<IActionResult> SetSoldOut(Guid id, [FromForm] bool? soldOut, CancellationToken ct) =>
        soldOut is { } value ? ToMenu(await catalog.SetSoldOutAsync(TenantId, id, value, ct), id) : BadRequest();

    [ValidateAntiForgeryToken]
    [HttpPost("products/{id:guid}/hidden")]
    public async Task<IActionResult> SetHidden(Guid id, [FromForm] bool? hidden, CancellationToken ct) =>
        hidden is { } value ? ToMenu(await catalog.SetHiddenAsync(TenantId, id, value, ct), id) : BadRequest();

    [ValidateAntiForgeryToken]
    [HttpPost("products/{id:guid}/remove")]
    public async Task<IActionResult> RemoveProduct(Guid id, CancellationToken ct) =>
        ToMenu(await catalog.RemoveProductAsync(TenantId, id, ct), null, "OwnChannel.Menu.ProductRemoved");

    /// <summary>
    /// The product's stored photo for the panel (WAS-427). The order page's own address answers only while that page is published.
    /// </summary>
    /// <param name="v">The version the page asks for; the browser keeps only the current one.</param>
    [HttpGet("products/{id:guid}/photo")]
    public async Task<IActionResult> ProductPhoto(Guid id, [FromQuery] ProductPhotoPicture? picture, [FromQuery] string? v, CancellationToken ct)
    {
        var photo = await photos.ReadAsync(TenantId, id, picture ?? ProductPhotoPicture.Small, ct);
        return VersionedImageResponse.For(this, photo?.Content, photo?.ContentType, photo?.Version, v);
    }

    [ValidateAntiForgeryToken]
    [RequestFormLimits(ValueCountLimit = CatalogProductReader.MaxFields)]
    [HttpPost("products/new")]
    public Task<IActionResult> AddProduct([FromForm] CatalogProductForm form, [FromForm] bool look, CancellationToken ct) => SaveProductAsync(null, form, look, ct);

    [ValidateAntiForgeryToken]
    [RequestFormLimits(ValueCountLimit = CatalogProductReader.MaxFields)]
    [HttpPost("products/{id:guid}")]
    public Task<IActionResult> SaveProduct(Guid id, [FromForm] CatalogProductForm form, [FromForm] bool look, CancellationToken ct) => SaveProductAsync(id, form, look, ct);

    private Guid TenantId => currentTenant.CurrentTenant!.Id;

    private async Task<IActionResult> SaveProductAsync(Guid? id, CatalogProductForm form, bool look, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var problem = (CatalogProblem?)null;
        if (!look)
        {
            var input = CatalogProductReader.Read(id, form, errors, localizer);
            var photo = form.Photo.HasPhoto ? form.Photo.ToInput() : null;
            // Before the product is saved: a new one must not be stored without the photo that came with it.
            if (photo is not null && await photos.CheckAsync(TenantId, id, photo, ct) is { } photoProblem)
            {
                errors[nameof(form.Photo)] = localizer.Text(photoProblem);
                form.Photo = new ProductPhotoForm();
            }

            if (errors.Count == 0)
            {
                var result = await catalog.SaveProductAsync(TenantId, input, ct);
                if (result.Succeeded)
                    return await AfterProductAsync(result, form, photo, ct);

                problem = result.Problem;
                // "Not found" is the chosen category, or the product itself when it was removed since the form was opened.
                if (problem == CatalogProblem.NotFound && id is { } edited && await catalog.GetProductAsync(TenantId, edited, ct) is null)
                    return ToMenu(result, null);
                if (problem is { } refused && refused != CatalogProblem.ChangedMeanwhile)
                    CatalogProblemPlace.Add(errors, form, refused, localizer.Text(refused));
            }
        }

        return await SetupAsync(new OwnChannelSetupRequest(OwnChannelSetupStep.Menu)
        {
            ProductId = id, ProductForm = form, ProductErrors = errors, ProductChangedMeanwhile = problem == CatalogProblem.ChangedMeanwhile
        }, ct);
    }

    /// <summary>The product is stored; its photo follows.</summary>
    private async Task<IActionResult> AfterProductAsync(CatalogResult result, CatalogProductForm form, ProductPhotoInput? photo, CancellationToken ct)
    {
        var stored = result.Id!.Value;
        var lost = photo is not null ? await photos.SaveAsync(TenantId, stored, photo, ct)
            : form.Photo.Remove ? await photos.RemoveAsync(TenantId, stored, ct)
            : null;
        if (lost is not { } reason)
            return ToMenu(result, stored);

        // For example when another photo took the last room since the check. The product's own form comes next: a new
        // product's form, sent again, would store it twice.
        TempData["Error"] = localizer.Text(reason);
        return ToStep(OwnChannelSetupStep.Menu, reason == ProductPhotoProblem.ProductGone ? null : new { product = stored });
    }

    private async Task<string> TextAsync(CatalogProblem problem, Guid? id, string? name, CancellationToken ct)
    {
        if (problem != CatalogProblem.NameTaken)
            return localizer.Text(problem);
        var key = MenuImportNames.Key(name);
        var other = (await catalog.ListAsync(TenantId, ct)).FirstOrDefault(c => c.Id != id && MenuImportNames.Key(c.Name) == key);
        return localizer["OwnChannel.Catalog.Problem.NameTaken", other?.Name ?? name!.Trim()].Value;
    }

    private Task<IActionResult> CategoryAsync(Guid? id, string? name, string? error, CancellationToken ct) =>
        SetupAsync(new OwnChannelSetupRequest(OwnChannelSetupStep.Menu) { Category = new CategoryFormModel(id, name ?? string.Empty, error) }, ct);

    /// <summary>The list again. What was changed is in it, so only a refusal and a removal are said.</summary>
    /// <param name="saved">The entry the page shows.</param>
    private RedirectToActionResult ToMenu(CatalogResult result, Guid? saved, string? doneKey = null)
    {
        if (result.Problem is { } problem)
            TempData["Error"] = localizer.Text(problem);
        else if (doneKey is not null)
            TempData["Success"] = localizer[doneKey].Value;
        return ToStep(OwnChannelSetupStep.Menu, new { saved });
    }
}
