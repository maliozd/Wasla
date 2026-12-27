using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.Application.Printing;

/// <summary>
/// The payment line's text on the receipt. Print Bridge prints the payload's <c>paymentMethod</c> as it comes, so the
/// server writes a meal card at the door (WAS-354) in words, in the receipt's language and as the order screens say it:
/// every Print Bridge version prints it. The other methods go as their enum names, as before.
/// </summary>
public static class ReceiptPaymentTexts
{
    /// <summary>By language: a card, a code, a mobile application, and a meal card whose brand or form is unknown.</summary>
    private static readonly IReadOnlyDictionary<string, (string Card, string Code, string Mobile, string Any)> MealCardAtTheDoor =
        new Dictionary<string, (string, string, string, string)>(StringComparer.Ordinal)
        {
            [ReceiptLanguageCodes.Turkish] = ("Kapıda {0} kartı", "Kapıda {0} kodu", "Kapıda {0} mobil", "Kapıda yemek kartı"),
            [ReceiptLanguageCodes.English] = ("{0} card at the door", "{0} code at the door", "{0} mobile at the door", "Meal card at the door"),
            [ReceiptLanguageCodes.Arabic] = ("بطاقة {0} عند الباب", "رمز {0} عند الباب", "تطبيق {0} عند الباب", "بطاقة طعام عند الباب"),
            [ReceiptLanguageCodes.Russian] = ("Карта {0} при получении", "Код {0} при получении", "Приложение {0} при получении", "Карта на питание при получении")
        };

    /// <summary>The payload's <c>paymentMethod</c>; null when the method is unknown, so the receipt has no payment line.</summary>
    public static string? For(PaymentMethod method, MealCardBrand? brand, MealCardForm? form, string? language)
    {
        if (method == PaymentMethod.Unknown)
            return null;
        if (method != PaymentMethod.MealCard)
            return method.ToString();

        var texts = MealCardAtTheDoor[ReceiptLanguageCodes.Normalize(language)];
        var text = form switch
        {
            MealCardForm.Card => texts.Card,
            MealCardForm.Code => texts.Code,
            MealCardForm.Mobile => texts.Mobile,
            _ => null
        };

        return text is null || brand is null ? texts.Any : string.Format(System.Globalization.CultureInfo.InvariantCulture, text, MealCardNames.Get(brand.Value));
    }
}
