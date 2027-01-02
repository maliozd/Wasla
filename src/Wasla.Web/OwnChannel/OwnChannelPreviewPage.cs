using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Application.OwnChannel.MenuImport;
using Wasla.Application.Time;
using Wasla.Web.Models.OwnChannel;

namespace Wasla.Web.OwnChannel;

/// <summary>
/// The restaurant's own order page with the form that is open on the setup page laid over it (WAS-410): the product, the
/// category, the settings or the list as they are typed. Nothing here is stored. What customers do not see yet is pale.
/// </summary>
public sealed class OwnChannelPreviewPage(
    IOwnChannelStorefront storefront,
    ICatalogService catalog,
    IOwnChannelPreviewReader platforms,
    TimeProvider time,
    IStringLocalizer<SharedResource> localizer)
{
    /// <summary>Stands for the version of a photo that is chosen in the form and not sent; setup.js puts the picture in its place.</summary>
    public const string DraftPhoto = "draft";

    /// <summary>The address of that photo in the page, large or small.</summary>
    public static string DraftPhotoUrl(bool large) => large ? "about:blank#draft-large" : "about:blank#draft-small";

    private static readonly Guid NewProduct = Guid.Parse("00000000-0000-0000-0000-00000000000a");

    /// <summary>The stored page. An empty menu shows the restaurant's products on its platform, or where the first ones will stand.</summary>
    public async Task<(StorefrontView Page, StorefrontPreview Preview)> StoredAsync(Guid tenantId, CancellationToken ct)
    {
        var page = await storefront.PreviewAsync(tenantId, ct);
        if (page.Menu.Count > 0)
            return (page, new StorefrontPreview());

        // Whoever wrote a category writes the products too.
        var category = (await catalog.ListAsync(tenantId, ct)).LastOrDefault();
        var platform = category is null ? await platforms.ReadAsync(tenantId, ct) : null;
        if (platform is null or { Source: OwnChannelPreviewSource.Example })
            return First(page, category?.Name, null, false);

        var examples = new OwnChannelPreviewPageModel(new StorefrontHeaderModel(string.Empty, null), platform).Sections(localizer)
            .Select(s => Category(Guid.NewGuid(), s.Name!, s.Products.Select(p => Product(Guid.NewGuid(), p.Name, p.Description, p.Price)))).ToList();
        return Pale(page, examples, examples);
    }

    public async Task<(StorefrontView Page, StorefrontPreview Preview)> WithSettingsAsync(Guid tenantId, OwnChannelSetupStep step, OwnChannelSettingsForm form, CancellationToken ct)
    {
        var (page, preview) = await StoredAsync(tenantId, ct);
        var settings = OwnChannelSettingsReader.Read(step, form, page.Settings, new Dictionary<string, string>(), localizer);
        var today = TimeZoneInfo.ConvertTimeFromUtc(time.GetUtcNow().UtcDateTime, TimeZoneHelper.ResolveTurkeyTimeZone()).DayOfWeek;
        return (page with { Settings = settings, Today = settings.OpeningHours.On(today) }, preview);
    }

    /// <param name="productId">Null for a new product.</param>
    /// <param name="photo">Whether the form holds a photo that is not stored yet, has taken the stored one out, or neither (null).</param>
    public async Task<(StorefrontView Page, StorefrontPreview Preview)> WithProductAsync(Guid tenantId, Guid? productId, CatalogProductForm form, bool? photo, CancellationToken ct)
    {
        var page = await storefront.PreviewAsync(tenantId, ct);
        var categories = await catalog.ListAsync(tenantId, ct);
        var stored = categories.SelectMany(c => c.Products).FirstOrDefault(p => p.Id == productId);
        var id = stored?.Id ?? NewProduct;
        var isWritten = stored is not null || photo == true || !string.IsNullOrWhiteSpace(form.Name + form.Price + form.Description);
        var isPriced = OwnChannelAmount.TryParse(form.Price, out var price);
        var draft = Product(
            id,
            string.IsNullOrWhiteSpace(form.Name) ? localizer["OwnChannel.Product.Name"].Value : form.Name.Trim(),
            string.IsNullOrWhiteSpace(form.Description) ? null : form.Description.Trim(),
            price,
            Groups(form)) with { IsSoldOut = stored?.IsSoldOut == true };

        if (page.Menu.Count == 0 && stored is null)
        {
            var place = categories.FirstOrDefault(c => c.Id == form.CategoryId)?.Name;
            return First(page, place, isWritten ? draft with { Description = draft.Description ?? localizer["OwnChannel.Preview.First.Description"].Value } : null, isPriced);
        }

        var menu = categories.Select(c =>
        {
            // The product keeps its place while it is edited; one that is new or moved comes last in its category.
            var products = c.Products.Where(p => !p.IsHidden || p.Id == id).Where(p => p.Id != id || c.Id == form.CategoryId).Select(p => p.Id == id ? draft : p).ToList();
            if (isWritten && c.Id == form.CategoryId && products.All(p => p.Id != id))
                products.Add(draft);
            return c with { Products = products };
        }).Where(c => c.Products.Count > 0).ToList();

        var photos = page.Photos.Where(p => photo is null || p.ProductId != id).ToList();
        if (photo == true)
            photos.Add(new StorefrontPhoto(id, DraftPhoto));
        return (page with { Menu = menu, Photos = photos },
            new StorefrontPreview { Target = isWritten ? id : null, Pale = stored is null or { IsHidden: true } ? new HashSet<Guid> { id } : new HashSet<Guid>(), Priceless = isPriced ? null : id });
    }

    /// <param name="categoryId">Null for a new category, which shows nothing before it has a product.</param>
    public async Task<(StorefrontView Page, StorefrontPreview Preview)> WithCategoryAsync(Guid tenantId, Guid? categoryId, string? name, CancellationToken ct)
    {
        var page = await storefront.PreviewAsync(tenantId, ct);
        if (page.Menu.Count == 0)
            return First(page, name, null, false);
        return string.IsNullOrWhiteSpace(name)
            ? (page, new StorefrontPreview())
            : (page with { Menu = page.Menu.Select(c => c.Id == categoryId ? c with { Name = name.Trim() } : c).ToList() }, new StorefrontPreview());
    }

    /// <summary>The list under review below what the menu has already, pale: nothing of it is stored.</summary>
    public async Task<(StorefrontView Page, StorefrontPreview Preview)> WithListAsync(Guid tenantId, MenuImportList list, CancellationToken ct)
    {
        var page = await storefront.PreviewAsync(tenantId, ct);
        var added = new List<CatalogCategoryView>();
        for (var c = 0; c < list.Categories.Count; c++)
        {
            var products = Enumerable.Range(0, list.Products.Count).Where(p => list.Products[p].Add && list.Products[p].Category == c).Select(p =>
            {
                var product = list.Products[p];
                return Product(Place(1, p), Named(product.Name), product.Description, product.Price.Value ?? 0m, product.Groups.Where(g => list.Groups[g].Add).Select(g => Group(list, g)).OfType<CatalogOptionGroupView>()) with { IsSoldOut = product.IsSoldOut };
            }).ToList();
            if (products.Count > 0)
                added.Add(Category(Place(2, c), Named(list.Categories[c].Name), products));
        }

        var joined = page.Menu
            .Select(c => c with { Products = [.. c.Products, .. added.Where(a => MenuImportNames.Key(a.Name) == MenuImportNames.Key(c.Name)).SelectMany(a => a.Products)] })
            .Concat(added.Where(a => page.Menu.All(c => MenuImportNames.Key(c.Name) != MenuImportNames.Key(a.Name)))).ToList();
        return Pale(page, joined, added);
    }

    /// <summary>A menu without a product yet: where the first ones will stand.</summary>
    private (StorefrontView, StorefrontPreview) First(StorefrontView page, string? category, CatalogProductView? written, bool isPriced)
    {
        var products = Enumerable.Range(1, 3)
            .Select(n => n == 1 && written is not null ? written : Product(Place(3, n), localizer[$"OwnChannel.Preview.First.{n}"].Value, localizer["OwnChannel.Preview.First.Description"].Value, 0m)).ToList();
        var name = string.IsNullOrWhiteSpace(category) ? localizer["OwnChannel.Preview.First.Category"].Value : category.Trim();
        var (menu, preview) = Pale(page, [Category(Place(2, 0), name, products)], [Category(Guid.Empty, name, products)]);
        return (menu, preview with { AreFirst = true, Target = written?.Id, Priceless = isPriced ? null : written?.Id });
    }

    private static (StorefrontView, StorefrontPreview) Pale(StorefrontView page, IReadOnlyList<CatalogCategoryView> menu, IEnumerable<CatalogCategoryView> pale) =>
        (page with { Menu = menu }, new StorefrontPreview { Pale = pale.SelectMany(c => c.Products).Select(p => p.Id).ToHashSet() });

    /// <summary>Groups that are finished enough to be shown; the numbers fit the options there are.</summary>
    private static IEnumerable<CatalogOptionGroupView> Groups(CatalogProductForm form) => form.Groups.Select((group, g) =>
    {
        var options = group.Options.Where(o => !string.IsNullOrWhiteSpace(o.Name))
            .Select((o, i) => new CatalogOptionView(o.Id ?? Place(5, g * 1000 + i), o.Name!.Trim(), OwnChannelAmount.TryParseOrZero(o.ExtraPrice, out var extra) ? extra : 0m)).ToList();
        return string.IsNullOrWhiteSpace(group.Name) ? null : Fitting(group.Id ?? Place(4, g), group.Name.Trim(), group.Min ?? 0, group.Max ?? 1, options);
    }).OfType<CatalogOptionGroupView>();

    private CatalogOptionGroupView? Group(MenuImportList list, int place)
    {
        var group = list.Groups[place];
        var options = group.Options.Select((o, i) => (Option: o, Id: Place(5, place * 1000 + i))).Where(o => o.Option.Add)
            .Select(o => new CatalogOptionView(o.Id, Named(o.Option.Name), o.Option.ExtraPrice.Value ?? 0m)).ToList();
        return Fitting(Place(4, place), Named(group.Name), group.Min ?? 0, group.Max ?? 1, options);
    }

    private static CatalogOptionGroupView? Fitting(Guid id, string name, int min, int max, IReadOnlyList<CatalogOptionView> options)
    {
        if (options.Count == 0)
            return null;
        var most = Math.Clamp(max, 1, options.Count);
        return new CatalogOptionGroupView(id, name, Math.Clamp(min, 0, most), most, options);
    }

    private string Named(string name) => string.IsNullOrWhiteSpace(name) ? localizer["OwnChannel.Import.NoName"].Value : name;

    private static CatalogCategoryView Category(Guid id, string name, IEnumerable<CatalogProductView> products) => new(id, name, products.ToList());

    private static CatalogProductView Product(Guid id, string name, string? description, decimal price, IEnumerable<CatalogOptionGroupView>? groups = null) =>
        new(id, Guid.Empty, name, description, price, IsHidden: false, IsSoldOut: false, 0, groups?.ToList() ?? []);

    /// <summary>An id for what has none yet. It stays the same from one preview to the next, so the basket keeps it.</summary>
    private static Guid Place(byte kind, int place) => new(place, kind, 0, [0, 0, 0, 0, 0, 0, 0, 1]);
}
