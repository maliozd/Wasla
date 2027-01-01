using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Application.OwnChannel.MenuImport;
using Wasla.Web.OwnChannel;
using Wasla.Web.OwnChannel.MenuImport;
using Wasla.Web.Ui;

namespace Wasla.Web.Models.OwnChannel;

/// <summary>/own-channel/menu/import/excel: the template and the upload.</summary>
/// <param name="Error">Why the file was not read.</param>
public sealed record MenuImportExcelViewModel(string? Error = null);

/// <summary>The review page: a list that was read, before anything of it is stored.</summary>
/// <param name="AsRead">The list as it was read. It decides which fields there are.</param>
/// <param name="List">The list with what was typed since.</param>
/// <param name="Token">The list as it was read, sealed (<see cref="MenuImportToken"/>).</param>
/// <param name="Percent">The change the prices on the page hold.</param>
/// <param name="Refused">Set after a press that stored nothing, with its sentence.</param>
public sealed record MenuImportReviewViewModel(
    MenuImportList AsRead,
    MenuImportList List,
    MenuImportCheck Check,
    string Token,
    decimal Percent = 0m,
    string? PercentText = null,
    string? PercentError = null,
    string? Refused = null)
{
    private readonly ILookup<MenuImportPlace, MenuImportProblem> _problems = Check.Issues.ToLookup(i => i.Place, i => i.Problem);

    public IEnumerable<MenuImportProblem> ProblemsAt(MenuImportPlace place) => _problems[place];

    public bool HasProblem(int group) =>
        Check.Issues.Any(i => i.Place.Group == group);

    /// <summary>The groups whose fields are on the page.</summary>
    public IReadOnlyList<int> GroupsToDecide { get; } =
        Enumerable.Range(0, AsRead.Groups.Count)
            .Where(g => MenuImportRules.NeedsDecision(AsRead.Groups[g]))
            .ToList();

    public int Selected => List.Products.Count(p => p.Add);

    /// <summary>Products that cannot be added as they are, a wrong group of theirs included. A taken name is a question and does not count.</summary>
    public int ProductsToCorrect { get; } = MenuImportReview.ProductsWithProblems(List, Check).Count;
}

/// <summary>What the review page does with a check.</summary>
public static class MenuImportReview
{
    /// <summary>
    /// A name that is taken is asked about: the product starts unselected, and selecting it is the answer "add it as well".
    /// A name that was asked about and is still selected was answered.
    /// </summary>
    public static MenuImportList AskAboutNames(MenuImportList list, MenuImportCheck check)
    {
        var taken = check.Issues.Where(i => i.Problem == MenuImportProblem.SameName).Select(i => i.Place.Product!.Value).ToHashSet();
        if (taken.Count == 0)
            return list;

        return list with
        {
            Products = list.Products.Select((product, p) =>
            {
                if (!taken.Contains(p))
                    return product;
                var name = MenuImportNames.Key(product.Name);
                return product with { Add = product.Add && product.AskedName == name, AskedName = name };
            }).ToList()
        };
    }

    /// <summary>The places of the selected products that a mistake keeps out of the menu.</summary>
    public static IReadOnlySet<int> ProductsWithProblems(MenuImportList list, MenuImportCheck check)
    {
        var mistakes = check.Issues.Where(i => i.Blocks && i.Problem != MenuImportProblem.SameName).Select(i => i.Place).ToList();
        var categories = mistakes.Where(p => p.Category is not null).Select(p => p.Category!.Value).ToHashSet();
        var products = mistakes.Where(p => p.Product is not null).Select(p => p.Product!.Value).ToHashSet();
        var groups = mistakes.Where(p => p.Group is not null).Select(p => p.Group!.Value).ToHashSet();
        return Enumerable.Range(0, list.Products.Count)
            .Where(p => list.Products[p].Add
                        && (products.Contains(p) || categories.Contains(list.Products[p].Category) || list.Products[p].Groups.Any(groups.Contains)))
            .ToHashSet();
    }
}

/// <summary>One product row of the review page.</summary>
public sealed record MenuImportProductRow(MenuImportReviewViewModel Page, int Place);

/// <summary>One group with its fields.</summary>
public sealed record MenuImportGroupFields(MenuImportReviewViewModel Page, int Place);

/// <summary>The sentences of the review page.</summary>
public static class MenuImportTexts
{
    public static string Text(this IStringLocalizer localizer, MenuImportProblem problem, MenuImportCheck check, int selected) => problem switch
    {
        MenuImportProblem.DescriptionTooLong => localizer[Key(problem), OwnChannelLimits.ProductDescription].Value,
        MenuImportProblem.PriceInvalid => localizer[Key(problem), OrderUiHelper.FormatMoney(OwnChannelLimits.MaxPrice), OwnChannelAmount.Format(129.90m)].Value,
        MenuImportProblem.TooManyGroups => localizer[Key(problem), OwnChannelLimits.OptionGroups].Value,
        MenuImportProblem.TooManyOptions => localizer[Key(problem), OwnChannelLimits.OptionsPerGroup].Value,
        MenuImportProblem.TooManyCategories => localizer[Key(problem), OwnChannelLimits.Categories, check.MenuCategories].Value,
        MenuImportProblem.TooManyProducts => localizer[Key(problem), OwnChannelLimits.Products, check.MenuProducts, selected].Value,
        MenuImportProblem.TooManyStoredOptions => localizer[Key(problem), MenuImportLimits.StoredOptions].Value,
        _ => localizer[Key(problem)].Value
    };

    /// <summary>The sentence with the row of the file in front of it: "Row 14: No price."</summary>
    public static string AtRow(this IStringLocalizer localizer, int? row, string text, bool options = false) =>
        row is null ? text : localizer[options ? "OwnChannel.Import.AtOptionRow" : "OwnChannel.Import.AtRow", row, text].Value;

    /// <summary>A group in one line: "Size (1-1): Small, Large +50.00".</summary>
    public static string Line(this IStringLocalizer localizer, MenuImportGroup group) => localizer[
        "OwnChannel.Import.GroupLine",
        group.Name,
        group.Min ?? 0,
        group.Max ?? 0,
        string.Join(", ", group.Options.Where(o => o.Add).Select(o =>
            o.ExtraPrice.Value is > 0m ? $"{o.Name} +{OrderUiHelper.FormatMoney(o.ExtraPrice.Value.Value)}" : o.Name))].Value;

    private static string Key(MenuImportProblem problem) => $"OwnChannel.Import.Problem.{problem}";
}
