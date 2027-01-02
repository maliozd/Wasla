using System.Globalization;
using Microsoft.Extensions.Primitives;
using Wasla.Application.OwnChannel;
using Wasla.Application.OwnChannel.MenuImport;

namespace Wasla.Web.OwnChannel.MenuImport;

/// <summary>
/// The fields of the review page (WAS-425, WAS-426). Their names are short, because a large menu sends thousands of them. What
/// the page does not offer as a field comes from the list as it was read.
/// </summary>
public static class MenuImportForm
{
    public const string Token = "list";
    public const string AppliedPercent = "applied";
    public const string Percent = "percent";
    public const string PercentDirection = "direction";
    public const string Raise = "up";
    public const string Lower = "down";
    public const string Action = "action";
    public const string Approve = "approve";
    public const string ChangePrices = "percent";
    public const string LeaveOutProblems = "without-problems";
    public const string LookAgain = "check";

    /// <summary>A product or a category the restaurant writes into the list. A product's category follows after a hyphen.</summary>
    public const string NewProduct = "product";
    public const string NewCategory = "category";
    public const string NewCategoryName = "n.category";

    /// <summary>The page brings back what the tab kept over a reload or a change of language (menu-import-kept.js).</summary>
    public const string Restore = "restore";

    /// <summary>
    /// The most fields a page sends: up to five of a product and four for a new one in its category, five of a group, three of an
    /// option, and the rest.
    /// </summary>
    public const int MaxFields = MenuImportLimits.Products * 10 + MenuImportLimits.Options * 8 + 100;

    public static string Category(int category) => $"c{category}";
    public static string Product(int product, string field) => $"p{product}.{field}";
    public static string New(int category, string field) => $"n{category}.{field}";
    public static string Group(int group, string field) => $"g{group}.{field}";
    public static string Option(int group, int option, string field) => $"g{group}.{option}.{field}";

    /// <summary>
    /// The list with what the restaurant typed and chose, or null when fields are missing: a part of the page must never
    /// look like a product that was left out.
    /// </summary>
    public static MenuImportList? Read(MenuImportList asRead, IFormCollection form, decimal appliedPercent)
    {
        var complete = true;
        string Typed(string name)
        {
            if (form.TryGetValue(name, out var value) && !StringValues.IsNullOrEmpty(value))
                return value.ToString();
            complete &= form.ContainsKey(name);
            return string.Empty;
        }

        bool Chosen(string name) => form.ContainsKey(name);
        int? Count(string name) => OwnChannelAmount.TryParse(Typed(name), out var number) && decimal.Truncate(number) == number ? (int)number : null;

        // A name that was read can be changed. Without one, or with one that is too long, it stays as it was read.
        MenuImportCategory Renamed(MenuImportCategory category, string typed) =>
            CatalogRules.CategoryProblem(typed) is null ? new MenuImportCategory(typed.Trim()) : category;

        var categories = asRead.Categories.Select((category, c) => MenuImportQuestion.AsksCategory(category)
            ? new MenuImportCategory(Typed(Category(c)).Trim())
            : Renamed(category, form[Category(c)].ToString())).ToList();
        var products = asRead.Products.Select((product, p) => product with
        {
            Add = Chosen(Product(p, "add")),
            Name = Typed(Product(p, "name")).Trim(),
            Price = Amount(Typed(Product(p, "price"))),
            Description = HasDescriptionField(product) || form.ContainsKey(Product(p, "description")) ? Typed(Product(p, "description")) : product.Description,
            AskedName = form[Product(p, "asked")].ToString() is { Length: > 0 } asked ? asked : null
        }).ToList();
        var groups = asRead.Groups.Select((group, g) =>
        {
            var fields = MenuImportGroupFields.Of(group);
            var typed = group with
            {
                Add = fields.CanBeLeftOut ? Chosen(Group(g, "add")) : group.Add,
                Name = fields.AsksName ? Typed(Group(g, "name")).Trim() : group.Name,
                Options = group.Options.Select((option, o) => option with
                {
                    Add = fields.Options[o].Pick ? Chosen(Option(g, o, "add")) : option.Add,
                    Name = fields.Options[o].Name ? Typed(Option(g, o, "name")).Trim() : option.Name,
                    ExtraPrice = fields.Options[o].Extra ? Amount(Typed(Option(g, o, "extra"))) : WithPercent(option.ExtraPrice, option.ExtraPrice, appliedPercent)
                }).ToList()
            };
            return fields.AsksRule
                ? WithRule(typed, form[Group(g, "rule")].ToString(), Count(Group(g, "min")), Count(Group(g, "max")))
                // An option that was taken in or left out changes how many there are to choose from.
                : MenuImportRules.LowerMaximum(typed with { Max = group.LoweredFrom ?? group.Max, LoweredFrom = null });
        }).ToList();

        return complete ? asRead with { Categories = categories, Products = products, Groups = groups } : null;

        static MenuImportGroup WithRule(MenuImportGroup group, string answer, int? min, int? max) => answer switch
        {
            "one" => group with { Rule = MenuImportRule.One, Min = 1, Max = 1 },
            "optional" => group with { Rule = MenuImportRule.Optional, Min = 0, Max = Math.Max(1, group.Options.Count(o => o.Add)) },
            "other" => group with { Rule = MenuImportRule.Other, Min = min, Max = max },
            _ => group with { Min = null, Max = null }
        };
    }

