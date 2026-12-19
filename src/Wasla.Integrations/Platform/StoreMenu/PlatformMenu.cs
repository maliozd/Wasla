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
/// <remarks>
/// A null price, position, minimum or maximum means the platform did not report it. It is never zero: only a reported
/// value of exactly 0 is a zero price. Prices, descriptions, minimums, maximums and extra ingredients are read for display
/// and for warnings (WAS-271). Wasla writes no modifier or ingredient; a product's selling price is written only through
/// <see cref="IPlatformProductPriceClient"/> (WAS-295), and this read verifies it.
/// </remarks>
public sealed record PlatformMenu(
    IReadOnlyList<PlatformMenuSection> Sections,
    IReadOnlyList<PlatformMenuProduct> Products,
    IReadOnlyList<PlatformMenuIngredient> Ingredients,
    IReadOnlyList<PlatformMenuModifierGroup> ModifierGroups);

/// <summary>A menu section (category) and the ids of its products, in the platform's order. Read only.</summary>
/// <param name="Name">The name the platform shows; empty when it reports none.</param>
/// <param name="Position">The section's position in the menu; null when the platform reports none. Read only.</param>
public sealed record PlatformMenuSection(
    string Id,
    string Name,
    PlatformSaleStatus Status,
    IReadOnlyList<string> ProductIds,
    int? Position = null);

/// <summary>
/// A product. <paramref name="Id"/> is the provider's product id, the one a sale status write takes. Only
/// <paramref name="Status"/> can be written; every other field is read only.
/// </summary>
/// <param name="Name">The name the platform shows; empty when it reports none.</param>
/// <param name="IngredientIds">The ingredients of the product (<see cref="PlatformMenu.Ingredients"/>).</param>
/// <param name="ModifierGroupIds">The modifier groups offered with the product (<see cref="PlatformMenu.ModifierGroups"/>), in the platform's order.</param>
/// <param name="Description">The description the platform shows; null when it reports none. Read only.</param>
/// <param name="Price">
/// The product's current selling price as the platform reports it; null when it reports none, never 0 in its place. Shown
/// on the screens, and the read that verifies a price write (<see cref="IPlatformProductPriceClient"/>, WAS-295).
/// </param>
/// <param name="ExtraIngredientIds">
/// The ids of the extras a customer can add, as the platform lists them; null when the platform reports no list. Read
/// only. Which entries they refer to is platform-specific.
/// </param>
public sealed record PlatformMenuProduct(
    string Id,
    string Name,
    PlatformSaleStatus Status,
    IReadOnlyList<string> IngredientIds,
    IReadOnlyList<string> ModifierGroupIds,
    string? Description = null,
    decimal? Price = null,
    IReadOnlyList<string>? ExtraIngredientIds = null);

/// <summary>An ingredient. Read only.</summary>
public sealed record PlatformMenuIngredient(string Id, string Name, PlatformSaleStatus Status);

/// <summary>A modifier group (a choice offered with a product) and its options, in the platform's order. Read only.</summary>
/// <param name="Min">
/// The fewest options a customer must choose; null when the platform reports none. Read only. A group whose minimum is 1
/// or more needs an option the customer can choose without paying: see <see cref="PlatformMenuModifierOption.Price"/>.
/// </param>
/// <param name="Max">The most options a customer may choose; null when the platform reports none. Read only.</param>
public sealed record PlatformMenuModifierGroup(
    string Id,
    string Name,
    PlatformSaleStatus Status,
    IReadOnlyList<PlatformMenuModifierOption> Options,
    int? Min = null,
    int? Max = null);

/// <summary>
/// One option of a modifier group. Read only. On platforms whose options are products (Trendyol GO),
/// <paramref name="Id"/> is that product's id, and <paramref name="Name"/> and <paramref name="Status"/> are that
/// product's as the same menu read reports them.
/// </summary>
/// <param name="Price">
/// The option's price inside its group; null when the platform reports none. Only a reported price of exactly 0 is a free
/// option; a null price is not. Read only, for display and warnings: Wasla writes no price (M2).
/// </param>
public sealed record PlatformMenuModifierOption(string Id, string Name, PlatformSaleStatus Status, decimal? Price = null);
