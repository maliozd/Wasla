namespace Wasla.Integrations.Platform.StoreMenu;

/// <summary>
/// Whether a menu entry is offered for sale as the platform reports it. <see cref="Unknown"/> is the default value and
/// stands for a value the client does not recognize: it is never mapped to active or passive.
/// </summary>
public enum PlatformSaleStatus
{
    Unknown = 0,
    Active,
    Passive
}

/// <summary>
/// A branch's menu as the platform reports it in one read. Product-neutral: it names no platform field. Entries refer to
/// each other by id, so a product, ingredient or modifier group that several entries share appears once. Only a
/// product's sale status can be written (<see cref="IPlatformMenuClient.SetProductSaleStatusAsync"/>); sections,
/// ingredients and modifiers are read only.
/// </summary>
public sealed record PlatformMenu(
    IReadOnlyList<PlatformMenuSection> Sections,
    IReadOnlyList<PlatformMenuProduct> Products,
    IReadOnlyList<PlatformMenuIngredient> Ingredients,
    IReadOnlyList<PlatformMenuModifierGroup> ModifierGroups);

/// <summary>A menu section (category) and the ids of its products, in the platform's order. Read only.</summary>
/// <param name="Name">The name the platform shows; empty when it reports none.</param>
public sealed record PlatformMenuSection(
    string Id,
    string Name,
    PlatformSaleStatus Status,
    IReadOnlyList<string> ProductIds);

/// <summary>
/// A product. <paramref name="Id"/> is the provider's product id, the one a sale status write takes.
/// </summary>
/// <param name="Name">The name the platform shows; empty when it reports none.</param>
/// <param name="IngredientIds">The ingredients of the product (<see cref="PlatformMenu.Ingredients"/>).</param>
/// <param name="ModifierGroupIds">The modifier groups offered with the product (<see cref="PlatformMenu.ModifierGroups"/>).</param>
public sealed record PlatformMenuProduct(
    string Id,
    string Name,
    PlatformSaleStatus Status,
    IReadOnlyList<string> IngredientIds,
    IReadOnlyList<string> ModifierGroupIds);

/// <summary>An ingredient. Read only.</summary>
public sealed record PlatformMenuIngredient(string Id, string Name, PlatformSaleStatus Status);

/// <summary>A modifier group (a choice offered with a product) and its options. Read only.</summary>
public sealed record PlatformMenuModifierGroup(
    string Id,
    string Name,
    PlatformSaleStatus Status,
    IReadOnlyList<PlatformMenuModifierOption> Options);

/// <summary>One option of a modifier group. Read only.</summary>
public sealed record PlatformMenuModifierOption(string Id, string Name, PlatformSaleStatus Status);
