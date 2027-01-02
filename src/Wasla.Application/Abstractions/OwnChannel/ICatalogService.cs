namespace Wasla.Application.Abstractions.OwnChannel;

/// <summary>The sales catalog of the own channel (WAS-415). The caller checks the right and the role.</summary>
public interface ICatalogService
{
    Task<IReadOnlyList<CatalogCategoryView>> ListAsync(Guid tenantId, CancellationToken ct);
    Task<CatalogProductView?> GetProductAsync(Guid tenantId, Guid productId, CancellationToken ct);

    /// <summary>A name another category has is refused, whatever its case and spacing.</summary>
    Task<CatalogResult> AddCategoryAsync(Guid tenantId, string? name, CancellationToken ct);
    Task<CatalogResult> RenameCategoryAsync(Guid tenantId, Guid categoryId, string? name, CancellationToken ct);

    /// <summary>Removes an empty category.</summary>
    Task<CatalogResult> RemoveCategoryAsync(Guid tenantId, Guid categoryId, CancellationToken ct);

    /// <summary>Moves a category one place up or down.</summary>
    Task<CatalogResult> MoveCategoryAsync(Guid tenantId, Guid categoryId, bool up, CancellationToken ct);

    /// <summary>
    /// Adds a product, or with an id changes it. An edit of an older version is refused (<see cref="CatalogProblem.ChangedMeanwhile"/>),
    /// so two people never overwrite each other. Options that keep their id stay valid in open carts.
    /// </summary>
    Task<CatalogResult> SaveProductAsync(Guid tenantId, CatalogProductInput input, CancellationToken ct);
    Task<CatalogResult> RemoveProductAsync(Guid tenantId, Guid productId, CancellationToken ct);

    /// <summary>Moves a product one place up or down in its category.</summary>
    Task<CatalogResult> MoveProductAsync(Guid tenantId, Guid productId, bool up, CancellationToken ct);
    Task<CatalogResult> SetSoldOutAsync(Guid tenantId, Guid productId, bool soldOut, CancellationToken ct);

    /// <summary>Takes a product out of the order page, or puts it back. It stays in the restaurant's list.</summary>
    Task<CatalogResult> SetHiddenAsync(Guid tenantId, Guid productId, bool hidden, CancellationToken ct);
}

public sealed record CatalogCategoryView(Guid Id, string Name, IReadOnlyList<CatalogProductView> Products);

public sealed record CatalogProductView(
    Guid Id,
    Guid CategoryId,
    string Name,
    string? Description,
    decimal Price,
    bool IsHidden,
    bool IsSoldOut,
    int Version,
    IReadOnlyList<CatalogOptionGroupView> OptionGroups);

public sealed record CatalogOptionGroupView(Guid Id, string Name, int MinChoices, int MaxChoices, IReadOnlyList<CatalogOptionView> Options);
public sealed record CatalogOptionView(Guid Id, string Name, decimal ExtraPrice);

/// <param name="Id">Null adds a product.</param>
/// <param name="Version">The version the edit was made on; not read when adding.</param>
public sealed record CatalogProductInput(
    Guid? Id,
    int Version,
    Guid CategoryId,
    string? Name,
    string? Description,
    decimal? Price,
    IReadOnlyList<CatalogOptionGroupInput> OptionGroups);

/// <param name="Id">The stored group or option it changes; null, or an id the product does not have, adds one.</param>
public sealed record CatalogOptionGroupInput(Guid? Id, string? Name, int MinChoices, int MaxChoices, IReadOnlyList<CatalogOptionInput> Options);
public sealed record CatalogOptionInput(Guid? Id, string? Name, decimal? ExtraPrice);

/// <param name="Problem">Null when it was done.</param>
public sealed record CatalogResult(CatalogProblem? Problem, Guid? Id = null)
{
    public bool Succeeded => Problem is null;
}

/// <summary>Why a catalog change was refused. Each has a text of its own, <c>OwnChannel.Catalog.Problem.{name}</c>.</summary>
public enum CatalogProblem
{
    NotFound = 1,
    NameRequired = 2,
    NameTooLong = 3,
    DescriptionTooLong = 4,
    PriceInvalid = 5,
    OptionGroupInvalid = 6,
    OptionInvalid = 7,
    ChoiceRuleInvalid = 8,
    CategoryNotEmpty = 9,
    TooMany = 10,
    ChangedMeanwhile = 11,

    /// <summary>Another category has the name. Its text names that category.</summary>
    NameTaken = 12
}
