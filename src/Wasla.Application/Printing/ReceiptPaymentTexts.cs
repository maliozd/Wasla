using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.Application.Printing;

/// <summary>
/// The payment line's text on the receipt. Print Bridge prints the payload's <c>paymentMethod</c> as it comes, so the
/// server writes it in words, in the receipt's language and as the order screens say it (<c>PaymentMethod.*</c> in the Web
/// resources): every Print Bridge version prints it (WAS-354, WAS-377).
/// </summary>
public static class ReceiptPaymentTexts
{
    /// <summary>By language: a card, a code, a mobile application, a brand whose form is unknown, and a meal card whose brand is unknown.</summary>
    private static readonly IReadOnlyDictionary<string, (string Card, string Code, string Mobile, string Brand, string Any)> MealCardAtTheDoor =
        new Dictionary<string, (string, string, string, string, string)>(StringComparer.Ordinal)
        {
            [ReceiptLanguageCodes.Turkish] = ("Kapıda {0} kartı", "Kapıda {0} kodu", "Kapıda {0} mobil", "Kapıda {0}", "Kapıda yemek kartı"),
            [ReceiptLanguageCodes.English] = ("{0} card at the door", "{0} code at the door", "{0} mobile at the door", "{0} at the door", "Meal card at the door"),
            [ReceiptLanguageCodes.Arabic] = ("بطاقة {0} عند الباب", "رمز {0} عند الباب", "تطبيق {0} عند الباب", "{0} عند الباب", "بطاقة طعام عند الباب"),
            [ReceiptLanguageCodes.Russian] = ("Карта {0} при получении", "Код {0} при получении", "Приложение {0} при получении", "{0} при получении", "Карта на питание при получении")
        };

    /// <summary>By language; <c>OnlineBrand</c> when the platform named the meal card that paid online.</summary>
    private static readonly IReadOnlyDictionary<string, (string Cash, string CreditCard, string Online, string OnlineBrand)> OtherMethods =
        new Dictionary<string, (string, string, string, string)>(StringComparer.Ordinal)
        {
            [ReceiptLanguageCodes.Turkish] = ("Nakit", "Kredi Kartı", "Online Ödeme", "Online Ödeme ({0})"),
            [ReceiptLanguageCodes.English] = ("Cash", "Credit Card", "Online Payment", "Online Payment ({0})"),
            [ReceiptLanguageCodes.Arabic] = ("نقداً", "بطاقة ائتمان", "دفع إلكتروني", "دفع إلكتروني ({0})"),
            [ReceiptLanguageCodes.Russian] = ("Наличные", "Кредитная карта", "Онлайн оплата", "Онлайн оплата ({0})")
        };

    /// <summary>The payload's <c>paymentMethod</c>; null when the method is unknown, so the receipt has no payment line.</summary>
    public static string? For(PaymentMethod method, MealCardBrand? brand, MealCardForm? form, string? language)
    {
        var code = ReceiptLanguageCodes.Normalize(language);
        return method switch
        {
            PaymentMethod.Cash => OtherMethods[code].Cash,
            PaymentMethod.CreditCard => OtherMethods[code].CreditCard,
            PaymentMethod.OnlinePayment => WithBrand(OtherMethods[code].OnlineBrand, brand) ?? OtherMethods[code].Online,
            PaymentMethod.MealCard => AtTheDoor(MealCardAtTheDoor[code], brand, form),
            _ => null
        };
    }

    private static string AtTheDoor((string Card, string Code, string Mobile, string Brand, string Any) texts, MealCardBrand? brand, MealCardForm? form) =>
        WithBrand(form switch
        {
            MealCardForm.Card => texts.Card,
            MealCardForm.Code => texts.Code,
            MealCardForm.Mobile => texts.Mobile,
            _ => texts.Brand
        }, brand) ?? texts.Any;

    private static string? WithBrand(string text, MealCardBrand? brand) =>
        brand is null ? null : string.Format(System.Globalization.CultureInfo.InvariantCulture, text, MealCardNames.Get(brand.Value));
}
