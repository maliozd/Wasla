using System.Globalization;
using Wasla.UnitTests.Reports;
using Wasla.Web.Models.Orders;

namespace Wasla.UnitTests.Web;

/// <summary>WAS-406: the confirm dialog's hint names the setting that stops the question, as the settings show it.</summary>
public sealed class OrderConfirmHintTests
{
    [Theory]
    [InlineData("tr-TR", "Onayla ve Hazır için önce sor")]
    [InlineData("en-US", "Ask before Approve and Mark ready")]
    [InlineData("ar-SA", "اسأل قبل القبول وقبل وضع الطلب كجاهز")]
    [InlineData("ru-RU", "Спрашивать перед «Утвердить» и «Отметить готовность»")]
    public void TheHint_NamesTheSetting(string culture, string setting)
    {
        var before = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        try
        {
            var hint = OrderWindowMessages.ConfirmHint(ReportExportFixtures.Localizer);

            Assert.Contains(setting, hint, StringComparison.Ordinal);
            Assert.Equal(ReportExportFixtures.Localizer["Orders.ActionPreference.Label"].Value, setting);
            // Every page that opens the dialog says the same.
            Assert.Equal(hint, OrderWindowMessages.For(ReportExportFixtures.Localizer)["ordersConfirmHint"]);
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }
}
