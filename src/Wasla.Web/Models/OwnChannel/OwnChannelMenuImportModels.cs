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

/// <summary>The list under review: what was read, before anything of it is stored.</summary>
/// <param name="AsRead">The list as it was read. It decides which fields there are.</param>
/// <param name="List">The list with what was typed since.</param>
/// <param name="Token">The list as it was read, sealed (<see cref="MenuImportToken"/>).</param>
/// <param name="Percent">The change the prices on the page hold.</param>
/// <param name="PercentText">What is typed as a change and not applied; <paramref name="PercentLowers"/> is its direction.</param>
/// <param name="Refused">Set after a press that stored nothing, with its sentence.</param>
public sealed record MenuImportReviewViewModel(
    MenuImportList AsRead,
    MenuImportList List,
    MenuImportCheck Check,
    string Token,
    decimal Percent = 0m,
    string? PercentText = null,
    bool? PercentLowers = null,
    string? PercentError = null,
    string? Refused = null)
{
    /// <summary>New products and a new category that are typed and not in the list yet.</summary>
    public MenuImportAdditions Typed { get; init; } = MenuImportAdditions.None;

    private readonly ILookup<MenuImportPlace, MenuImportProblem> _problems = Check.Issues.ToLookup(i => i.Place, i => i.Problem);

    public IEnumerable<MenuImportProblem> ProblemsAt(MenuImportPlace place) => _problems[place];

    /// <summary>What the page can ask about each group.</summary>
    public IReadOnlyList<MenuImportGroupFields> Fields { get; } = AsRead.Groups.Select(MenuImportGroupFields.Of).ToList();

    private IReadOnlyList<MenuImportQuestion>? _questions;

    public IReadOnlyList<MenuImportQuestion> Questions => _questions ??= MenuImportQuestion.Of(AsRead, List, Check, Fields);

    public int Open => Questions.Count(q => q.IsOpen);

    private IReadOnlySet<(MenuImportQuestionKind, int)>? _asked;

    /// <summary>Whether a question above the list holds this field. The product's row then only mirrors it.</summary>
    public bool Asks(MenuImportQuestionKind kind, int place) =>
        (_asked ??= Questions.Select(q => (q.Kind, q.Place)).ToHashSet()).Contains((kind, place));

    public int Selected => List.Products.Count(p => p.Add);

    /// <summary>
    /// The names of the option groups and options that products of the list would have, and that are left out because the
    /// platform has them off sale. A group whose options are asked about is not among them: its question says it.
    /// </summary>
    public IReadOnlyList<string> OffSaleLeftOut()
    {
        var used = List.Products.Where(p => p.Add).SelectMany(p => p.Groups).ToHashSet();
        return Enumerable.Range(0, List.Groups.Count)
            .Where(g => used.Contains(g) && !Fields[g].AsksOptions)
            .SelectMany(g => (AsRead.Groups[g].Note == MenuImportNote.NotOnSale, List.Groups[g].Add) switch
            {
                (true, false) => [List.Groups[g].Name],
                (_, true) => List.Groups[g].Options.Where(o => o.Note == MenuImportNote.NotOnSale && !o.Add).Select(o => o.Name),
                _ => []
            })
            .Where(name => name.Length > 0)
            .Distinct()
            .ToList();
    }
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

/// <summary>One question above the list.</summary>
public sealed record MenuImportQuestionRow(MenuImportReviewViewModel Page, MenuImportQuestion Question);

/// <summary>The sentences of the review page.</summary>
public static class MenuImportTexts
{
    public static string Text(this IStringLocalizer localizer, MenuImportProblem problem, MenuImportCheck check, int selected) => problem switch
    {
        MenuImportProblem.TooManyCategories => localizer[Key(problem), OwnChannelLimits.Categories, check.MenuCategories].Value,
        MenuImportProblem.TooManyProducts => localizer[Key(problem), OwnChannelLimits.Products, check.MenuProducts, selected].Value,
        MenuImportProblem.TooManyStoredOptions => localizer[Key(problem), MenuImportLimits.StoredOptions].Value,
        _ => localizer[Key(problem)].Value
    };

    /// <summary>How the customer chooses from a group, in words; null while that is not settled.</summary>
    public static string? RuleText(this IStringLocalizer localizer, MenuImportGroup group) => (group.Min, group.Max) switch
    {
        (1, 1) => localizer["OwnChannel.Import.Choice.One"].Value,
        (0, { } max) when max >= group.Options.Count(o => o.Add) => localizer["OwnChannel.Import.Choice.Optional"].Value,
        (0, { } max) => localizer["OwnChannel.Import.Choice.OptionalUpTo", max].Value,
        ({ } min, { } max) when min == max => localizer["OwnChannel.Import.Choice.Exactly", min].Value,
        ({ } min, { } max) => localizer["OwnChannel.Import.Choice.Range", min, max].Value,
        _ => null
    };

    private static string Key(MenuImportProblem problem) => $"OwnChannel.Import.Problem.{problem}";
}
