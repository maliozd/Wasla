using System.Globalization;
using Wasla.UnitTests.Web;
using Wasla.Web.PlatformManagement;

namespace Wasla.UnitTests.PlatformManagement;

/// <summary>
/// WAS-295: the price typed in the price dialog is read in the page's language. Only the language's decimal separator is
/// a decimal point, never a group separator, so one text never means two prices in two languages.
/// </summary>
public sealed class PlatformPriceInputTests
{
    [Theory]
    [InlineData("tr-TR", "261,50", "261.50")]
    [InlineData("tr-TR", "261", "261")]
    [InlineData("tr-TR", " ₺261,5 ", "261.5")]
    [InlineData("tr-TR", "0,01", "0.01")]
    [InlineData("en-US", "261.50", "261.50")]
    [InlineData("en-US", "₺154.90", "154.90")]
    [InlineData("ru-RU", "261,50", "261.50")]
    [InlineData("ar-SA", "261٫50", "261.50")]
    [InlineData("ar-SA", "261.50", "261.50")]
    [InlineData("ar-SA", "٢٦١٫٥٠", "261.50")]
    [InlineData("ar-SA", "۲۶۱٫۵", "261.5")]
    public void APriceInThePagesLanguage_IsRead(string culture, string text, string expected)
    {
        Assert.True(PlatformPriceInput.TryParse(text, PageCulture.Of(culture), out var price));
        Assert.Equal(decimal.Parse(expected, CultureInfo.InvariantCulture), price);
    }

    [Theory]
    [InlineData("tr-TR", "261.50")]
    [InlineData("tr-TR", "1.234,50")]
    [InlineData("en-US", "261,50")]
    [InlineData("en-US", "1,234.50")]
    [InlineData("ru-RU", "1 234,50")]
    [InlineData("ar-SA", "1٬234٫50")]
    [InlineData("ar-SA", "1,234.50")]
    [InlineData("ar-SA", "261,50")]
    [InlineData("tr-TR", "")]
    [InlineData("tr-TR", "   ")]
    [InlineData("tr-TR", "-1")]
    [InlineData("tr-TR", "1e3")]
    [InlineData("tr-TR", "12,")]
    [InlineData("tr-TR", ",5")]
    [InlineData("tr-TR", "on iki")]
    [InlineData("tr-TR", "12,50 TL")]
    public void TextThatIsNotAPriceThere_IsRefused(string culture, string text)
    {
        Assert.False(PlatformPriceInput.TryParse(text, PageCulture.Of(culture), out _));
    }

    [Fact]
    public void TooLongAText_IsRefused() =>
        Assert.False(PlatformPriceInput.TryParse(new string('1', 33), CultureInfo.GetCultureInfo("en-US"), out _));

    [Theory]
    [InlineData("tr-TR", "154,90")]
    [InlineData("en-US", "154.90")]
    [InlineData("ru-RU", "154,90")]
    [InlineData("ar-SA", "154.90")]
    public void APrice_IsShownAsTheFieldReadsIt(string culture, string expected)
    {
        var shown = PlatformPriceInput.Format(154.9m, PageCulture.Of(culture));

        Assert.Equal(expected, shown);
        Assert.True(PlatformPriceInput.TryParse(shown, PageCulture.Of(culture), out var back));
        Assert.Equal(154.9m, back);
    }
}
