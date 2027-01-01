using System.Globalization;
using Microsoft.Extensions.Localization;
using Wasla.Application.OwnChannel.MenuImport;
using Wasla.Web.Localization;

namespace Wasla.Web.OwnChannel.MenuImport;

/// <summary>The columns of the menu workbook (WAS-426). A column is found by its heading, in any of the panel's languages.</summary>
public enum MenuWorkbookColumn
{
    Category,
    Product,
    Description,
    Price,
    Group,
    Option,
    ExtraPrice,
    Min,
    Max
}

/// <summary>The headings of the workbook's two lists, which the template writes and the reader looks for.</summary>
public sealed class MenuWorkbookLabels(IStringLocalizer<SharedResource> localizer)
{
    public static readonly IReadOnlyList<MenuWorkbookColumn> ProductColumns =
        [MenuWorkbookColumn.Category, MenuWorkbookColumn.Product, MenuWorkbookColumn.Description, MenuWorkbookColumn.Price];

    public static readonly IReadOnlyList<MenuWorkbookColumn> OptionColumns =
    [
        MenuWorkbookColumn.Product, MenuWorkbookColumn.Group, MenuWorkbookColumn.Option, MenuWorkbookColumn.ExtraPrice,
        MenuWorkbookColumn.Min, MenuWorkbookColumn.Max
    ];

    /// <summary>The heading in the panel's language.</summary>
    public string Heading(MenuWorkbookColumn column) => localizer[$"OwnChannel.Import.Column.{column}"].Value;

    /// <summary>
    /// Every language's headings, so a template that was downloaded in one language is read in another. Written without
    /// differences in case and spacing.
    /// </summary>
    public IReadOnlyDictionary<string, MenuWorkbookColumn> AllHeadings()
    {
        var headings = new Dictionary<string, MenuWorkbookColumn>(StringComparer.Ordinal);
        var current = CultureInfo.CurrentUICulture;
        try
        {
            foreach (var culture in SupportedCultures.AllCultureInfos)
            {
                CultureInfo.CurrentUICulture = culture;
                foreach (var column in Enum.GetValues<MenuWorkbookColumn>())
                    headings.TryAdd(MenuImportNames.Key(Heading(column)), column);
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = current;
        }

        return headings;
    }
}
