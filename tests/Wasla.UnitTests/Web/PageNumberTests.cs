using System.Globalization;
using Wasla.Web.Models.Reports;
using Wasla.Web.Ui;

namespace Wasla.UnitTests.Web;

/// <summary>
/// Numbers the server writes on a page: Latin digits in every language, and in Arabic "," for thousands and "." for decimals
/// (owner's decision). The browser's side is <c>wasla-locale.test.js</c>.
/// </summary>
public sealed class PageNumberTests
{
    private static readonly DateTime Evening = new(2027, 1, 2, 20, 23, 0);

    [Fact]
    public void ArabicNumbers_HaveLatinDigitsAndSeparators()
    {
        In("ar-SA", () =>
        {
            Assert.Equal("1,080.00\u00A0₺", OrderUiHelper.FormatMoney(1080m).Replace(' ', '\u00A0'));
            Assert.Equal("1,080.00", OrderUiHelper.FormatAmount(1080m));
            Assert.Equal("1,250", ReportFormat.Count(1250));
            Assert.Equal("1,080\u00A0₺", ReportFormat.WholeMoney(1080m).Replace(' ', '\u00A0'));
            Assert.Equal("12.5%", Visible(ReportFormat.Percent(0.125m)));
            Assert.Equal("-12.5%", Visible(ReportFormat.SignedPercent(-0.125m)));
            Assert.Equal("-1,250", Visible(ReportFormat.SignedCount(-1250)));
            Assert.Equal("-1,250.5", Visible((-1250.5m).ToString("N1", CultureInfo.CurrentCulture)));
            Assert.Equal("3.4", ReportFormat.Average(3.4m));
        });
    }

    /// <summary>The sign keeps its side of the number inside Arabic text only with the marks around it.</summary>
    [Fact]
    public void ArabicSigns_KeepTheirSideOfTheNumber()
    {
        In("ar-SA", () =>
        {
            Assert.Equal("12.5\u200E%\u200E", ReportFormat.Percent(0.125m));
            Assert.Equal("\u200E-1,250", ReportFormat.SignedCount(-1250));
        });
    }

    [Fact]
    public void ArabicDates_StayGregorian_WithTheArabicWords()
    {
        In("ar-SA", () =>
        {
            Assert.Equal("8:23 م", ReportFormat.Time(Evening));
            Assert.Equal("2 يناير 2027", ReportFormat.DayWithYear(DateOnly.FromDateTime(Evening)));
            Assert.Contains("2027", Evening.ToString("g", CultureInfo.CurrentCulture), StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("tr-TR", "₺1.080,50", "1.250", "%12,5", "-1.250", "20:23")]
    [InlineData("en-US", "₺1,080.50", "1,250", "12.5%", "-1,250", "8:23 PM")]
    [InlineData("ru-RU", "1\u00A0080,50\u00A0₺", "1\u00A0250", "12,5\u00A0%", "-1\u00A0250", "20:23")]
    public void TheOtherLanguages_WriteNumbersTheirOwnWay(string culture, string money, string count, string percent, string negative, string time)
    {
        In(culture, () =>
        {
            Assert.Equal(money, OrderUiHelper.FormatMoney(1080.5m).Replace(' ', '\u00A0'));
            Assert.Equal(count, ReportFormat.Count(1250));
            Assert.Equal(percent, ReportFormat.Percent(0.125m)!.Replace(' ', '\u00A0'));
            Assert.Equal(negative, ReportFormat.SignedCount(-1250));
            Assert.Equal(time, ReportFormat.Time(Evening).Replace('\u202F', ' '));
        });

        // Nothing of the language's own number format is replaced.
        var (own, page) = (CultureInfo.GetCultureInfo(culture).NumberFormat, PageCulture.Of(culture).NumberFormat);
        Assert.Equal(
            (own.NumberDecimalSeparator, own.NumberGroupSeparator, own.CurrencyDecimalSeparator, own.CurrencyGroupSeparator, own.PercentSymbol, own.NegativeSign),
            (page.NumberDecimalSeparator, page.NumberGroupSeparator, page.CurrencyDecimalSeparator, page.CurrencyGroupSeparator, page.PercentSymbol, page.NegativeSign));
    }

    private static string Visible(string text) => text.Replace("\u200E", string.Empty, StringComparison.Ordinal);

    private static void In(string culture, Action check)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = PageCulture.Of(culture);
        try
        {
            check();
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}
