using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Web.OwnChannel;

namespace Wasla.Web.Models.OwnChannel;

/// <summary>The product form, for a new product and for an edit, of the stored menu and of a list under review alike.</summary>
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
    IReadOnlyList<CategoryChoice> Categories,
    IReadOnlyDictionary<string, string> Errors,
    bool ChangedMeanwhile = false,
    ProductPhotoView? Photo = null)
{
    /// <summary>
    /// False for a product of a list under review: nothing of it is stored, and its photo would be too much for a page that
    /// carries the whole list.
    /// </summary>
    public bool TakesPhoto { get; init; } = true;

    /// <summary>What the source of the list said about the product.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    public static string GroupKey(int group) => $"Groups[{group}]";
    public static string OptionKey(int group, int option) => $"Groups[{group}].Options[{option}]";
}

public sealed record CategoryChoice(Guid Id, string Name);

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
    public List<CatalogOptionGroupForm> Groups { get; set; } = [];
    public ProductPhotoForm Photo { get; set; } = new();

    public static CatalogProductForm From(CatalogProductView p) => new()
    {
        Version = p.Version,
        CategoryId = p.CategoryId,
        Name = p.Name,
        Description = p.Description,
        Price = OwnChannelAmount.Format(p.Price),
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