    /// <summary>
    /// Every price worked out again from the one that was read, so the same change twice is one change and 0 brings the first
    /// prices back. A price that was not read stays as it was typed.
    /// </summary>
    public static MenuImportList WithPercent(MenuImportList typed, MenuImportList asRead, decimal percent) => typed with
    {
        Products = typed.Products.Select((product, p) => product with { Price = WithPercent(product.Price, asRead.Products[p].Price, percent) }).ToList(),
        Groups = typed.Groups.Select((group, g) => group with
        {
            Options = group.Options.Select((option, o) => option with { ExtraPrice = WithPercent(option.ExtraPrice, asRead.Groups[g].Options[o].ExtraPrice, percent) }).ToList()
        }).ToList()
    };

    /// <summary>The pressed button, and the category of <see cref="NewProduct"/>.</summary>
    public static (string Action, int? Place) ReadAction(IFormCollection form)
    {
        var action = form[Action].ToString();
        return action.StartsWith(NewProduct + "-", StringComparison.Ordinal)
               && int.TryParse(action.AsSpan(NewProduct.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var place)
            ? (NewProduct, place)
            : (action, null);
    }

    /// <summary>A description that was read and is too long must be answered; any other can be changed.</summary>
    public static bool HasDescriptionField(MenuImportProduct asRead) =>
        asRead.Description?.Trim().Length > OwnChannelLimits.ProductDescription;

    /// <summary>The change typed with its direction, from -99 to 99 percent.</summary>
    public static bool TryReadPercent(IFormCollection form, out decimal percent)
    {
        percent = 0m;
        if (!OwnChannelAmount.TryParse(form[Percent].ToString(), out var typed) || typed > MenuImportPercent.Max)
            return false;
        percent = ReadsLower(form) ? -typed : typed;
        return true;
    }

    /// <summary>Whether the typed change lowers the prices, also while it is not applied yet.</summary>
    public static bool ReadsLower(IFormCollection form) => form[PercentDirection] == Lower;

    public static string FormatPercent(decimal percent) => percent.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>The change the page's prices hold now, from its hidden field. Anything else there means none.</summary>
    public static decimal ReadAppliedPercent(IFormCollection form) =>
        decimal.TryParse(form[AppliedPercent].ToString(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var percent)
        && Math.Abs(percent) <= MenuImportPercent.Max ? percent : 0m;

    private static MenuImportAmount WithPercent(MenuImportAmount typed, MenuImportAmount asRead, decimal percent) =>
        asRead.Value is { } read ? new MenuImportAmount(MenuImportPercent.Apply(read, percent)) : typed;

    private static MenuImportAmount Amount(string text) =>
        new(OwnChannelAmount.TryParse(text, out var amount) ? amount : null, text);
}
