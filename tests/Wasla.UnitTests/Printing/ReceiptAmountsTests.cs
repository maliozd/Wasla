using System.Globalization;
using Wasla.Application.Printing;
using Wasla.Web.Ui;

namespace Wasla.UnitTests.Printing;

/// <summary>Amounts of the drawn receipt (WAS-332): lira first, separated as Wasla Web separates them in that language.</summary>
public sealed class ReceiptAmountsTests
{
    [Theory]
    [InlineData("tr", "684.90", "₺684,90")]
    [InlineData("tr", "1886.5", "₺1.886,50")]
    [InlineData("tr", "1234567.89", "₺1.234.567,89")]
    [InlineData("tr", "-50", "\u2212₺50,00")]
    [InlineData("tr", "0.005", "₺0,01")]
    [InlineData("en", "1886.5", "₺1,886.50")]
    [InlineData("ru", "1886.5", "₺1\u00A0886,50")]
    [InlineData("ar", "1886.5", "₺1,886.50")]
    [InlineData("ar", "-50", "\u2212₺50.00")]
    [InlineData("de", "1886.5", "₺1.886,50")]
    [InlineData(null, "1886.5", "₺1.886,50")]
    public void AnAmount_IsWrittenInTheReceiptsLanguage_WhateverTheComputersCulture(string? language, string amount, string expected)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            foreach (var computer in new[] { "tr-TR", "en-US", "ar-SA" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(computer);
                Assert.Equal(expected, ReceiptAmounts.InLira(language, decimal.Parse(amount, CultureInfo.InvariantCulture)));
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData("tr", "tr-TR")]
    [InlineData("en", "en-US")]
    public void AnAmount_ReadsAsInWaslaWeb(string language, string culture) =>
        Assert.Equal(OrderUiHelper.FormatMoney(1234567.5m, CultureInfo.GetCultureInfo(culture)), ReceiptAmounts.InLira(language, 1234567.5m));
}
