using System.Text.Json.Nodes;
using Wasla.Application.Printing;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.PrintBridge.Printing;

namespace Wasla.PrintBridge.Tests;

/// <summary>
/// The delivery fee's place (WAS-355) and the payment line of the text receipt (WAS-354). Print Bridge prints the payload's <c>paymentMethod</c> as it comes: the
/// server writes every method in words (<see cref="ReceiptPaymentTexts"/>, WAS-377). Synthetic payloads.
/// </summary>
public sealed class ReceiptPaymentTests
{
    private const int LineWidth = 32;

    /// <summary>A receipt stored before WAS-377, with an enum name, and one the server wrote in words.</summary>
    [Theory]
    [InlineData("Cash", "Ödeme: Cash")]
    [InlineData("CreditCard", "Ödeme: CreditCard")]
    [InlineData("OnlinePayment", "Ödeme: OnlinePayment")]
    [InlineData("Nakit", "Ödeme: Nakit")]
    [InlineData("Online Ödeme (Tokenflex)", "Ödeme: Online Ödeme (Tokenflex)")]
    [InlineData("Kapıda Multinet kartı", "Ödeme: Kapıda Multinet kartı")]
    [InlineData("Kapıda MetropolCard kartı", "Ödeme: Kapıda MetropolCard kartı")]
    public void ThePaymentLine_StandsUnderTheTotal_AsTheServerWroteIt(string paymentMethod, string line)
    {
        var lines = Lines(paymentMethod, "tr");

        Assert.Equal(line, lines[Array.IndexOf(lines, "TOPLAM: 145.00") + 1]);
    }

    /// <summary>In the total: above it, as before. Not in the total: below it, and it says so.</summary>
    [Theory]
    [InlineData("tr", "Teslimat: 15.99", "Teslimat (toplam dışı): 15.99")]
    [InlineData("en", "Delivery: 15.99", "Delivery (not in total): 15.99")]
    [InlineData("ar", "رسوم التوصيل: 15.99", "التوصيل (خارج الإجمالي): 15.99")]
    [InlineData("ru", "Доставка: 15.99", "Доставка (вне итога): 15.99")]
    public void ADeliveryFeeTheTotalDoesNotContain_StandsBelowIt(string language, string inTotal, string outside)
    {
        var total = ReceiptLabelLocalizer.GetLabel(language, ReceiptLabelLocalizer.Total) + ": 145.00";

        var above = Lines("Cash", language, fee: ("deliveryFee", 15.99m));
        Assert.Equal(inTotal, above[Array.IndexOf(above, total) - 1]);

        var below = Lines("Cash", language, fee: ("deliveryFeeOutsideTotal", 15.99m));
        Assert.Equal(outside, below[Array.IndexOf(below, total) + 1]);
        Assert.EndsWith(": Cash", below[Array.IndexOf(below, total) + 2], StringComparison.Ordinal);
        Assert.DoesNotContain(inTotal, below);
        Assert.All(below, l => Assert.True(l.Length <= LineWidth, l));
    }

    /// <summary>An amount too long for the line stands on the next one, whole.</summary>
    [Fact]
    public void ALargeFee_IsNotCut_AndTheFeesSettingHidesIt()
    {
        var lines = Lines("Cash", "en", fee: ("deliveryFeeOutsideTotal", 12345.67m));
        Assert.Equal("12345.67", lines[Array.FindIndex(lines, l => l.StartsWith("Delivery (not in total)", StringComparison.Ordinal)) + 1]);

        Assert.DoesNotContain(Lines("Cash", "tr", fee: ("deliveryFeeOutsideTotal", 15.99m), showFee: false), l => l.Contains("15.99", StringComparison.Ordinal));
    }

    /// <summary>Longer than the paper in some languages: wrapped, never cut.</summary>
    [Theory]
    [InlineData("tr")]
    [InlineData("en")]
    [InlineData("ar")]
    [InlineData("ru")]
    public void EveryMealCardText_IsPrintedWhole_AndNoWiderThanThePaper(string language)
    {
        var label = ReceiptLabelLocalizer.GetLabel(language, ReceiptLabelLocalizer.Payment) + ":";
        foreach (var brand in Enum.GetValues<MealCardBrand>())
        {
            foreach (var form in Enum.GetValues<MealCardForm>())
            {
                var text = ReceiptPaymentTexts.For(PaymentMethod.MealCard, brand, form, language)!;

                var lines = Lines(text, language);

                var first = Array.FindIndex(lines, l => l.StartsWith(label, StringComparison.Ordinal));
                Assert.Equal($"{label} {text}", string.Join(' ', lines[first..].TakeWhile(l => l.Length > 0)));
                Assert.All(lines, l => Assert.True(l.Length <= LineWidth, l));
            }
        }
    }

    /// <summary>WAS-410: the cash and the change under the payment. The text receipt breaks its lines elsewhere, but no amount.</summary>
    [Theory]
    [InlineData("tr", "₺1.500,00", "₺1.355,00")]
    [InlineData("en", "₺1,500.00", "₺1,355.00")]
    [InlineData("ar", "₺1,500.00", "₺1,355.00")]
    [InlineData("ru", "₺1\u00A0500,00", "₺1\u00A0355,00")]
    public void TheCashAndTheChange_ArePrintedWhole(string language, string given, string change)
    {
        var text = ReceiptPaymentTexts.For(
            new Order { PaymentMethod = PaymentMethod.Cash, PaymentStatus = PaymentStatus.Pending, TotalAmount = 145m, CashGiven = 1500m }, language)!;

        var lines = Lines(text, language);

        var printed = string.Join(' ', lines).ReplaceLineEndings(" ");
        Assert.Contains(text.ReplaceLineEndings(" "), printed, StringComparison.Ordinal);
        Assert.Contains(given, printed, StringComparison.Ordinal);
        Assert.Contains(change, printed, StringComparison.Ordinal);
    }

    [Fact]
    public void ItsSettingHidesTheLine_AndAPayloadWithoutAMethodHasNone()
    {
        Assert.DoesNotContain(Lines("Kapıda Multinet kartı", "tr", show: false), l => l.Contains("Ödeme", StringComparison.Ordinal));
        Assert.DoesNotContain(Lines(null, "tr"), l => l.Contains("Ödeme", StringComparison.Ordinal));
    }

    private static string[] Lines(string? paymentMethod, string language, bool show = true, (string Name, decimal Amount)? fee = null, bool showFee = true)
    {
        var payload = new JsonObject
        {
            ["tenantDisplayName"] = "Deneme Restoran",
            ["platform"] = "TrendyolYemek",
            ["externalOrderCode"] = "9876543210",
            ["subtotal"] = 145.0m,
            ["totalAmount"] = 145.0m,
            ["paymentMethod"] = paymentMethod,
            ["template"] = new JsonObject { ["showPaymentMethod"] = show, ["showDeliveryFee"] = showFee, ["language"] = language },
            ["items"] = new JsonArray { new JsonObject { ["productName"] = "Deneme Menü", ["quantity"] = 1, ["unitPrice"] = 145.0m, ["lineTotal"] = 145.0m } }
        };
        if (fee is { } stated)
            payload[stated.Name] = stated.Amount;
        return new ReceiptFormatter().Format(payload.ToJsonString(), normalizeTurkishChars: false).Split(Environment.NewLine);
    }
}
