using Wasla.Domain.Common;

namespace Wasla.Domain.Entities.TenantDb;

/// <summary>
/// The sales catalog of the restaurant's own order channel (WAS-415). It is Wasla's own: no platform menu reads or writes
/// it, and an order keeps its own copy of names and prices, so a change never touches an order that was placed.
/// </summary>
public sealed class CatalogCategory : BaseEntity
{
    public string Name { get; set; } = string.Empty;
    public int Sequence { get; set; }
    public List<CatalogProduct> Products { get; set; } = [];
}

/// <summary>A product customers can order.</summary>
public sealed class CatalogProduct : BaseEntity
{
    public Guid CategoryId { get; set; }
    public CatalogCategory? Category { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }

    /// <summary>The price customers pay, VAT included.</summary>
    public decimal Price { get; set; }

    public int Sequence { get; set; }

    /// <summary>Not on the order page at all.</summary>
    public bool IsHidden { get; set; }

    /// <summary>Shown as sold out, and not orderable.</summary>
    public bool IsSoldOut { get; set; }

    /// <summary>Raised by every edit of the product and its options, so an edit made on an older copy is refused.</summary>
    public int Version { get; set; } = 1;

    public List<CatalogOptionGroup> OptionGroups { get; set; } = [];
}

/// <summary>A choice the customer makes for a product: between <see cref="MinChoices"/> and <see cref="MaxChoices"/> options.</summary>
public sealed class CatalogOptionGroup : BaseEntity
{
    public Guid ProductId { get; set; }
    public CatalogProduct? Product { get; set; }
    public string Name { get; set; } = string.Empty;
    public int MinChoices { get; set; }
    public int MaxChoices { get; set; } = 1;
    public int Sequence { get; set; }
    public List<CatalogOption> Options { get; set; } = [];
}

public sealed class CatalogOption : BaseEntity
{
    public Guid GroupId { get; set; }
    public CatalogOptionGroup? Group { get; set; }
    public string Name { get; set; } = string.Empty;

    /// <summary>Added to the product's price for each unit; zero means no extra charge.</summary>
    public decimal ExtraPrice { get; set; }

    public int Sequence { get; set; }
}
