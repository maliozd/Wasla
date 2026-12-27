using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Reports;
using Wasla.Application.Time;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;
using Wasla.Web.Models.Reports;
using static Wasla.Infrastructure.Services.ProductReportService;

namespace Wasla.UnitTests.Reports;

/// <summary>The product report's lists built from known groups (WAS-198); the query runs in <see cref="ProductReportSqlServerTests"/>.</summary>
public sealed class ProductReportTests
{
    private const FoodPlatform Trendyol = FoodPlatform.TrendyolYemek;
    private const FoodPlatform Yemeksepeti = FoodPlatform.Yemeksepeti;

    private static OrderReportFilter FilterOf(string? platform = null) => OrderReportFilters.Resolve(
        "yesterday", null, null, platform, new DateTime(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc), TimeZoneHelper.ResolveTurkeyTimeZone()).Filter!;

    private static readonly OrderReportFilter Filter = FilterOf();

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
    public void OverAllPlatforms_OneNameIsOneProduct_AndItsPlatformsAddUp()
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
        // The best selling spelling names the product: 9 "Lahmacun" against 6 "LAHMACUN".
        Assert.Equal([("Lahmacun", 15, 1455m), ("Künefe", 2, 900m), ("Lahmacun Acılı", 1, 100m)], Rows(report));
        Assert.Equal([new(Yemeksepeti, 6, 600m), new(Trendyol, 9, 855m)], report.Products[0].Platforms);
        Assert.Equal([new(Trendyol, 2, 900m)], report.Products[1].Platforms);
        Assert.All(report.Products, p => Assert.Equal((p.Quantity, p.Amount), (p.Platforms.Sum(s => s.Quantity), p.Platforms.Sum(s => s.Amount))));
        Assert.Equal((18, 2455m, 18), (report.Quantity, report.Amount, report.Hours.Sum(h => h.Quantity)));
        Assert.Equal("Lahmacun 10, Lahmacun Acılı 1", Top(report.Hours.Single(h => h.Hour == 19)));
    }

    [Fact]
    public void OnePlatform_KeepsItsNamesExactly()
    {
        var report = Build(FilterOf("Yemeksepeti"), [new(Yemeksepeti, "LAHMACUN", 19, 6, 600m), new(Yemeksepeti, "Lahmacun", 19, 1, 100m)], ProductReport.MaxProducts);

        Assert.Equal([("LAHMACUN", 6, 600m), ("Lahmacun", 1, 100m)], Rows(report));
        Assert.Equal("LAHMACUN 6, Lahmacun 1", Top(Assert.Single(report.Hours)));
    }

    [Fact]
    public void EachHourNamesItsBestSellers_AtMostFive_AndHoursWithoutSalesAreLeftOut()
    {
        var report = Build(Filter,
        [
            new(Trendyol, "A", 19, 1, 1m), new(Trendyol, "B", 19, 4, 1m), new(Trendyol, "C", 19, 2, 1m), new(Trendyol, "D", 19, 3, 1m),
            new(Trendyol, "E", 19, 6, 1m), new(Yemeksepeti, "F", 19, 5, 1m), new(Trendyol, "A", 0, 9, 1m)
        ], ProductReport.MaxProducts);

        Assert.Equal([(0, 9, "A 9"), (19, 21, "E 6, F 5, B 4, D 3, C 2")], report.Hours.Select(h => (h.Hour, h.Quantity, Top(h))));
    }

    [Fact]
    public void MoreProductsThanTheLimit_AreSaid_AndTheBestSellersKept()
    {
        var report = Build(Filter, [new(Trendyol, "A", 1, 3, 1m), new(Trendyol, "B", 1, 2, 1m), new(Yemeksepeti, "C", 1, 1, 1m)], maxProducts: 2);

        Assert.True(report.IsLimited);
        Assert.Equal(["A", "B"], report.Products.Select(p => p.Name));
    }

    [Fact]
    public void NothingSold_IsAnEmptyReport()
    {
        var report = Build(Filter, [], ProductReport.MaxProducts);

        Assert.Empty(report.Products);
        Assert.Empty(report.Hours);
    }

    /// <summary>The hour chart starts after the longest quiet stretch, so midnight stands beside the evening it belongs to.</summary>
    [Theory]
    [InlineData("0,9,12,13,19,23", "9,12,13,19,23,0")]
    [InlineData("11,12,19", "11,12,19")]
    [InlineData("19", "19")]
    [InlineData("0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23", "0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23")]
    public void TheHourChart_StartsWithTheBusinessDay(string hours, string expected) =>
        Assert.Equal(expected, string.Join(',', ReportPresenter.BusinessDay(hours.Split(',').Select(h => new ProductReportHour(int.Parse(h), 1, [])).ToList()).Select(h => h.Hour)));

    /// <summary>A bar is as long as its share of the longest one, its parts are in one order everywhere, and no platform borrows another's colour.</summary>
    [Fact]
    public void AProductBar_IsScaledToTheLongest_AndDividedInAFixedOrder()
    {
        var bar = ReportPresenter.ProductBar(new("X", 10, 300m, [new(Yemeksepeti, 4, 200m), new((FoodPlatform)99, 1, 0m), new(Trendyol, 5, 100m)]), 40, 600m);

        Assert.Equal((25d, 50d), (bar.QuantityPercent, bar.AmountPercent!.Value));
        Assert.Equal([(Trendyol, 5d, 100d), (Yemeksepeti, 4d, 200d), ((FoodPlatform)99, 1d, 0d)], bar.Parts.Select(p => (p.Platform, p.Quantity, p.Amount!.Value)));
        Assert.Equal(3, bar.Parts.Select(p => ReportPresenter.PlatformSeries(p.Platform)).Distinct().Count());
    }

    private static List<(string, int, decimal)> Rows(ProductReport report) => report.Products.Select(p => (p.Name, p.Quantity, p.Amount)).ToList();

    private static string Top(ProductReportHour hour) => string.Join(", ", hour.Top.Select(t => $"{t.Name} {t.Quantity}"));
}
