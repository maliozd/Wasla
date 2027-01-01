using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Application.OwnChannel.MenuImport;

namespace Wasla.Web.OwnChannel.MenuImport;

/// <summary>
/// What the review page asks about one option group. It is decided by the group as it was read, so a field that was answered
/// stays on the page; everything else of the group comes from the list and has no field.
/// </summary>
/// <param name="IsEmpty">The source names the group and none of its options: it can only be left out.</param>
/// <param name="AsksOptions">No option is on sale, or there are more than a group takes: the restaurant picks.</param>
public sealed record MenuImportGroupFields(
    bool IsEmpty,
    bool AsksName,
    bool AsksRule,
    bool AsksOptions,
    bool CanBeLeftOut,
    IReadOnlyList<MenuImportOptionFields> Options)
{
    public bool Any => CanBeLeftOut || Options.Any(o => o.Pick);

    public static MenuImportGroupFields Of(MenuImportGroup asRead)
    {
        var issues = MenuImportRules.GroupProblems(asRead, 0).ToList();
        bool Group(params MenuImportProblem[] any) => issues.Any(i => i.Place.Option is null && any.Contains(i.Problem));
        var names = issues.Where(i => i.Place.Option is not null && i.Problem is MenuImportProblem.NameMissing or MenuImportProblem.NameTooLong).Select(i => i.Place.Option).ToHashSet();
        var prices = issues.Where(i => i.Place.Option is not null && i.Problem is MenuImportProblem.PriceMissing or MenuImportProblem.PriceInvalid).Select(i => i.Place.Option).ToHashSet();
        var isEmpty = asRead.Options.Count == 0;
        var tooMany = Group(MenuImportProblem.TooManyOptions);
        var asksOptions = !isEmpty && (tooMany || Group(MenuImportProblem.NoOptions));

        return new MenuImportGroupFields(
            isEmpty,
            AsksName: !isEmpty && Group(MenuImportProblem.NameMissing, MenuImportProblem.NameTooLong),
            // While the restaurant still picks the options, a rule that needs more than one of them may not fit in the end.
            AsksRule: !isEmpty && (Group(MenuImportProblem.ChoicesMissing, MenuImportProblem.ChoicesInvalid)
                || (asksOptions && !(asRead.Min is >= 0 and <= 1 && asRead.Max >= 1 && asRead.Min <= asRead.Max))),
            asksOptions,
            CanBeLeftOut: issues.Count > 0 || asRead.Note == MenuImportNote.NotOnSale,
            asRead.Options.Select((option, o) => new MenuImportOptionFields(
                Pick: option.Note == MenuImportNote.NotOnSale || tooMany || names.Contains(o) || prices.Contains(o),
                Name: names.Contains(o),
                Extra: prices.Contains(o))).ToList());
    }
}

/// <param name="Pick">Whether the restaurant can take the option in or leave it out.</param>
public readonly record struct MenuImportOptionFields(bool Pick, bool Name, bool Extra);

public enum MenuImportQuestionKind
{
    CategoryName = 1,
    ProductName = 2,
    ProductPrice = 3,
    ProductDescription = 4,
    ProductGroups = 5,
    GroupEmpty = 6,
    GroupName = 7,
    GroupOptions = 8,
    GroupRule = 9,
    OptionNames = 10,
    OptionPrices = 11
}

/// <summary>One thing the restaurant must say before the list can be added. It holds the field of its answer.</summary>
/// <param name="Place">The place of the category, the product or the group it asks about.</param>
/// <param name="Products">The products that need the answer.</param>
/// <param name="IsActive">Whether one of these products is to be added, with the group.</param>
/// <param name="IsOpen">Whether it keeps the list from being added now.</param>
public sealed record MenuImportQuestion(MenuImportQuestionKind Kind, int Place, IReadOnlyList<int> Products, bool IsActive, bool IsOpen)
{
    public string Id => $"q{(int)Kind}-{Place}";

