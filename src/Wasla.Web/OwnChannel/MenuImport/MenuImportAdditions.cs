using Wasla.Application.OwnChannel.MenuImport;

namespace Wasla.Web.OwnChannel.MenuImport;

/// <summary>A new product as it is typed into a list under review.</summary>
public sealed record MenuImportTypedProduct(string? Name = null, string? Price = null, string? Description = null);

/// <summary>What is typed on the review page as new products and a new category, and not added to the list yet.</summary>
public sealed record MenuImportAdditions(IReadOnlyDictionary<int, MenuImportTypedProduct> Products, string? CategoryName)
{
    public static MenuImportAdditions None { get; } = new(new Dictionary<int, MenuImportTypedProduct>(), null);

    /// <summary>The sentences by field name (<see cref="MenuImportForm.New"/>).</summary>
    public IReadOnlyDictionary<string, string> Errors { get; init; } = new Dictionary<string, string>();

    /// <summary>The place of the product that was just added, so the page shows it.</summary>
    public int? Added { get; init; }

    /// <summary>The category that was just added; its first product is asked for next.</summary>
    public int? OpenCategory { get; init; }

    public IEnumerable<int> Categories => Products.Keys.Order();

    public MenuImportTypedProduct ProductOf(int category) => Products.GetValueOrDefault(category) ?? new MenuImportTypedProduct();
    public string? ErrorOf(string field) => Errors.GetValueOrDefault(field);
    public MenuImportAdditions WithError(string field, string text) => this with { Errors = new Dictionary<string, string> { [field] = text } };
    public MenuImportAdditions WithoutProduct(int category) => this with { Products = Products.Where(p => p.Key != category).ToDictionary() };

    public static MenuImportAdditions Read(MenuImportList asRead, IFormCollection form)
    {
        string? Typed(string name) => form[name].ToString() is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;
        var products = Enumerable.Range(0, asRead.Categories.Count)
            .Select(c => (Category: c, Product: new MenuImportTypedProduct(Typed(MenuImportForm.New(c, "name")), Typed(MenuImportForm.New(c, "price")), Typed(MenuImportForm.New(c, "description")))))
            .Where(typed => typed.Product != new MenuImportTypedProduct())
            .ToDictionary(typed => typed.Category, typed => typed.Product);
        return new MenuImportAdditions(products, Typed(MenuImportForm.NewCategoryName));
    }
}
