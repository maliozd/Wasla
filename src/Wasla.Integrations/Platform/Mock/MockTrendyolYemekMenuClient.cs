using System.Collections.Concurrent;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Integrations.Platform.Mock;

/// <summary>
/// Mock menu calls for Trendyol GO (WAS-266). The menu is the mock order generator's demo menu
/// (<see cref="MockLokantaMenu"/>): one section per course, its modifiers as modifier groups and a few salad
/// ingredients. Each product's sale status is kept in memory per connection and store, so a read after a write returns
/// the written status; the offal soups start passive, every other entry active. It sends nothing and resolves no
/// credentials. A write succeeds for a product of the menu and is rejected for any other id.
/// <para>
/// It is also the mock price client (WAS-295): a price write for a product of the menu is accepted with a new request id
/// and applied at once, so its request reads completed with the item succeeded and the next menu read shows the price.
/// A price write for any other id is accepted too, and its request reports the item failed, as the provider refuses an
/// item in its queue. One instance serves both interfaces, so the menu read shows the written price.
/// </para>
/// </summary>
/// <remarks>
/// The state lives in this process only: Web and Worker each keep their own, and a restart restores the starting
/// statuses. Mock tests do not prove the provider contract.
/// </remarks>
public sealed class MockTrendyolYemekMenuClient : IPlatformMenuClient, IPlatformProductPriceClient
{
    private static readonly PlatformMenu BaseMenu = BuildMenu();

    private static readonly IReadOnlySet<string> ProductIds = BaseMenu.Products.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<MockStoreKey, ConcurrentDictionary<string, PlatformSaleStatus>> _statuses = new();
    private readonly ConcurrentDictionary<MockStoreKey, ConcurrentDictionary<string, decimal>> _prices = new();
    private readonly ConcurrentDictionary<string, (MockStoreKey Store, string ProductId, bool Applied)> _priceRequests = new(StringComparer.Ordinal);

    public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;

    public Task<PlatformCallResult<PlatformMenu>> ReadMenuAsync(ProviderConnectionContext connection, CancellationToken ct)
    {
        var key = MockStoreKey.For(connection, Platform);
        ct.ThrowIfCancellationRequested();

        var written = _statuses.GetValueOrDefault(key);
        var prices = _prices.GetValueOrDefault(key);
        if ((written is null || written.IsEmpty) && (prices is null || prices.IsEmpty))
            return Task.FromResult(PlatformCallResult<PlatformMenu>.Success(BaseMenu));

        var products = BaseMenu.Products
            .Select(p => written is not null && written.TryGetValue(p.Id, out var status) ? p with { Status = status } : p)
            .Select(p => prices is not null && prices.TryGetValue(p.Id, out var price) ? p with { Price = price } : p)
            .ToList();
        return Task.FromResult(PlatformCallResult<PlatformMenu>.Success(BaseMenu with { Products = products }));
    }

    public Task<PlatformCallResult> SetProductSaleStatusAsync(
        ProviderConnectionContext connection,
        string productId,
        PlatformSaleStatus status,
        CancellationToken ct)
    {
        var key = MockStoreKey.For(connection, Platform);
        ArgumentException.ThrowIfNullOrWhiteSpace(productId);
        if (status is not (PlatformSaleStatus.Active or PlatformSaleStatus.Passive))
            throw new ArgumentOutOfRangeException(nameof(status), status, "A product can only be set to Active or Passive.");
        ct.ThrowIfCancellationRequested();

        if (!ProductIds.Contains(productId))
            return Task.FromResult(PlatformCallResult.Failed(PlatformCallOutcome.Rejected, PlatformCallFailure.Status));

        _statuses.GetOrAdd(key, _ => new ConcurrentDictionary<string, PlatformSaleStatus>(StringComparer.Ordinal))[productId] = status;
        return Task.FromResult(PlatformCallResult.Success());
    }

    public Task<PlatformPriceSubmission> SubmitProductPriceAsync(
        ProviderConnectionContext connection,
        string productId,
        decimal price,
        CancellationToken ct)
    {
        var key = MockStoreKey.For(connection, Platform);
        ArgumentException.ThrowIfNullOrWhiteSpace(productId);
        if (price <= 0m || decimal.Round(price, 2) != price)
            throw new ArgumentOutOfRangeException(nameof(price), price, "A price must be greater than 0 with at most two decimals.");
        ct.ThrowIfCancellationRequested();

        var requestId = $"mock-price-{Guid.NewGuid():N}";
        var applied = ProductIds.Contains(productId);
        if (applied)
            _prices.GetOrAdd(key, _ => new ConcurrentDictionary<string, decimal>(StringComparer.Ordinal))[productId] = price;
        _priceRequests[requestId] = (key, productId, applied);
        return Task.FromResult(new PlatformPriceSubmission(PlatformCallResult.Success(200), requestId));
    }

