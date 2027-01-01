using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Application.OwnChannel;
using Wasla.Application.OwnChannel.MenuImport;
using Wasla.Infrastructure.OwnChannel;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.PlatformManagement;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>
/// WAS-425 and WAS-426: how a platform's menu becomes a list, and which entries of a list do not fit the own channel. The
/// menu goes through the menu screen's own builder, so the mapping starts from what a provider read gives.
/// </summary>
public sealed class MenuImportRulesTests
{
    private static readonly Guid ListId = Guid.Parse("42500000-0000-4000-8000-000000000001");

    // ---- Trendyol Go's menu as a list --------------------------------------------------------------------------------

    [Fact]
    public void AMenu_BecomesAList_InItsOrder_WithItsPricesAndChoices()
    {
        var list = Copy(new PlatformMenu(
            [Section("Pizzalar", "1", "2"), Section("Boş"), Section(" İçecekler ", "3")],
            [
                Product("1", " Karışık Pizza ", 200m, groups: ["g1", "g2"], description: " Sucuk, mantar "),
                Product("2", "Margarita", 150.5m, groups: ["g1"]),
                Product("3", "Ayran", 40m)
            ],
            [],
            [Group("g1", "Boy", 1, 1, Option("Küçük", 0m), Option("Büyük", 50m)), Group("g2", "Ek", 0, 2, Option("Peynir", 15m), Option("Sucuk", 20m)), Group("g3", "Kullanılmayan", 0, 1, Option("X", 1m))]));

        Assert.Equal((ListId, MenuImportSource.TrendyolGo), (list.Id, list.Source));
        // A section without products is no category, and a group no product offers is not on the list.
        Assert.Equal(["Pizzalar", "İçecekler"], list.Categories.Select(c => c.Name));
        Assert.Equal(
            [(0, "Karışık Pizza", "Sucuk, mantar", 200m, "0,1"), (0, "Margarita", null, 150.5m, "0"), (1, "Ayran", null, 40m, "")],
            list.Products.Select(p => (p.Category, p.Name, p.Description, p.Price.Value!.Value, string.Join(',', p.Groups))));
        Assert.Equal([("Boy", 1, 1), ("Ek", 0, 2)], list.Groups.Select(g => (g.Name, g.Min!.Value, g.Max!.Value)));
        Assert.Equal([("Küçük", 0m), ("Büyük", 50m)], list.Groups[0].Options.Select(o => (o.Name, o.ExtraPrice.Value!.Value)));
        Assert.All(list.Products, p => Assert.Equal((true, false, MenuImportNote.None, (int?)null), (p.Add, p.IsSoldOut, p.Note, p.Row)));
        Assert.Empty(MenuImportRules.Check(list, new HashSet<string>()));
        Assert.All(list.Groups, g => Assert.False(MenuImportRules.NeedsDecision(g)));
    }

    /// <summary>What the platform did not report stays missing. It never becomes 0 or a rule of Wasla's.</summary>
    [Fact]
    public void WhatThePlatformDoesNotReport_StaysMissing_AndIsAskedFor()
    {
        var list = Copy(new PlatformMenu(
            [Section("", "1")],
            [Product("1", "", price: null, groups: ["g1", "unknown"])],
            [],
            [Group("g1", "Boy", null, null, Option("", null))]));

        Assert.Null(list.Products[0].Price.Value);
        Assert.Equal((null, null), (list.Groups[0].Min, list.Groups[0].Max));
        Assert.Empty(list.Groups[1].Options);
        Assert.Equal(
            [
                (MenuImportProblem.NameMissing, new MenuImportPlace(Category: 0)),
                (MenuImportProblem.ChoicesMissing, new MenuImportPlace(Group: 0)),
                (MenuImportProblem.NameMissing, new MenuImportPlace(Group: 0, Option: 0)),
                (MenuImportProblem.PriceMissing, new MenuImportPlace(Group: 0, Option: 0)),
                (MenuImportProblem.NameMissing, new MenuImportPlace(Group: 1)),
                (MenuImportProblem.NoOptions, new MenuImportPlace(Group: 1)),
                (MenuImportProblem.NameMissing, new MenuImportPlace(Product: 0)),
                (MenuImportProblem.PriceMissing, new MenuImportPlace(Product: 0))
            ],
            MenuImportRules.Check(list, new HashSet<string>()).Select(i => (i.Problem, i.Place)));
        Assert.All(list.Groups, g => Assert.True(MenuImportRules.NeedsDecision(g)));
    }

