using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.OwnChannel;
using Wasla.Web.Controllers;
using Wasla.Web.Models.OwnChannel;
using Wasla.Web.OwnChannel;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// The menu of the restaurant's own order page (WAS-415): its categories and products. Owner and Manager, and only while the
/// business has the right. It is Wasla's own catalog; no platform menu is read or written here. Filling it from Trendyol Go or
/// an Excel file is <see cref="OwnChannelMenuImportController"/>'s.
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.TenantManagerOrOwner)]
[OwnChannelRequired]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("own-channel/menu")]
public sealed class OwnChannelMenuController(
    ICurrentTenantService currentTenant,
    ICatalogService catalog,
    IMenuImportService imports,
    IStringLocalizer<SharedResource> localizer,
    IProductPhotoService photos) : BaseController
{
    /// <summary>
    /// The most fields a product may have: each option sends four and each group five. ASP.NET Core's own limit, 1024, would
    /// refuse a product that <see cref="OwnChannelLimits"/> allows.
    /// </summary>
    private const int ProductFormFields = OwnChannelLimits.OptionGroups * (5 + 4 * OwnChannelLimits.OptionsPerGroup) + 20;

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct) =>
        await MenuAsync(null, ct);

    [ValidateAntiForgeryToken]
    [HttpPost("categories")]
    public async Task<IActionResult> AddCategory([FromForm] string? name, CancellationToken ct) =>
        await CategoryNameAsync(null, name, await catalog.AddCategoryAsync(TenantId, name, ct), "OwnChannel.Menu.CategoryAdded", ct);

    [ValidateAntiForgeryToken]
    [HttpPost("categories/{id:guid}/rename")]
    public async Task<IActionResult> RenameCategory(Guid id, [FromForm] string? name, CancellationToken ct) =>
        await CategoryNameAsync(id, name, await catalog.RenameCategoryAsync(TenantId, id, name, ct), "OwnChannel.Menu.CategoryRenamed", ct);

    [ValidateAntiForgeryToken]
    [HttpPost("categories/{id:guid}/remove")]
    public async Task<IActionResult> RemoveCategory(Guid id, CancellationToken ct)
    {
        var result = await catalog.RemoveCategoryAsync(TenantId, id, ct);
        return BackToMenu(result, result.Succeeded ? null : CategoryAnchor(id), "OwnChannel.Menu.CategoryRemoved");
    }

    [ValidateAntiForgeryToken]
    [HttpPost("categories/{id:guid}/move")]
    public async Task<IActionResult> MoveCategory(Guid id, [FromForm] bool? up, CancellationToken ct) =>
        up is { } direction
            ? BackToMenu(await catalog.MoveCategoryAsync(TenantId, id, direction, ct), CategoryAnchor(id), pressed: direction ? "up" : "down")
            : BadRequest();

    [ValidateAntiForgeryToken]
    [HttpPost("products/{id:guid}/move")]
    public async Task<IActionResult> MoveProduct(Guid id, [FromForm] bool? up, CancellationToken ct) =>
        up is { } direction
            ? BackToMenu(await catalog.MoveProductAsync(TenantId, id, direction, ct), ProductAnchor(id), pressed: direction ? "up" : "down")
            : BadRequest();

    [ValidateAntiForgeryToken]
    [HttpPost("products/{id:guid}/sold-out")]
    public async Task<IActionResult> SetSoldOut(Guid id, [FromForm] bool? soldOut, CancellationToken ct) =>
        soldOut is { } value
            ? BackToMenu(await catalog.SetSoldOutAsync(TenantId, id, value, ct), ProductAnchor(id), pressed: "sold-out")
            : BadRequest();

    [ValidateAntiForgeryToken]
    [HttpPost("products/{id:guid}/remove")]
    public async Task<IActionResult> RemoveProduct(Guid id, CancellationToken ct) =>
        BackToMenu(await catalog.RemoveProductAsync(TenantId, id, ct), null, "OwnChannel.Menu.ProductRemoved");

    /// <param name="category">The category the new product starts in.</param>
    [HttpGet("products/new")]
    public async Task<IActionResult> NewProduct([FromQuery] Guid? category, CancellationToken ct)
    {
        var categories = await catalog.ListAsync(TenantId, ct);
        if (categories.Count == 0)
        {
            TempData["Error"] = localizer["OwnChannel.Menu.CategoryFirst"].Value;
            return RedirectToAction(nameof(Index));
        }

        var chosen = categories.FirstOrDefault(c => c.Id == category) ?? categories[0];
        return await FormAsync(null, new CatalogProductForm { CategoryId = chosen.Id }, categories, ct);
    }

    [HttpGet("products/{id:guid}")]
    public async Task<IActionResult> EditProduct(Guid id, CancellationToken ct) =>
        await catalog.GetProductAsync(TenantId, id, ct) is { } product
            ? await FormAsync(id, CatalogProductForm.From(product), await catalog.ListAsync(TenantId, ct), ct)
            : NotFound();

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

    /// <summary>
    /// One product as the order page shows it, in a page of its own with that page's stylesheet: the product form holds it in a
    /// frame and writes into it what is typed (product-preview.js).
    /// </summary>
    [HttpGet("products/preview")]
    public IActionResult ProductPreview([FromQuery] bool soldOut) => View("ProductPreview", soldOut);

    [ValidateAntiForgeryToken]
    [RequestFormLimits(ValueCountLimit = ProductFormFields)]
    [HttpPost("products/new")]
    public Task<IActionResult> AddProduct([FromForm] CatalogProductForm form, CancellationToken ct) => SaveProductAsync(null, form, ct);

    [ValidateAntiForgeryToken]
    [RequestFormLimits(ValueCountLimit = ProductFormFields)]
    [HttpPost("products/{id:guid}")]
    public Task<IActionResult> SaveProduct(Guid id, [FromForm] CatalogProductForm form, CancellationToken ct) => SaveProductAsync(id, form, ct);

    private Guid TenantId => currentTenant.CurrentTenant!.Id;

    private static string CategoryAnchor(Guid id) => $"category-{id}";
    private static string ProductAnchor(Guid id) => $"product-{id}";

    private async Task<IActionResult> SaveProductAsync(Guid? id, CatalogProductForm form, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var input = Read(id, form, errors);
        var photo = form.Photo.HasPhoto ? form.Photo.ToInput() : null;
        // Before the product is saved: a new one must not be stored without the photo that came with it.
        if (photo is not null && await photos.CheckAsync(TenantId, id, photo, ct) is { } photoProblem)
        {
            errors[nameof(form.Photo)] = localizer.Text(photoProblem);
            form.Photo = new ProductPhotoForm();
        }

        var problem = (CatalogProblem?)null;
        if (errors.Count == 0)
        {
            var result = await catalog.SaveProductAsync(TenantId, input, ct);
            if (result.Succeeded)
            {
                var stored = result.Id!.Value;
                var lost = photo is not null ? await photos.SaveAsync(TenantId, stored, photo, ct)
                    : form.Photo.Remove ? await photos.RemoveAsync(TenantId, stored, ct)
                    : null;
                if (lost is { } reason)
                {
                    // The product itself is stored, for example when another photo took the last room since the check. Its own form
                    // comes next: a new product's form, sent again, would store it twice.
                    TempData["Error"] = localizer.Text(reason);
                    return reason == ProductPhotoProblem.ProductGone
                        ? RedirectToAction(nameof(Index))
                        : RedirectToAction(nameof(EditProduct), new { id = stored });
                }

                return BackToMenu(result, ProductAnchor(stored), "OwnChannel.Menu.ProductSaved");
            }

            problem = result.Problem;
            // "Not found" is the chosen category, or the product itself when it was removed since the form was opened.
            if (problem == CatalogProblem.NotFound && id is { } edited && await catalog.GetProductAsync(TenantId, edited, ct) is null)
                return BackToMenu(result, null);
            if (problem is { } refused && refused != CatalogProblem.ChangedMeanwhile)
                CatalogProblemPlace.Add(errors, form, refused, localizer.Text(refused));
        }

        return await FormAsync(id, form, await catalog.ListAsync(TenantId, ct), ct, errors, problem == CatalogProblem.ChangedMeanwhile);
    }

    /// <summary>The typed product. An amount that cannot be read is an error at its field, never a price of zero.</summary>
    private CatalogProductInput Read(Guid? id, CatalogProductForm form, Dictionary<string, string> errors)
    {
        if (!OwnChannelAmount.TryParse(form.Price, out var price))
            errors[nameof(form.Price)] = localizer.Text(CatalogProblem.PriceInvalid);

        var groups = form.Groups.Select((group, g) => new CatalogOptionGroupInput(
            group.Id,
            group.Name,
            group.Min ?? -1,
            group.Max ?? -1,
            group.Options.Select((option, o) =>
            {
                if (!OwnChannelAmount.TryParseOrZero(option.ExtraPrice, out var extra))
                    errors[OwnChannelProductViewModel.OptionKey(g, o)] = localizer.Text(CatalogProblem.OptionInvalid);
                return new CatalogOptionInput(option.Id, option.Name, extra);
            }).ToList())).ToList();

        return new CatalogProductInput(id, form.Version, form.CategoryId ?? Guid.Empty, form.Name, form.Description, price, form.IsHidden, groups);
    }

    private async Task<ViewResult> FormAsync(
        Guid? id,
        CatalogProductForm form,
        IReadOnlyList<CatalogCategoryView> categories,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? errors = null,
        bool changedMeanwhile = false) =>
        View("Product", new OwnChannelProductViewModel(
            id, form, categories, errors ?? new Dictionary<string, string>(), changedMeanwhile,
            id is { } product ? await photos.GetAsync(TenantId, product, ct) : null));

    /// <summary>A refused name comes back in its field; anything else is said above the menu.</summary>
    private async Task<IActionResult> CategoryNameAsync(Guid? id, string? name, CatalogResult result, string doneKey, CancellationToken ct)
    {
        if (result.Problem is not { } problem || problem == CatalogProblem.NotFound)
            return BackToMenu(result, result.Id is { } saved ? CategoryAnchor(saved) : null, doneKey);

        var refused = new RefusedCategoryName(id, name, localizer.Text(problem));
        return await MenuAsync(refused, ct);
    }

    private async Task<ViewResult> MenuAsync(RefusedCategoryName? refused, CancellationToken ct) =>
        View(nameof(Index), new OwnChannelMenuViewModel(await catalog.ListAsync(TenantId, ct), refused)
        {
            Photos = await photos.ListVersionsAsync(TenantId, ct),
            CanCopyFromTrendyolGo = await imports.CanCopyFromTrendyolGoAsync(TenantId, ct)
        });

    /// <summary>The menu again, at the entry that was changed.</summary>
    /// <param name="pressed">The button of that entry which gets the focus again (data-menu-key in the view).</param>
    private RedirectResult BackToMenu(CatalogResult result, string? anchor, string? doneKey = null, string? pressed = null)
    {
        if (pressed is not null)
            TempData["MenuFocus"] = $"{anchor}-{pressed}";
        if (result.Problem is { } problem)
            TempData["Error"] = localizer.Text(problem);
        else if (doneKey is not null)
            TempData["Success"] = localizer[doneKey].Value;

        var menu = Url.Action(nameof(Index))!;
        return Redirect(anchor is null ? menu : $"{menu}#{anchor}");
    }
}