    /// <summary>The questions of a list, in the order of the page: categories, products, option groups.</summary>
    public static IReadOnlyList<MenuImportQuestion> Of(MenuImportList asRead, MenuImportList list, MenuImportCheck check, IReadOnlyList<MenuImportGroupFields> fields)
    {
        var questions = new List<MenuImportQuestion>();
        var issues = check.Issues.ToLookup(i => i.Place with { Option = null });
        var inCategory = Enumerable.Range(0, list.Products.Count).ToLookup(p => list.Products[p].Category);
        var inGroup = Enumerable.Range(0, list.Products.Count).SelectMany(p => list.Products[p].Groups.Distinct().Select(g => (Group: g, Product: p))).ToLookup(x => x.Group, x => x.Product);

        for (var c = 0; c < list.Categories.Count; c++)
        {
            if (AsksCategory(asRead.Categories[c]))
                Add(MenuImportQuestionKind.CategoryName, c, inCategory[c].ToList(), true, issues[new MenuImportPlace(Category: c)]);
        }

        for (var p = 0; p < list.Products.Count; p++)
        {
            var here = issues[new MenuImportPlace(Product: p)].ToList();
            IReadOnlyList<int> one = [p];
            void Ask(MenuImportQuestionKind kind, bool always, params MenuImportProblem[] problems)
            {
                var mine = here.Where(i => problems.Contains(i.Problem)).ToList();
                if (always || mine.Count > 0)
                    Add(kind, p, one, true, mine);
            }

            Ask(MenuImportQuestionKind.ProductName, false, MenuImportProblem.NameMissing, MenuImportProblem.NameTooLong);
            Ask(MenuImportQuestionKind.ProductPrice, false, MenuImportProblem.PriceMissing, MenuImportProblem.PriceInvalid);
            Ask(MenuImportQuestionKind.ProductDescription, MenuImportForm.HasDescriptionField(asRead.Products[p]), MenuImportProblem.DescriptionTooLong);
            Ask(MenuImportQuestionKind.ProductGroups, false, MenuImportProblem.TooManyGroups);
        }

        for (var g = 0; g < list.Groups.Count; g++)
        {
            var (field, here, users, group) = (fields[g], issues[new MenuImportPlace(Group: g)].ToList(), inGroup[g].ToList(), list.Groups[g]);
            void Ask(MenuImportQuestionKind kind, bool asks, bool ofOptions, params MenuImportProblem[] problems)
            {
                if (asks)
                    Add(kind, g, users, group.Add, here.Where(i => i.Place.Option is not null == ofOptions && problems.Contains(i.Problem)),
                        // The rules look at the choice only once there are options. It is asked at the same time, not afterwards.
                        isMissing: kind == MenuImportQuestionKind.GroupRule && (group.Min is null || group.Max is null));
            }

            Ask(MenuImportQuestionKind.GroupEmpty, field.IsEmpty, false, MenuImportProblem.NoOptions);
            Ask(MenuImportQuestionKind.GroupName, field.AsksName, false, MenuImportProblem.NameMissing, MenuImportProblem.NameTooLong);
            Ask(MenuImportQuestionKind.GroupOptions, field.AsksOptions, false, MenuImportProblem.NoOptions, MenuImportProblem.TooManyOptions);
            Ask(MenuImportQuestionKind.GroupRule, field.AsksRule, false, MenuImportProblem.ChoicesMissing, MenuImportProblem.ChoicesInvalid);
            Ask(MenuImportQuestionKind.OptionNames, field.Options.Any(o => o.Name), true, MenuImportProblem.NameMissing, MenuImportProblem.NameTooLong);
            Ask(MenuImportQuestionKind.OptionPrices, field.Options.Any(o => o.Extra), true, MenuImportProblem.PriceMissing, MenuImportProblem.PriceInvalid);
        }

        return questions;

        void Add(MenuImportQuestionKind kind, int place, IReadOnlyList<int> products, bool added, IEnumerable<MenuImportIssue> problems, bool isMissing = false)
        {
            var isActive = added && products.Any(p => list.Products[p].Add);
            questions.Add(new MenuImportQuestion(kind, place, products, isActive, isActive && (isMissing || problems.Any(i => i.Blocks))));
        }
    }

    /// <summary>A category's name is asked for when it is missing or too long; any other is a heading.</summary>
    public static bool AsksCategory(MenuImportCategory asRead) =>
        string.IsNullOrWhiteSpace(asRead.Name) || asRead.Name.Trim().Length > OwnChannelLimits.CategoryName;
}