    /// <summary>
    /// Off sale on Trendyol Go is "sold out" for a product, its own or its whole section's. An option or a group off sale is
    /// left out, because the own channel has no sold-out option, and the restaurant can still choose it.
    /// </summary>
    [Fact]
    public void WhatIsOffSale_IsSoldOut_OrLeftOut_AndSaid()
    {
        var list = Copy(new PlatformMenu(
            [Section("Pizzalar", "1", "2", "3"), Section("Tatlılar", "4") with { Status = PlatformSaleStatus.Passive }],
            [
                Product("1", "Margarita", 150m, groups: ["g1", "g2"]),
                Product("2", "Karışık", 200m) with { Status = PlatformSaleStatus.Passive },
                Product("3", "Sebzeli", 180m) with { Status = PlatformSaleStatus.Unknown },
                Product("4", "Künefe", 120m)
            ],
            [],
            [
                Group("g1", "Boy", 1, 3, Option("Küçük", 0m), Option("Büyük", 50m), Option("Dev", 90m) with { Status = PlatformSaleStatus.Passive }),
                Group("g2", "Sos", 0, 1, Option("Acı", 0m)) with { Status = PlatformSaleStatus.Passive }
            ]));

        Assert.Equal(
            [(false, MenuImportNote.None), (true, MenuImportNote.NotOnSale), (false, MenuImportNote.SaleStatusUnknown), (true, MenuImportNote.NotOnSale)],
            list.Products.Select(p => (p.IsSoldOut, p.Note)));
        Assert.All(list.Products, p => Assert.True(p.Add));
        Assert.Equal([true, true, false], list.Groups[0].Options.Select(o => o.Add));
        // Three choices of the two that are left cannot be made; the maximum is lowered and the screen says so.
        Assert.Equal((2, (int?)3), (list.Groups[0].Max!.Value, list.Groups[0].LoweredFrom));
        Assert.Equal((false, MenuImportNote.NotOnSale), (list.Groups[1].Add, list.Groups[1].Note));
        Assert.All(list.Groups, g => Assert.True(MenuImportRules.NeedsDecision(g)));
        Assert.Empty(MenuImportRules.Check(list, new HashSet<string>()));
    }

    /// <summary>Trendyol Go's options are products too. One that is only an option starts unselected; another one without a section does not.</summary>
    [Fact]
    public void ProductsInNoSection_ComeLast_AndMereOptionsStartUnselected()
    {
        var list = Copy(new PlatformMenu(
            [Section("Pizzalar", "1", "2")],
            [Product("1", "Margarita", 150m, groups: ["g1"]), Product("2", "Ayran", 40m), Product("3", "Büyük boy", 50m), Product("4", "Günün çorbası", 90m)],
            [],
            [Group("g1", "Seçim", 1, 1, Option("Büyük boy", 50m, "3"), Option("Ayran", 40m, "2"))]));

        Assert.Equal(["Pizzalar", ""], list.Categories.Select(c => c.Name));
        Assert.Equal(
            [("Margarita", true, MenuImportNote.None), ("Ayran", true, MenuImportNote.None), ("Büyük boy", false, MenuImportNote.OnlyAnOption), ("Günün çorbası", true, MenuImportNote.None)],
            list.Products.Select(p => (p.Name, p.Add, p.Note)));
        var issue = Assert.Single(MenuImportRules.Check(list, new HashSet<string>()));
        Assert.Equal((MenuImportProblem.NameMissing, new MenuImportPlace(Category: 1), true), (issue.Problem, issue.Place, issue.Blocks));
    }

    [Fact]
    public void AMenuAboveTheListsLimits_IsNoList()
    {
        PlatformMenu Menu(int products, int options) => new(
            [new PlatformMenuSection("s", "S", PlatformSaleStatus.Active, Enumerable.Range(0, products).Select(i => $"{i}").ToList())],
            Enumerable.Range(0, products).Select(i => Product($"{i}", $"Ürün {i}", 10m, groups: ["g"])).ToList(),
            [],
            [Group("g", "G", 0, 1, Enumerable.Range(0, options).Select(i => Option($"O {i}", 1m, $"o{i}")).ToArray())]);

        Assert.Equal(MenuImportLimits.Products, Copy(Menu(MenuImportLimits.Products, MenuImportLimits.Options)).Products.Count);
        Assert.Null(PlatformMenuImport.ToList(Overview(Menu(MenuImportLimits.Products + 1, 1)), MenuImportSource.TrendyolGo, ListId));
        Assert.Null(PlatformMenuImport.ToList(Overview(Menu(1, MenuImportLimits.Options + 1)), MenuImportSource.TrendyolGo, ListId));
    }

