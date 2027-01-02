using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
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

    /// <summary>The same for a pickup order, which has no door.</summary>
    private static readonly IReadOnlyDictionary<string, (string Card, string Code, string Mobile, string Brand, string Any)> MealCardAtPickup =
        new Dictionary<string, (string, string, string, string, string)>(StringComparer.Ordinal)
        {
            [ReceiptLanguageCodes.Turkish] = ("{0} kartı", "{0} kodu", "{0} mobil", "{0}", "Yemek kartı"),
            [ReceiptLanguageCodes.English] = ("{0} card", "{0} code", "{0} mobile", "{0}", "Meal card"),
            [ReceiptLanguageCodes.Arabic] = ("بطاقة {0}", "رمز {0}", "تطبيق {0}", "{0}", "بطاقة طعام"),
            [ReceiptLanguageCodes.Russian] = ("Карта {0}", "Код {0}", "Приложение {0}", "{0}", "Карта на питание")
        };

    /// <summary>
    /// By language, money still to be collected (<see cref="OrderPaymentWording"/>). Each fits the 32 characters at which a
    /// Print Bridge from before WAS-354 cuts the line, label included.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, (string CashAtTheDoor, string CardAtTheDoor, string CardAtPickup)> ToCollect =
        new Dictionary<string, (string, string, string)>(StringComparer.Ordinal)
        {
            [ReceiptLanguageCodes.Turkish] = ("Kapıda nakit", "Kapıda kredi/banka kartı", "Kredi/banka kartı"),
            [ReceiptLanguageCodes.English] = ("Cash at the door", "Card at the door", "Credit/debit card"),
            [ReceiptLanguageCodes.Arabic] = ("نقداً عند الباب", "بطاقة بنكية عند الباب", "بطاقة بنكية"),
            [ReceiptLanguageCodes.Russian] = ("Наличные при получении", "Карта при получении", "Банковская карта")
        };

    /// <summary>
    /// By language, the lines under cash whose customer said what they will hand over (WAS-410). A Print Bridge from before
    /// WAS-354 cuts the payment text after 32 characters; the words in front of the amount are long enough that it then
    /// prints no amount instead of half of one.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, (string Given, string Change)> Cash =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            [ReceiptLanguageCodes.Turkish] = ("Müşterinin vereceği: {0}", "Para üstü: {0}"),
            [ReceiptLanguageCodes.English] = ("The customer gives: {0}", "Change: {0}"),
            [ReceiptLanguageCodes.Arabic] = ("المبلغ الذي سيدفعه: {0}", "الباقي له: {0}"),
            [ReceiptLanguageCodes.Russian] = ("Клиент заплатит: {0}", "Сдача: {0}")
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
    public static string? For(Order order, string? language)
    {
        var method = For(
            order.PaymentMethod,
            order.MealCardBrand,
            order.MealCardForm,
            language,
            OrderPaymentWordings.For(order.PaymentMethod, order.PaymentStatus, order.FulfillmentMode));
        decimal? total = order.ItemRemovalState == OrderItemRemovalState.AmountsUnknown ? null : order.TotalAmount;
        if (CashHandover.For(order.PaymentMethod, order.PaymentStatus, order.CashGiven, total) is not { } cash)
            return method;

        var texts = Cash[ReceiptLanguageCodes.Normalize(language)];
        return string.Join('\n', method, WithAmount(texts.Given, cash.Given), WithAmount(texts.Change, cash.Change));

        string WithAmount(string text, decimal amount) =>
            string.Format(System.Globalization.CultureInfo.InvariantCulture, text, ReceiptAmounts.InLira(language, amount));
    }

    public static string? For(
        PaymentMethod method,
        MealCardBrand? brand,
        MealCardForm? form,
        string? language,
        OrderPaymentWording wording = OrderPaymentWording.AsMethod)
    {
        var code = ReceiptLanguageCodes.Normalize(language);
        return (method, wording) switch
        {
            (PaymentMethod.Cash, OrderPaymentWording.AtTheDoor) => ToCollect[code].CashAtTheDoor,
            (PaymentMethod.CreditCard, OrderPaymentWording.AtTheDoor) => ToCollect[code].CardAtTheDoor,
            (PaymentMethod.CreditCard, OrderPaymentWording.AtPickup) => ToCollect[code].CardAtPickup,
            (PaymentMethod.MealCard, OrderPaymentWording.AtPickup) => MealCard(MealCardAtPickup[code], brand, form),
            (PaymentMethod.Cash, _) => OtherMethods[code].Cash,
            (PaymentMethod.CreditCard, _) => OtherMethods[code].CreditCard,
            (PaymentMethod.OnlinePayment, _) => WithBrand(OtherMethods[code].OnlineBrand, brand) ?? OtherMethods[code].Online,
            (PaymentMethod.MealCard, _) => MealCard(MealCardAtTheDoor[code], brand, form),
            _ => null
        };
    }

    private static string MealCard((string Card, string Code, string Mobile, string Brand, string Any) texts, MealCardBrand? brand, MealCardForm? form) =>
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
