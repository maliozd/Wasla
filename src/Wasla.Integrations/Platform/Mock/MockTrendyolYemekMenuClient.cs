using System.Collections.Concurrent;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Integrations.Platform.Mock;

/// <summary>
/// Mock menu calls for Trendyol GO (WAS-266). The menu is the mock order generator's demo menu
/// (<see cref="MockLokantaMenu"/>): one section per course, its modifiers as modifier groups and a few salad
/// ingredients. Each product's sale status is kept in memory per connection and store, so a read after a write returns
/// the written status; the offal soups start passive, every other entry active. It sends nothing and resolves no
/// credentials. A write succeeds for a product of the menu and is rejected for any other id.
/// </summary>
/// <remarks>
/// The state lives in this process only: Web and Worker each keep their own, and a restart restores the starting
/// statuses. Mock tests do not prove the provider contract.
/// </remarks>
public sealed class MockTrendyolYemekMenuClient : IPlatformMenuClient
{
    private static readonly PlatformMenu BaseMenu = BuildMenu();

    private static readonly IReadOnlySet<string> ProductIds = BaseMenu.Products.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<MockStoreKey, ConcurrentDictionary<string, PlatformSaleStatus>> _statuses = new();

    public ProviderPlatform Platform => ProviderPlatform.TrendyolYemek;

    public Task<PlatformCallResult<PlatformMenu>> ReadMenuAsync(ProviderConnectionContext connection, CancellationToken ct)
    {
        var key = MockStoreKey.For(connection, Platform);
        ct.ThrowIfCancellationRequested();

        if (!_statuses.TryGetValue(key, out var written) || written.IsEmpty)
            return Task.FromResult(PlatformCallResult<PlatformMenu>.Success(BaseMenu));

        var products = BaseMenu.Products
            .Select(p => written.TryGetValue(p.Id, out var status) ? p with { Status = status } : p)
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