    // ---- The rules ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// The list's rules and the catalog's agree on every limit, one entry at a time. If they did not, an approval would fail
    /// on a product the review screen called good. Only an extra price nobody gave is different: the product form takes an empty
    /// field as 0, a list asks, because there the platform may have a price it did not report.
    /// </summary>
    [Fact]
    public void TheListsRules_AgreeWithTheCatalogs()
    {
        using var db = new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite("Data Source=:memory:").Options);
        var good = new MenuImportProduct(0, "Margarita", null, new MenuImportAmount(150m), false, [0]);
        var size = new MenuImportGroup("Boy", 0, 1, [new MenuImportOption("Küçük", new MenuImportAmount(0m)), new MenuImportOption("Büyük", new MenuImportAmount(50m))]);
        static string Text(int length) => new('a', length);
        static MenuImportAmount Amount(decimal value) => new(value);

        MenuImportProduct[] products =
        [
            good,
            good with { Name = " " }, good with { Name = Text(OwnChannelLimits.ProductName) }, good with { Name = Text(OwnChannelLimits.ProductName + 1) },
            good with { Description = Text(OwnChannelLimits.ProductDescription) }, good with { Description = Text(OwnChannelLimits.ProductDescription + 1) },
            good with { Price = new MenuImportAmount(null) }, good with { Price = Amount(0m) }, good with { Price = Amount(0.01m) }, good with { Price = Amount(-1m) },
            good with { Price = Amount(OwnChannelLimits.MaxPrice) }, good with { Price = Amount(OwnChannelLimits.MaxPrice + 0.01m) }, good with { Price = Amount(1.005m) },
            good with { Groups = Enumerable.Repeat(0, OwnChannelLimits.OptionGroups).ToList() }, good with { Groups = Enumerable.Repeat(0, OwnChannelLimits.OptionGroups + 1).ToList() }
        ];
        MenuImportGroup[] groups =
        [
            size with { Name = "" }, size with { Name = Text(OwnChannelLimits.OptionName) }, size with { Name = Text(OwnChannelLimits.OptionName + 1) },
            size with { Options = [] }, size with { Min = null }, size with { Max = null }, size with { Min = -1 }, size with { Max = 0 }, size with { Min = 2 },
            size with { Max = 2 }, size with { Min = 2, Max = 2 }, size with { Max = 3 },
            size with { Options = [new MenuImportOption("", Amount(0m))] }, size with { Options = [new MenuImportOption("A", new MenuImportAmount(null))] },
            size with { Options = [new MenuImportOption("A", Amount(-1m))] }, size with { Options = [new MenuImportOption(Text(OwnChannelLimits.OptionName + 1), Amount(0m))] },
            size with { Options = Many(OwnChannelLimits.OptionsPerGroup) }, size with { Options = Many(OwnChannelLimits.OptionsPerGroup + 1) }
        ];
        static List<MenuImportOption> Many(int count) => Enumerable.Range(0, count).Select(i => new MenuImportOption($"O {i}", new MenuImportAmount(1m))).ToList();

        var refused = 0;
        foreach (var (product, group) in products.Select(p => (p, size)).Concat(groups.Select(g => (good, g))))
        {
            var mine = MenuImportRules.Check(List(product, group), new HashSet<string>()).Any(i => i.Blocks);
            var theirs = CatalogService.AddNewProduct(db, new CatalogProductInput(
                Guid.NewGuid(), 0, Guid.NewGuid(), product.Name, product.Description, product.Price.Value, IsHidden: false,
                product.Groups.Select(_ => new CatalogOptionGroupInput(null, group.Name, group.Min ?? -1, group.Max ?? -1,
                    group.Options.Select(o => new CatalogOptionInput(null, o.Name, o.ExtraPrice.Value)).ToList())).ToList()), 0, isSoldOut: false);
            var extraMissing = product.Groups.Count > 0 && group.Options.Any(o => o.ExtraPrice.IsMissing);
            Assert.True(mine == (theirs is not null || extraMissing), $"{product} {group}: the list says {mine}, the catalog {theirs}");
            refused += mine ? 1 : 0;
        }

