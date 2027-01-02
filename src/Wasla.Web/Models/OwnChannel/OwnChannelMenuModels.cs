using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Web.OwnChannel;

namespace Wasla.Web.Models.OwnChannel;

/// <summary>/own-channel/menu: the categories and their products in the restaurant's order.</summary>
/// <param name="Refused">The category name that was not saved, shown again in its field with the reason.</param>
public sealed record OwnChannelMenuViewModel(IReadOnlyList<CatalogCategoryView> Categories, RefusedCategoryName? Refused = null)
{
    /// <summary>The version of each product's photo; a product without one is not in it.</summary>
    public required IReadOnlyDictionary<Guid, string> Photos { get; init; }

    /// <summary>Whether the copy from Trendyol Go is offered (WAS-425).</summary>
    public bool CanCopyFromTrendyolGo { get; init; }
}

/// <param name="CategoryId">The category to rename; null for a new one.</param>
public sealed record RefusedCategoryName(Guid? CategoryId, string? Name, string Error);

/// <summary>The product form, for a new product and for an edit.</summary>
/// <param name="ProductId">Null for a new product.</param>
/// <param name="Errors">
/// The sentence for each field that was refused: a name of <see cref="CatalogProductForm"/>, a key of <see cref="GroupKey"/> or
/// <see cref="OptionKey"/>, or an empty key for the whole form.
/// </param>
/// <param name="ChangedMeanwhile">Someone saved the product after this form was opened, so the form's values were not saved.</param>
/// <param name="Photo">The product's stored photo; null without one.</param>
public sealed record OwnChannelProductViewModel(
    Guid? ProductId,
    CatalogProductForm Form,
    IReadOnlyList<CatalogCategoryView> Categories,
    IReadOnlyDictionary<string, string> Errors,
    bool ChangedMeanwhile = false,
    ProductPhotoView? Photo = null)
{
    public static string GroupKey(int group) => $"Groups[{group}]";
    public static string OptionKey(int group, int option) => $"Groups[{group}].Options[{option}]";
}

/// <summary>
/// A product as it is typed. The browser adds and removes groups and options, so their indexes are names and not places
/// (<c>Groups.Index</c>); the posted order is the order on the order page.
/// </summary>
public sealed class CatalogProductForm
{
    /// <summary>The version the edit was made on.</summary>
    public int Version { get; set; }

    public Guid? CategoryId { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public string? Price { get; set; }
    public bool IsHidden { get; set; }
    public List<CatalogOptionGroupForm> Groups { get; set; } = [];
    public ProductPhotoForm Photo { get; set; } = new();

    public static CatalogProductForm From(CatalogProductView p) => new()
    {
        Version = p.Version,
        CategoryId = p.CategoryId,
        Name = p.Name,
        Description = p.Description,
        Price = OwnChannelAmount.Format(p.Price),
        IsHidden = p.IsHidden,
        Groups = p.OptionGroups.Select(g => new CatalogOptionGroupForm
        {
            Id = g.Id,
            Name = g.Name,
            Min = g.MinChoices,
            Max = g.MaxChoices,
            Options = g.Options.Select(o => new CatalogOptionForm { Id = o.Id, Name = o.Name, ExtraPrice = OwnChannelAmount.Format(o.ExtraPrice) }).ToList()
        }).ToList()
    };
}

public sealed class CatalogOptionGroupForm
{
    public Guid? Id { get; set; }
    public string? Name { get; set; }
    public int? Min { get; set; }
    public int? Max { get; set; }
    public List<CatalogOptionForm> Options { get; set; } = [];
}

public sealed class CatalogOptionForm
{
    public Guid? Id { get; set; }
    public string? Name { get; set; }
    public string? ExtraPrice { get; set; }
}

/// <summary>A group's fields; <paramref name="Key"/> is its index in the posted form, or the script's placeholder.</summary>
public sealed record OptionGroupFieldsModel(string Key, CatalogOptionGroupForm Group, string? Error, Func<int, string?> OptionError);

public sealed record OptionFieldsModel(string GroupKey, string Key, CatalogOptionForm Option, string? Error);
