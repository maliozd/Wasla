using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Reports;
using Wasla.Application.Time;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;
using static Wasla.Infrastructure.Services.ProductReportService;

namespace Wasla.UnitTests.Reports;

/// <summary>The product report's lists built from known groups (WAS-198); the query runs in <see cref="ProductReportSqlServerTests"/>.</summary>
public sealed class ProductReportTests
{
    private const FoodPlatform Trendyol = FoodPlatform.TrendyolYemek;
    private const FoodPlatform Yemeksepeti = FoodPlatform.Yemeksepeti;

    private static readonly OrderReportFilter Filter = OrderReportFilters.Resolve(
        "yesterday", null, null, null, new DateTime(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc), TimeZoneHelper.ResolveTurkeyTimeZone()).Filter!;

    [Theory]
    [InlineData("Lahmacun", " LAHMACUN ")]
    [InlineData("Kıymalı Pide", "KIYMALI PİDE")]
    [InlineData("Chicken Burger", "CHICKEN BURGER")]
    [InlineData("İçli Köfte", "içli köfte")]
    [InlineData("Плов", "ПЛОВ")]
    public void NamesThatDifferOnlyInCaseOrSurroundingSpaces_AreOneProduct(string first, string second) =>
        Assert.Equal(ProductNames.Fold(first), ProductNames.Fold(second));

    [Theory]
    [InlineData("Lahmacun", "Lahmacun (Acılı)")]
    [InlineData("Lahmacun", "Lahmaçun")]
    [InlineData("Ayran 300 ml", "Ayran 300ml")]
    [InlineData("Köfte", "Kofte")]
    public void NamesWrittenDifferently_StayApart(string first, string second) =>
        Assert.NotEqual(ProductNames.Fold(first), ProductNames.Fold(second));

    [Fact]
    public void TheTotalJoinsSpellings_ThePlatformListsKeepThem_AndBothAddUp()
    {
        var report = Build(Filter,
        [
            new(Trendyol, "Lahmacun", 12, 5, 475m),
            new(Trendyol, "Lahmacun", 19, 4, 380m),
            new(Yemeksepeti, "LAHMACUN", 19, 6, 600m),
            new(Yemeksepeti, "Lahmacun Acılı", 19, 1, 100m),
            new(Trendyol, "Künefe", 21, 2, 900m)
        ], ProductReport.MaxProducts);

        Assert.False(report.IsLimited);
        Assert.Null(report.Total.Platform);
        // The best selling spelling names the product: 9 "Lahmacun" against 6 "LAHMACUN".
        Assert.Equal([("Lahmacun", 15, 1455m, 19), ("Künefe", 2, 900m, 21), ("Lahmacun Acılı", 1, 100m, 19)], Rows(report.Total));
        Assert.Equal((9, 6), (report.Total.Products[0].PlatformQuantities[Trendyol], report.Total.Products[0].PlatformQuantities[Yemeksepeti]));

        Assert.Equal([Trendyol, Yemeksepeti], report.Platforms.Select(p => p.Platform!.Value));
        Assert.Equal([("Lahmacun", 9, 855m, 12), ("Künefe", 2, 900m, 21)], Rows(report.Platforms[0]));
        Assert.Equal([("LAHMACUN", 6, 600m, 19), ("Lahmacun Acılı", 1, 100m, 19)], Rows(report.Platforms[1]));

        foreach (var list in report.Platforms.Prepend(report.Total))
        {
            Assert.Equal(list.Quantity, list.Hours.Sum(h => h.Quantity));
            Assert.All(list.Products, p => Assert.Equal((p.Quantity, 24), (p.HourQuantities.Sum(), p.HourQuantities.Count)));
        }

        Assert.Equal((report.Total.Quantity, report.Total.Amount), (report.Platforms.Sum(p => p.Quantity), report.Platforms.Sum(p => p.Amount)));
    }

    [Fact]
    public void EachHourNamesItsBestSellers_AtMostThree_AndHoursWithoutSalesAreLeftOut()
    {
        var report = Build(Filter,
        [
            new(Trendyol, "A", 19, 1, 1m), new(Trendyol, "B", 19, 4, 1m), new(Trendyol, "C", 19, 2, 1m), new(Trendyol, "D", 19, 3, 1m),
            new(Trendyol, "A", 0, 9, 1m)
        ], ProductReport.MaxProducts);

        Assert.Equal([0, 19], report.Total.Hours.Select(h => h.Hour));
        Assert.Equal([new ProductReportHourTop("A", 9)], report.Total.Hours[0].Top);
        Assert.Equal((10, "B 4, D 3, C 2"), (report.Total.Hours[1].Quantity, string.Join(", ", report.Total.Hours[1].Top.Select(t => $"{t.Name} {t.Quantity}"))));
    }

    [Fact]
    public void MoreProductsThanTheLimit_AreSaid_AndTheBestSellersKept()
    {
        var report = Build(Filter, [new(Trendyol, "A", 1, 3, 1m), new(Trendyol, "B", 1, 2, 1m), new(Yemeksepeti, "C", 1, 1, 1m)], maxProducts: 2);

        Assert.True(report.IsLimited);
        Assert.Equal(["A", "B"], report.Total.Products.Select(p => p.Name));
        Assert.Equal(Trendyol, Assert.Single(report.Platforms).Platform);
    }

    [Fact]
    public void NothingSold_IsAnEmptyReport()
    {
        var report = Build(Filter, [], ProductReport.MaxProducts);

        Assert.Empty(report.Total.Products);
        Assert.Empty(report.Total.Hours);
        Assert.Empty(report.Platforms);
    }

    private static List<(string, int, decimal, int)> Rows(ProductReportList list) =>
        list.Products.Select(p => (p.Name, p.Quantity, p.Amount, p.BusiestHour)).ToList();
}