        Assert.Equal(23, refused);
    }

    /// <summary>What the restaurant left out is still named, and does not hold the others up.</summary>
    [Fact]
    public void WhatIsLeftOut_DoesNotBlock()
    {
        var bad = new MenuImportProduct(0, "Margarita", null, new MenuImportAmount(null, "bedava"), false, [0]);
        var group = new MenuImportGroup("Boy", 2, 1, [new MenuImportOption("", new MenuImportAmount(0m)), new MenuImportOption("Büyük", new MenuImportAmount(0m))]);
        int Blocking(MenuImportProduct p, MenuImportGroup g) => MenuImportRules.Check(List(p, g), new HashSet<string>()).Count(i => i.Blocks);

        Assert.Equal(3, Blocking(bad, group));
        Assert.Equal(0, Blocking(bad with { Add = false }, group));
        Assert.Equal(1, Blocking(bad, group with { Add = false }));
        // Without its broken option one is left, so two choices are still impossible.
        Assert.Equal(2, Blocking(bad, group with { Options = [group.Options[0] with { Add = false }, group.Options[1]] }));
        Assert.Equal(1, Blocking(bad, group with { Min = 1, Options = [group.Options[0] with { Add = false }, group.Options[1]] }));
    }

    /// <summary>A taken name is asked about until the restaurant has seen that very name and chosen the product anyway.</summary>
    [Fact]
    public void ATakenName_IsAQuestion_ThatIsAnsweredOncePerName()
    {
        MenuImportProduct Product(string name, bool add = true, string? asked = null) => new(0, name, null, new MenuImportAmount(1m), false, []) { Add = add, AskedName = asked };
        IEnumerable<(int?, bool)> Same(params MenuImportProduct[] products) =>
            MenuImportRules.Check(new MenuImportList(ListId, MenuImportSource.Excel, default, [new MenuImportCategory("A")], products, [], []), new HashSet<string> { "pizza" })
                .Where(i => i.Problem == MenuImportProblem.SameName).Select(i => (i.Place.Product, i.Blocks));

        Assert.Equal([(0, true), (2, true)], Same(Product("PİZZA"), Product("Ayran"), Product("ayran ")));
        Assert.Equal([(0, false)], Same(Product("Pizza", asked: "pizza")));
        Assert.Equal([(0, true)], Same(Product("Pizza", asked: "ayran")));
        Assert.Equal([(0, false)], Same(Product("Pizza", add: false)));
        // The first of two stays when the second is left out, and the other way round.
        Assert.Equal([(1, false)], Same(Product("Ayran"), Product("Ayran", add: false)));
        Assert.Empty(Same(Product("Ayran", add: false), Product("Ayran")));
    }

    [Fact]
    public void TwoSpellings_OfOneName_HaveOneKey()
    {
        Assert.Equal(
            ["pizza", "pizza", "pizza", "pizza", "çiğ köfte", "çiğ köfte", "", ""],
            new[] { "Pizza", "PİZZA", "PIZZA", "  pızza\n", "ÇİĞ\u00A0KÖFTE", "c\u0327ig\u0306 köfte", " ", null }.Select(MenuImportNames.Key));
    }

    [Theory]
    [InlineData("129.90", 10, "142.89")]
    [InlineData("129.90", -10, "116.91")]
    [InlineData("0.01", -99, "0")]
    [InlineData("10.05", 50, "15.08")]
    [InlineData("0", 99, "0")]
    [InlineData("129.90", 0, "129.90")]
    public void APercentage_RoundsToKurus(string price, int percent, string expected) =>
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), MenuImportPercent.Apply(decimal.Parse(price, System.Globalization.CultureInfo.InvariantCulture), percent));

    /// <summary>The ids that keep a list from being added twice: the same for the same place of the same list, otherwise different.</summary>
    [Fact]
    public void AProductsId_ComesFromItsListAndPlace()
    {
        Assert.Equal(MenuImportService.ProductId(ListId, 3), MenuImportService.ProductId(ListId, 3));
        var ids = Enumerable.Range(0, 1000).SelectMany(i => new[] { MenuImportService.ProductId(ListId, i), MenuImportService.ProductId(Guid.Empty, i) }).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    private static MenuImportList List(MenuImportProduct product, MenuImportGroup group) =>
        new(ListId, MenuImportSource.Excel, default, [new MenuImportCategory("Pizzalar")], [product], [group], []);

    private static MenuImportList Copy(PlatformMenu menu) =>
        PlatformMenuImport.ToList(Overview(menu), MenuImportSource.TrendyolGo, ListId)!;

    private static PlatformMenuOverview Overview(PlatformMenu menu) =>
        PlatformMenuOverviewBuilder.Build(menu, new DateTime(2027, 1, 1, 9, 0, 0, DateTimeKind.Utc), fromCache: false, new Dictionary<string, StoredMenuProduct>());

    private static PlatformMenuSection Section(string name, params string[] products) => new("s-" + name, name, PlatformSaleStatus.Active, products);

    private static PlatformMenuProduct Product(string id, string name, decimal? price, string[]? groups = null, string? description = null) =>
        new(id, name, PlatformSaleStatus.Active, [], groups ?? [], description, price);

    private static PlatformMenuModifierGroup Group(string id, string name, int? min, int? max, params PlatformMenuModifierOption[] options) =>
        new(id, name, PlatformSaleStatus.Active, options, min, max);

    private static PlatformMenuModifierOption Option(string name, decimal? price, string id = "o") => new(id, name, PlatformSaleStatus.Active, price);
}
