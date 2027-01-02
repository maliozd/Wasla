using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.OwnChannel.MenuImport;
using Wasla.Web.Controllers;
using Wasla.Web.Models.OwnChannel;
using Wasla.Web.OwnChannel;
using Wasla.Web.OwnChannel.MenuImport;
using Wasla.Web.Routing;
using Wasla.Web.Security;

namespace Wasla.Web.Areas.Tenant.Controllers;

/// <summary>
/// Fills the menu of the own order page from Trendyol Go (WAS-425) or from an Excel file (WAS-426). Both lead to one review
/// page, and nothing is stored before the restaurant approves there. Owner and Manager, and only while the business has the
/// right. The list travels with the page (<see cref="MenuImportToken"/>); the rules are <see cref="IMenuImportService"/>'s.
/// </summary>
[Area(AreaNames.Tenant)]
[Authorize(AuthenticationSchemes = AuthSchemes.Tenant, Policy = TenantPolicies.TenantManagerOrOwner)]
[OwnChannelRequired]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("own-channel/menu/import")]
public sealed class OwnChannelMenuImportController(
    ICurrentTenantService currentTenant,
    IMenuImportService imports,
    IDataProtectionProvider dataProtection,
    TimeProvider time,
    IStringLocalizer<SharedResource> localizer) : BaseController
{
    /// <summary>Room for the file and the form around it. A file above <see cref="MenuWorkbookFile.MaxBytes"/> gets a sentence, not an error page.</summary>
    private const int MaxUpload = MenuWorkbookFile.MaxBytes + 2 * 1024 * 1024;

    /// <summary>Set for the menu page when the list under review was added or is gone: the tab forgets what it kept of it.</summary>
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
                return await FirstReviewAsync(copy.List!, ct) ?? BackToMenu(error: localizer["OwnChannel.Import.Copy.TooLarge"].Value);
            case MenuCopyAnswer.ReadFailed:
                return BackToMenu(error: localizer[$"PlatformMenu.ReadFailed.{copy.Failure}"].Value);
            default:
                return BackToMenu(error: localizer[$"OwnChannel.Import.Copy.{copy.Answer}"].Value);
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

        var action = form[MenuImportForm.Action].ToString();
        var percent = MenuImportForm.ReadAppliedPercent(form);
        if (MenuImportForm.Read(asRead, form, percent) is not { } list)
            return action == MenuImportForm.Restore ? Lost() : BadRequest();

        switch (action)
        {
            case MenuImportForm.Approve:
                return await ApproveAsync(asRead, list, token, percent, ct);

            case MenuImportForm.ChangePrices:
                var typed = form[MenuImportForm.Percent].ToString();
                return MenuImportForm.TryReadPercent(form, out var change)
                    ? await ReviewAsync(asRead, MenuImportForm.WithPercent(list, asRead, change), token, change, ct)
                    : await ReviewAsync(asRead, list, token, percent, ct, percentText: typed, percentLowers: MenuImportForm.ReadsLower(form), percentError: localizer["OwnChannel.Import.Percent.Invalid", MenuImportPercent.Max].Value);

            case MenuImportForm.LeaveOutProblems:
                var wrong = MenuImportReview.ProductsWithProblems(list, await imports.CheckAsync(TenantId, list, ct));
                var without = list with { Products = list.Products.Select((product, p) => wrong.Contains(p) ? product with { Add = false } : product).ToList() };
                return await ReviewAsync(asRead, without, token, percent, ct);

            case MenuImportForm.LookAgain or MenuImportForm.Restore:
                return await ReviewAsync(asRead, list, token, percent, ct, percentText: form[MenuImportForm.Percent].ToString(), percentLowers: MenuImportForm.ReadsLower(form));

            default:
                return BadRequest();
        }
    }

    private Guid TenantId => currentTenant.CurrentTenant!.Id;

    private async Task<IActionResult> ApproveAsync(MenuImportList asRead, MenuImportList list, string token, decimal percent, CancellationToken ct)
    {
        var result = await imports.AddAsync(TenantId, list, ct);
        switch (result.Answer)
        {
            case MenuImportAnswer.Added:
                TempData[Over] = true;
                var leftOut = list.Products.Count - result.Products;
                return BackToMenu(success: leftOut == 0
                    ? localizer["OwnChannel.Import.Added", result.Products].Value
                    : localizer["OwnChannel.Import.AddedWithoutSome", result.Products, leftOut].Value);
            case MenuImportAnswer.AlreadyAdded:
                TempData[Over] = true;
                return BackToMenu(success: localizer["OwnChannel.Import.AlreadyAdded"].Value);
            case MenuImportAnswer.Busy:
                return await ReviewAsync(asRead, list, token, percent, ct, localizer["OwnChannel.Import.Busy"].Value);
            default:
                return await ReviewAsync(asRead, list, token, percent, ct, RefusedText(list, result.Check!));
        }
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
        _tokens.Seal(TenantId, CurrentUserId, list) is { } token ? await ReviewAsync(list, list, token, 0m, ct) : null;

    private async Task<IActionResult> ReviewAsync(
        MenuImportList asRead,
        MenuImportList list,
        string token,
        decimal percent,
        CancellationToken ct,
        string? refused = null,
        string? percentText = null,
        bool? percentLowers = null,
        string? percentError = null)
    {
        var asked = MenuImportReview.AskAboutNames(list, await imports.CheckAsync(TenantId, list, ct));
        var check = await imports.CheckAsync(TenantId, asked, ct);
        return View("Review", new MenuImportReviewViewModel(asRead, asked, check, token, percent, percentText, percentLowers, percentError, refused));
    }

    private RedirectToActionResult Lost()
    {
        TempData[Over] = true;
        return BackToMenu(error: localizer["OwnChannel.Import.Lost"].Value);
    }

    private RedirectToActionResult BackToMenu(string? success = null, string? error = null)
    {
        if (success is not null)
            TempData["Success"] = success;
        if (error is not null)
            TempData["Error"] = error;
        return RedirectToAction("Index", "OwnChannelMenu");
    }
}