    public Task<PlatformCallResult<PlatformPriceRequestState>> ReadPriceRequestAsync(
        ProviderConnectionContext connection,
        string requestId,
        string productId,
        CancellationToken ct)
    {
        var key = MockStoreKey.For(connection, Platform);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(productId);
        ct.ThrowIfCancellationRequested();

        // An unknown request, or one of another store, reads as the provider's 404 for an id it does not know.
        if (!_priceRequests.TryGetValue(requestId, out var request) || request.Store != key)
            return Task.FromResult(PlatformCallResult<PlatformPriceRequestState>.Failed(PlatformCallOutcome.Rejected, PlatformCallFailure.Status, 404));

        var item = !string.Equals(request.ProductId, productId, StringComparison.Ordinal)
            ? PlatformPriceItemOutcome.Missing
            : request.Applied ? PlatformPriceItemOutcome.Succeeded : PlatformPriceItemOutcome.Failed;
        return Task.FromResult(PlatformCallResult<PlatformPriceRequestState>.Success(
            new PlatformPriceRequestState(PlatformPriceRequestProgress.Completed, item, item == PlatformPriceItemOutcome.Failed ? 1 : 0)));
    }

    private static PlatformMenu BuildMenu()
    {
        string[] saladIngredientNames = ["Domates", "Salatalık", "Soğan", "Maydanoz"];
        var ingredients = saladIngredientNames
            .Select((name, i) => new PlatformMenuIngredient($"mock-ingredient-{i + 1}", name, PlatformSaleStatus.Active))
            .ToList();
        var saladIngredientIds = ingredients.Select(i => i.Id).ToList();

        var modifierGroups = new List<PlatformMenuModifierGroup>();
        foreach (var profile in Enum.GetValues<MockModifierProfile>())
        {
            var modifiers = MockLokantaMenu.ModifiersFor(profile);
            if (modifiers.Count == 0)
                continue;

            var number = (int)profile;
            modifierGroups.Add(new PlatformMenuModifierGroup(
                GroupId(profile),
                "Ekstralar",
                PlatformSaleStatus.Active,
                modifiers.Select((m, i) => new PlatformMenuModifierOption($"mock-modifier-{number}-{i + 1}", m.Name, PlatformSaleStatus.Active)).ToList()));
        }

        var groupIds = modifierGroups.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        var products = MockLokantaMenu.Products
            .Select((p, i) => (Product: p, Id: $"mock-product-{i + 1}"))
            .ToList();

        var menuProducts = products
            .Select(x => new PlatformMenuProduct(
                x.Id,
                x.Product.Name,
                x.Product.Tags.Has(MockFoodTag.Offal) ? PlatformSaleStatus.Passive : PlatformSaleStatus.Active,
                x.Product.Course == MockCourse.Salad ? saladIngredientIds : [],
                groupIds.Contains(GroupId(x.Product.Modifiers)) ? [GroupId(x.Product.Modifiers)] : [],
                // The demo menu's price, as the real client passes the platform's selling price.
                Price: x.Product.Price))
            .ToList();

        var sections = Enum.GetValues<MockCourse>()
            .Select(course => new PlatformMenuSection(
                $"mock-section-{(int)course + 1}",
                SectionName(course),
                PlatformSaleStatus.Active,
                products.Where(x => x.Product.Course == course).Select(x => x.Id).ToList()))
            .Where(s => s.ProductIds.Count > 0)
            .ToList();

        return new PlatformMenu(sections, menuProducts, ingredients, modifierGroups);

        static string GroupId(MockModifierProfile profile) => $"mock-modifier-group-{(int)profile}";
    }

    private static string SectionName(MockCourse course) => course switch
    {
        MockCourse.Soup => "Çorbalar",
        MockCourse.Main => "Ana Yemekler",
        MockCourse.Side => "Pilav ve Garnitürler",
        MockCourse.Salad => "Salata ve Mezeler",
        MockCourse.Dessert => "Tatlılar",
        MockCourse.Drink => "İçecekler",
        _ => course.ToString()
    };
}
