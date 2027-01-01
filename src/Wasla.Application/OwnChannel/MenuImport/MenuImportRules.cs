namespace Wasla.Application.OwnChannel.MenuImport;

/// <summary>Why an entry of a list cannot be added as it is. Each has a text of its own, <c>OwnChannel.Import.Problem.{name}</c>.</summary>
public enum MenuImportProblem
{
    NameMissing = 1,
    NameTooLong = 2,
    DescriptionTooLong = 3,
    PriceMissing = 4,
    PriceInvalid = 5,
    TooManyGroups = 6,
    NoOptions = 7,
    TooManyOptions = 8,
    ChoicesMissing = 9,
    ChoicesInvalid = 10,

    /// <summary>A question, not a mistake: the menu or an earlier product of the list has this name.</summary>
    SameName = 11,

    TooManyCategories = 12,
    TooManyProducts = 13,
    TooManyStoredOptions = 14,
    NothingSelected = 15
}

/// <summary>Where on the list a problem is. All empty: the list as a whole.</summary>
/// <param name="Category">The place of a category, product or group in its list.</param>
/// <param name="Option">The place of an option in <paramref name="Group"/>.</param>
public readonly record struct MenuImportPlace(int? Category = null, int? Product = null, int? Group = null, int? Option = null);

/// <param name="Blocks">Whether it keeps the list from being added. A problem of something the restaurant left out does not.</param>
public sealed record MenuImportIssue(MenuImportProblem Problem, MenuImportPlace Place, bool Blocks);

/// <summary>
/// The own channel's rules (<see cref="OwnChannelLimits"/>) applied to a list, entry by entry, so that the review screen can
/// name every reason where it belongs. The catalog checks each product once more when it stores it.
/// </summary>
public static class MenuImportRules
{
    /// <summary>Every problem of the entries, also of those the restaurant left out.</summary>
    /// <param name="menuNames">The keys (<see cref="MenuImportNames.Key"/>) of the products already in the menu.</param>
    public static IReadOnlyList<MenuImportIssue> Check(MenuImportList list, IReadOnlySet<string> menuNames)
    {
        var usedCategories = list.Products.Where(p => p.Add).Select(p => p.Category).ToHashSet();
        var usedGroups = list.Products.Where(p => p.Add).SelectMany(p => p.Groups).ToHashSet();
        var issues = new List<MenuImportIssue>();

        for (var c = 0; c < list.Categories.Count; c++)
        {
            if (NameProblem(list.Categories[c].Name, OwnChannelLimits.CategoryName) is { } problem)
                issues.Add(new MenuImportIssue(problem, new MenuImportPlace(Category: c), usedCategories.Contains(c)));
        }

        for (var g = 0; g < list.Groups.Count; g++)
            issues.AddRange(GroupProblems(list.Groups[g], g, usedGroups.Contains(g)));

        var listNames = new HashSet<string>(StringComparer.Ordinal);
        for (var p = 0; p < list.Products.Count; p++)
        {
            var product = list.Products[p];
            void Report(MenuImportProblem problem, bool blocks = true) =>
                issues.Add(new MenuImportIssue(problem, new MenuImportPlace(Product: p), blocks && product.Add));

            if (NameProblem(product.Name, OwnChannelLimits.ProductName) is { } nameProblem)
                Report(nameProblem);
            if (product.Description?.Trim().Length > OwnChannelLimits.ProductDescription)
                Report(MenuImportProblem.DescriptionTooLong);
            if (PriceProblem(product.Price, mayBeZero: false) is { } priceProblem)
                Report(priceProblem);
            if (product.Groups.Count(g => list.Groups[g].Add) > OwnChannelLimits.OptionGroups)
                Report(MenuImportProblem.TooManyGroups);

            var name = MenuImportNames.Key(product.Name);
            if (name.Length == 0)
                continue;
            if (menuNames.Contains(name) || listNames.Contains(name))
                Report(MenuImportProblem.SameName, blocks: product.AskedName != name);
            if (product.Add)
                listNames.Add(name);
        }

        return issues;
    }

    /// <summary>The problems of one group and its options.</summary>
    public static IEnumerable<MenuImportIssue> GroupProblems(MenuImportGroup group, int place, bool isUsed = true)
    {
        var blocks = isUsed && group.Add;
        MenuImportIssue Group(MenuImportProblem problem) => new(problem, new MenuImportPlace(Group: place), blocks);

        if (NameProblem(group.Name, OwnChannelLimits.OptionName) is { } nameProblem)
            yield return Group(nameProblem);

        var chosen = group.Options.Count(o => o.Add);
        if (chosen == 0)
            yield return Group(MenuImportProblem.NoOptions);
        else if (chosen > OwnChannelLimits.OptionsPerGroup)
            yield return Group(MenuImportProblem.TooManyOptions);
        else if (group.Min is null || group.Max is null)
            yield return Group(MenuImportProblem.ChoicesMissing);
        // The customer must be able to fulfil the rule with the options there are.
        else if (group.Min < 0 || group.Max < 1 || group.Min > group.Max || group.Max > chosen)
            yield return Group(MenuImportProblem.ChoicesInvalid);

        for (var o = 0; o < group.Options.Count; o++)
        {
            var option = group.Options[o];
            var at = new MenuImportPlace(Group: place, Option: o);
            if (NameProblem(option.Name, OwnChannelLimits.OptionName) is { } optionProblem)
                yield return new MenuImportIssue(optionProblem, at, blocks && option.Add);
            if (PriceProblem(option.ExtraPrice, mayBeZero: true) is { } extraProblem)
                yield return new MenuImportIssue(extraProblem, at, blocks && option.Add);
        }
    }

    /// <summary>
    /// Whether the review screen shows the group's fields: something must be corrected, or the platform has the group or one
    /// of its options off sale and the restaurant decides. Asked of the list as it was read, so the fields stay after a
    /// correction.
    /// </summary>
    public static bool NeedsDecision(MenuImportGroup asRead) =>
        asRead.Note != MenuImportNote.None
        || asRead.Options.Any(o => o.Note != MenuImportNote.None)
        || GroupProblems(asRead, 0).Any();

    /// <summary>
    /// A maximum above the number of options means the same as that number, because a customer takes each option once. It is
    /// lowered, and the screen says so.
    /// </summary>
    public static MenuImportGroup LowerMaximum(MenuImportGroup group)
    {
        var chosen = group.Options.Count(o => o.Add);
        return chosen > 0 && group.Max > chosen && group.Min <= chosen ? group with { Max = chosen, LoweredFrom = group.Max } : group;
    }

    private static MenuImportProblem? NameProblem(string? name, int maxLength) =>
        string.IsNullOrWhiteSpace(name) ? MenuImportProblem.NameMissing
        : name.Trim().Length > maxLength ? MenuImportProblem.NameTooLong
        : null;

    private static MenuImportProblem? PriceProblem(MenuImportAmount amount, bool mayBeZero) => amount switch
    {
        { IsMissing: true } => MenuImportProblem.PriceMissing,
        { Value: { } value } when (value > 0m || (mayBeZero && value == 0m)) && value <= OwnChannelLimits.MaxPrice && decimal.Round(value, 2) == value => null,
        _ => MenuImportProblem.PriceInvalid
    };
}
