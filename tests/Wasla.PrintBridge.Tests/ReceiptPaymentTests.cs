using System.Text.Json.Nodes;
using Wasla.Application.Printing;
using Wasla.Domain.Enums;
using Wasla.PrintBridge.Printing;

namespace Wasla.PrintBridge.Tests;

/// <summary>
/// The payment line of the text receipt (WAS-354). Print Bridge prints the payload's <c>paymentMethod</c> as it comes: the
/// server writes a meal card in words (<see cref="ReceiptPaymentTexts"/>) and the other methods as before. Synthetic payloads.
/// </summary>
public sealed class ReceiptPaymentTests
{
    private const int LineWidth = 32;

    /// <summary>A payload from before meal cards, and one from a server that knows them.</summary>
    [Theory]
    [InlineData("Cash", "Ödeme: Cash")]
    [InlineData("CreditCard", "Ödeme: CreditCard")]
    [InlineData("OnlinePayment", "Ödeme: OnlinePayment")]
    [InlineData("Kapıda Multinet kartı", "Ödeme: Kapıda Multinet kartı")]
    [InlineData("Kapıda MetropolCard kartı", "Ödeme: Kapıda MetropolCard kartı")]
    public void ThePaymentLine_StandsUnderTheTotal_AsTheServerWroteIt(string paymentMethod, string line)
    {
        var lines = Lines(paymentMethod, "tr");

        Assert.Equal(line, lines[Array.IndexOf(lines, "TOPLAM: 145.00") + 1]);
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

    [Fact]
    public void ItsSettingHidesTheLine_AndAPayloadWithoutAMethodHasNone()
    {
        Assert.DoesNotContain(Lines("Kapıda Multinet kartı", "tr", show: false), l => l.Contains("Ödeme", StringComparison.Ordinal));
        Assert.DoesNotContain(Lines(null, "tr"), l => l.Contains("Ödeme", StringComparison.Ordinal));
    }

    private static string[] Lines(string? paymentMethod, string language, bool show = true)
    {
        var payload = new JsonObject
        {
            ["tenantDisplayName"] = "Deneme Restoran",
            ["platform"] = "TrendyolYemek",
            ["externalOrderCode"] = "9876543210",
            ["subtotal"] = 145.0m,
            ["totalAmount"] = 145.0m,
            ["paymentMethod"] = paymentMethod,
            ["template"] = new JsonObject { ["showPaymentMethod"] = show, ["language"] = language },
            ["items"] = new JsonArray { new JsonObject { ["productName"] = "Deneme Menü", ["quantity"] = 1, ["unitPrice"] = 145.0m, ["lineTotal"] = 145.0m } }
        };
        return new ReceiptFormatter().Format(payload.ToJsonString(), normalizeTurkishChars: false).Split(Environment.NewLine);
    }
}
