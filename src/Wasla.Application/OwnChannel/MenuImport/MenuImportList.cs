namespace Wasla.Application.OwnChannel.MenuImport;

/// <summary>Where a list of products for the own channel's menu was read from.</summary>
public enum MenuImportSource
{
    TrendyolGo = 1,
    Excel = 2
}

/// <summary>
/// Products read from another place for the own channel's menu (WAS-425, WAS-426). It is a list on the review screen and
/// nothing else: no part of it is stored until the restaurant approves it (<see cref="Wasla.Application.Abstractions.OwnChannel.IMenuImportService.AddAsync"/>).
/// The same records hold what was read and what the restaurant made of it. Products name their category and their option
/// groups by their place in <see cref="Categories"/> and <see cref="Groups"/>, so a group that several products share is
/// corrected once.
/// </summary>
/// <param name="Id">The list's own id. The ids of its products come from it, so a list can be added once only.</param>
/// <param name="ReadAt">When the source was read (UTC).</param>
/// <param name="Groups">Every group a product offers, each once.</param>
/// <param name="Unmatched">Rows of the file that belong to no product of the list. They are shown, never left out silently.</param>
public sealed record MenuImportList(
    Guid Id,
    MenuImportSource Source,
    DateTime ReadAt,
    IReadOnlyList<MenuImportCategory> Categories,
    IReadOnlyList<MenuImportProduct> Products,
    IReadOnlyList<MenuImportGroup> Groups,
    IReadOnlyList<MenuImportUnmatchedRow> Unmatched);

/// <param name="Name">Empty when the source names none; the restaurant then writes it.</param>
public sealed record MenuImportCategory(string Name);

/// <param name="Category">Its place in <see cref="MenuImportList.Categories"/>.</param>
/// <param name="Groups">The places of its option groups in <see cref="MenuImportList.Groups"/>, in their order.</param>
/// <param name="Row">Its row in the file; null when it came from a platform.</param>
public sealed record MenuImportProduct(
    int Category,
    string Name,
    string? Description,
    MenuImportAmount Price,
    bool IsSoldOut,
    IReadOnlyList<int> Groups,
    int? Row = null)
{
    /// <summary>Whether the restaurant wants it on its menu.</summary>
    public bool Add { get; init; } = true;

    /// <summary>
    /// The name (<see cref="MenuImportNames.Key"/>) the restaurant was told is taken. With <see cref="Add"/> and a name that
    /// still has this key, a second product of that name is what the restaurant chose.
    /// </summary>
    public string? AskedName { get; init; }

    public MenuImportNote Note { get; init; }
}

/// <param name="Min">Null when the source gives none, or none that can be read.</param>
/// <param name="Max">Like <paramref name="Min"/>.</param>
public sealed record MenuImportGroup(string Name, int? Min, int? Max, IReadOnlyList<MenuImportOption> Options, int? Row = null)
{
    public bool Add { get; init; } = true;
    public MenuImportNote Note { get; init; }

    /// <summary>The maximum the source gave, when it was above the number of options and was lowered to it.</summary>
    public int? LoweredFrom { get; init; }

    /// <summary>What the restaurant answered when it was asked how the customer chooses; null while it was not.</summary>
    public MenuImportRule? Rule { get; init; }
}

/// <summary>How a customer chooses from a group, as the review screen asks it: in words, not in numbers.</summary>
public enum MenuImportRule
{
    /// <summary>The customer must take exactly one.</summary>
    One = 1,

    /// <summary>The customer may take none, one, or several.</summary>
    Optional = 2,

    /// <summary>The restaurant writes the two numbers itself.</summary>
    Other = 3
}

public sealed record MenuImportOption(string Name, MenuImportAmount ExtraPrice, int? Row = null)
{
    public bool Add { get; init; } = true;
    public MenuImportNote Note { get; init; }
}

/// <summary>An amount as it was read or typed.</summary>
/// <param name="Value">Null when there is none or it cannot be read. It is never guessed.</param>
/// <param name="Text">What was written, kept for the field on the screen; null when the amount came as a number.</param>
public sealed record MenuImportAmount(decimal? Value, string? Text = null)
{
    public bool IsMissing => Value is null && string.IsNullOrWhiteSpace(Text);
}

/// <summary>What the restaurant should know about an entry that can be added as it is.</summary>
public enum MenuImportNote
{
    None = 0,

    /// <summary>The platform has it off sale. For a product this is "sold out"; a group or an option starts unselected.</summary>
    NotOnSale = 1,

    /// <summary>The platform did not say whether it is on sale.</summary>
    SaleStatusUnknown = 2,

    /// <summary>The platform lists it in no section and only offers it as an option of other products; it starts unselected.</summary>
    OnlyAnOption = 3
}

/// <summary>An option row of the file without a product.</summary>
/// <param name="ProductName">The name the row gives; null when it gives none.</param>
public sealed record MenuImportUnmatchedRow(int Row, string? ProductName);

/// <summary>How much one list may hold. What the menu itself may hold is <see cref="OwnChannelLimits"/>'.</summary>
public static class MenuImportLimits
{
    /// <summary>Products in one list. More than a menu takes, so that the restaurant can choose.</summary>
    public const int Products = 1000;

    /// <summary>Options in one list, each group counted once however many products share it.</summary>
    public const int Options = 5000;

    /// <summary>Options stored by one approval, counted for every product: groups are shared on the list, not in the menu.</summary>
    public const int StoredOptions = 30_000;
}

/// <summary>When two names mean the same product or category.</summary>
public static class MenuImportNames
{
    /// <summary>
    /// The name without differences in case and spacing. The four Turkish letters i, ı, I and İ count as one: "PIZZA",
    /// "PİZZA" and "Pizza" are written for the same thing, and asking once too often does no harm.
    /// </summary>
    public static string Key(string? name)
    {
        var words = (name ?? string.Empty).Normalize(System.Text.NormalizationForm.FormKC)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', words).Replace('İ', 'i').Replace('ı', 'i').ToLowerInvariant();
    }
}

/// <summary>Every price of a list changed by one percentage.</summary>
public static class MenuImportPercent
{
    /// <summary>The largest change in either direction, in percent.</summary>
    public const decimal Max = 99m;

    public static decimal Apply(decimal amount, decimal percent) =>
        decimal.Round(amount * (100m + percent) / 100m, 2, MidpointRounding.AwayFromZero);
}
