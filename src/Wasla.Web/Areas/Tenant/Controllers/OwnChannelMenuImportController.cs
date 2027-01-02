using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.OwnChannel;
using Wasla.Application.OwnChannel.MenuImport;
using Wasla.Web.Models.OwnChannel;
using Wasla.Web.OwnChannel;
using Wasla.Web.OwnChannel.MenuImport;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// Fills the menu of the own order page from Trendyol Go (WAS-425) or from an Excel file (WAS-426). Both lead to one list
/// under review in the setup page's menu step, and nothing is stored before the restaurant approves there. Owner and Manager,
/// and only while the business has the right. The list travels with the page (<see cref="MenuImportToken"/>); the rules are <see cref="IMenuImportService"/>'s.
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.TenantManagerOrOwner)]
[OwnChannelRequired]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("own-channel/menu/import")]
public sealed class OwnChannelMenuImportController(
    OwnChannelSetupPage page,
    ICurrentTenantService currentTenant,
    IMenuImportService imports,
    IDataProtectionProvider dataProtection,
    TimeProvider time,
    IStringLocalizer<SharedResource> localizer) : OwnChannelSetupController(page)
{
    /// <summary>Room for the file and the form around it. A file above <see cref="MenuWorkbookFile.MaxBytes"/> gets a sentence, not an error page.</summary>
    private const int MaxUpload = MenuWorkbookFile.MaxBytes + 2 * 1024 * 1024;

    /// <summary>Set for the next page when the list under review was added or is gone: the tab forgets what it kept of it.</summary>
    public const string Over = "MenuImportOver";

    private readonly MenuWorkbookLabels _labels = new(localizer);
    private readonly MenuImportToken _tokens = new(dataProtection);

    /// <summary>The restaurant's Trendyol Go menu on the review page. It takes no connection from the request.</summary>
    [HttpGet("trendyol-go")]
    public async Task<IActionResult> TrendyolGo(CancellationToken ct)
    {
        var copy = await imports.CopyFromTrendyolGoAsync(TenantId, ct);
        switch (copy.Answer)
        {
            case MenuCopyAnswer.NotAvailable:
                return NotFound();
            case MenuCopyAnswer.Read:
                return await FirstReviewAsync(copy.List!, ct) ?? BackToMenu(localizer["OwnChannel.Import.Copy.TooLarge"].Value);
            case MenuCopyAnswer.ReadFailed:
                return BackToMenu(localizer[$"PlatformMenu.ReadFailed.{copy.Failure}"].Value);
            default:
                return BackToMenu(localizer[$"OwnChannel.Import.Copy.{copy.Answer}"].Value);
        }
    }

    [HttpGet("excel")]
    public IActionResult Excel() => View(new MenuImportExcelViewModel());

    [HttpGet("excel/template")]
    public IActionResult Template() =>
        File(new MenuWorkbookTemplate(_labels, localizer).Write(), MenuWorkbookTemplate.ContentType, $"{localizer["OwnChannel.Import.TemplateFile"].Value}.xlsx");

    [ValidateAntiForgeryToken]
    [RequestSizeLimit(MaxUpload)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxUpload)]
    [HttpPost("excel")]
    public async Task<IActionResult> ReadExcel(IFormFile? file, CancellationToken ct)
    {
        var result = new MenuWorkbookResult(null, MenuWorkbookProblem.Missing);
        if (file is not null)
        {
            await using var content = file.OpenReadStream();
            result = new MenuWorkbookReader(_labels).Read(content, time.GetUtcNow().UtcDateTime);
        }

        if (result.List is { } list)
            return await FirstReviewAsync(list, ct) ?? Refused(MenuWorkbookProblem.TooLarge);
        return Refused(result.Problem!.Value);

        ViewResult Refused(MenuWorkbookProblem problem) => View(nameof(Excel), new MenuImportExcelViewModel(problem switch
        {
            MenuWorkbookProblem.TooLarge => localizer[$"OwnChannel.Import.File.{problem}", MenuWorkbookFile.MaxBytes / (1024 * 1024)].Value,
            MenuWorkbookProblem.TooManyRows => localizer[$"OwnChannel.Import.File.{problem}", MenuImportLimits.Products, MenuImportLimits.Options].Value,
            _ => localizer[$"OwnChannel.Import.File.{problem}"].Value
        }));
    }

    /// <summary>
    /// A reload of the review page, a change of its language, Back and Forward: a small page whose script posts what the tab
    /// kept. Without anything kept, and without scripts, it comes back as <paramref name="lost"/>.
    /// </summary>
    [HttpGet("review")]
    public IActionResult RestoreReview(bool lost) => lost ? Lost() : View("Restore");

    [ValidateAntiForgeryToken]
    [RequestFormLimits(ValueCountLimit = MenuImportForm.MaxFields)]
    [HttpPost("review")]
    public async Task<IActionResult> Review(CancellationToken ct)
    {
        var form = await Request.ReadFormAsync(ct);
        var token = form[MenuImportForm.Token].ToString();
        if (_tokens.Open(TenantId, CurrentUserId, token) is not { } asRead)
            return Lost();

        var (action, place) = MenuImportForm.ReadAction(form);
        var percent = MenuImportForm.ReadAppliedPercent(form);
        if (MenuImportForm.Read(asRead, form, percent) is not { } list)
            return action == MenuImportForm.Restore ? Lost() : BadRequest();

        // What is typed as a new product or category and not added yet stays on the page, whatever was pressed.
        var review = new Reviewed(asRead, list, token, percent) { Typed = MenuImportAdditions.Read(asRead, form) };
        switch (action)
        {
            case MenuImportForm.Approve:
                // Written and then forgotten would be lost, so it is added as if its own button had been pressed.
                foreach (var category in review.Typed.Categories.ToList())
                {
                    review = AddProduct(review, category);
                    if (review.Typed.Errors.Count > 0)
                        return await ReviewAsync(review, ct);
                }

                return await ApproveAsync(review, ct);

            case MenuImportForm.ChangePrices:
                return MenuImportForm.TryReadPercent(form, out var change)
                    ? await ReviewAsync(review with { List = MenuImportForm.WithPercent(list, asRead, change), Percent = change }, ct)
                    : await ReviewAsync(review with
                    {
                        PercentText = form[MenuImportForm.Percent].ToString(),
                        PercentLowers = MenuImportForm.ReadsLower(form),
                        PercentError = localizer["OwnChannel.Import.Percent.Invalid", MenuImportPercent.Max].Value
                    }, ct);

            case MenuImportForm.LeaveOutProblems:
                var wrong = MenuImportReview.ProductsWithProblems(list, await imports.CheckAsync(TenantId, list, ct));
                var without = list with { Products = list.Products.Select((product, p) => wrong.Contains(p) ? product with { Add = false } : product).ToList() };
                return await ReviewAsync(review with { List = without }, ct);

            case MenuImportForm.NewProduct when place is { } category && category < list.Categories.Count:
                return await ReviewAsync(AddProduct(review, category), ct);

            case MenuImportForm.NewCategory:
                return await ReviewAsync(AddCategory(review), ct);

            case MenuImportForm.LookAgain or MenuImportForm.Restore:
                return await ReviewAsync(review with { PercentText = form[MenuImportForm.Percent].ToString(), PercentLowers = MenuImportForm.ReadsLower(form) }, ct);

            default:
                return BadRequest();
        }
    }

    private Guid TenantId => currentTenant.CurrentTenant!.Id;

    /// <summary>The list under review with everything its page carries.</summary>
    private sealed record Reviewed(MenuImportList AsRead, MenuImportList List, string Token, decimal Percent = 0m)
    {
        public MenuImportAdditions Typed { get; init; } = MenuImportAdditions.None;
        public string? PercentText { get; init; }
        public bool? PercentLowers { get; init; }
        public string? PercentError { get; init; }
        public string? Refused { get; init; }
    }

    /// <summary>
    /// A product the restaurant writes into the list. It becomes part of the list as it was read, so it is sealed with it and
    /// added with the others. Its price was not read anywhere, so a percentage leaves it as it was typed.
    /// </summary>
    private Reviewed AddProduct(Reviewed review, int category)
    {
        var typed = review.Typed.ProductOf(category);
        var price = new MenuImportAmount(OwnChannelAmount.TryParse(typed.Price, out var amount) ? amount : null, typed.Price);
        var problem = CatalogRules.ProductProblem(new CatalogProductInput(null, 0, Guid.Empty, typed.Name, typed.Description, price.Value, []));
        if (problem is null && review.AsRead.Products.Count >= MenuImportLimits.Products)
            problem = CatalogProblem.TooMany;
        if (problem is { } refused)
            return Refuse(refused);

        var product = new MenuImportProduct(category, typed.Name!.Trim(), typed.Description?.Trim(), price, IsSoldOut: false, []);
        var asRead = review.AsRead with { Products = [.. review.AsRead.Products, product with { Price = new MenuImportAmount(null) }] };
        return _tokens.Seal(TenantId, CurrentUserId, asRead) is { } token
            ? review with
            {
                AsRead = asRead, Token = token, List = review.List with { Products = [.. review.List.Products, product] },
                Typed = review.Typed.WithoutProduct(category) with { Added = asRead.Products.Count - 1 }
            }
            : Refuse(CatalogProblem.TooMany);

        Reviewed Refuse(CatalogProblem why) => review with { Typed = review.Typed.WithError(MenuImportForm.New(category, Field(why)), localizer.Text(why)) };
        static string Field(CatalogProblem why) => why switch
        {
            CatalogProblem.PriceInvalid => "price",
            CatalogProblem.DescriptionTooLong => "description",
            _ => "name"
        };
    }

    /// <summary>A category the restaurant writes into the list. It is stored only with a product in it.</summary>
    private Reviewed AddCategory(Reviewed review)
    {
        var name = review.Typed.CategoryName;
        var taken = review.List.Categories.FirstOrDefault(c => MenuImportNames.Key(c.Name) == MenuImportNames.Key(name));
        var error = CatalogRules.CategoryProblem(name) is { } problem ? localizer.Text(problem)
            : taken is not null ? localizer["OwnChannel.Catalog.Problem.NameTaken", taken.Name].Value
            : review.List.Categories.Count >= MenuImportLimits.Products ? localizer.Text(CatalogProblem.TooMany)
            : null;
        if (error is not null)
            return review with { Typed = review.Typed.WithError(MenuImportForm.NewCategoryName, error) };

        var category = new MenuImportCategory(name!.Trim());
        var asRead = review.AsRead with { Categories = [.. review.AsRead.Categories, category] };
        return _tokens.Seal(TenantId, CurrentUserId, asRead) is { } token
            ? review with
            {
                AsRead = asRead, Token = token, List = review.List with { Categories = [.. review.List.Categories, category] },
                Typed = review.Typed with { CategoryName = null, OpenCategory = asRead.Categories.Count - 1 }
            }
            : review with { Typed = review.Typed.WithError(MenuImportForm.NewCategoryName, localizer.Text(CatalogProblem.TooMany)) };
    }

    private async Task<IActionResult> ApproveAsync(Reviewed review, CancellationToken ct)
    {
        var (list, result) = (review.List, await imports.AddAsync(TenantId, review.List, ct));
        switch (result.Answer)
        {
            case MenuImportAnswer.Added:
                TempData[Over] = true;
                var leftOut = list.Products.Count - result.Products;
                return Done(leftOut == 0
                    ? localizer["OwnChannel.Import.Added", result.Products].Value
                    : localizer["OwnChannel.Import.AddedWithoutSome", result.Products, leftOut].Value);
            case MenuImportAnswer.AlreadyAdded:
                TempData[Over] = true;
                return Done(localizer["OwnChannel.Import.AlreadyAdded"].Value);
            case MenuImportAnswer.Busy:
                return await ReviewAsync(review with { Refused = localizer["OwnChannel.Import.Busy"].Value }, ct);
            default:
                return await ReviewAsync(review with { Refused = RefusedText(list, result.Check!) }, ct);
        }
    }

    /// <summary>The menu step is done: the page goes on to the next step that misses something.</summary>
    private RedirectToActionResult Done(string text)
    {
        TempData["Success"] = text;
        return ToStep(null);
    }

    /// <summary>Everything that kept the list out, in one place above it. The questions are under it.</summary>
    private string RefusedText(MenuImportList list, MenuImportCheck check)
    {
        var sentences = new List<string> { localizer["OwnChannel.Import.NothingAdded"].Value };
        var selected = list.Products.Count(p => p.Add);
        sentences.AddRange(check.Issues.Where(i => i.Blocks && i.Place == default).Select(i => localizer.Text(i.Problem, check, selected)));
        if (MenuImportReview.ProductsWithProblems(list, check).Count > 0)
            sentences.Add(localizer["OwnChannel.Import.Ask.First"].Value);
        if (check.Issues.Count(i => i.Blocks && i.Problem == MenuImportProblem.SameName) is var taken and > 0)
            sentences.Add(localizer["OwnChannel.Import.NamesTaken", taken].Value);
        return string.Join(' ', sentences);
    }

    /// <summary>The review of a list that was just read, or null when it holds too much text for the page.</summary>
    private async Task<IActionResult?> FirstReviewAsync(MenuImportList list, CancellationToken ct) =>
        _tokens.Seal(TenantId, CurrentUserId, list) is { } token ? await ReviewAsync(new Reviewed(list, list, token), ct) : null;

    private async Task<IActionResult> ReviewAsync(Reviewed review, CancellationToken ct)
    {
        var asked = MenuImportReview.AskAboutNames(review.List, await imports.CheckAsync(TenantId, review.List, ct));
        var check = await imports.CheckAsync(TenantId, asked, ct);
        return await SetupAsync(new OwnChannelSetupRequest(OwnChannelSetupStep.Menu)
        {
            Review = new MenuImportReviewViewModel(
                review.AsRead, asked, check, review.Token, review.Percent, review.PercentText, review.PercentLowers, review.PercentError, review.Refused) { Typed = review.Typed }
        }, ct);
    }

    private RedirectToActionResult Lost()
    {
        TempData[Over] = true;
        return BackToMenu(localizer["OwnChannel.Import.Lost"].Value);
    }

    private RedirectToActionResult BackToMenu(string error)
    {
        TempData["Error"] = error;
        return ToStep(OwnChannelSetupStep.Menu);
    }
}
