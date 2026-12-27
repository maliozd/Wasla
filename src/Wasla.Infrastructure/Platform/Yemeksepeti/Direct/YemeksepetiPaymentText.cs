using System.Text;
using Wasla.Integrations.Platform;

namespace Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

/// <summary>
/// Reads <c>payment.type</c> of a dispatched order (WAS-378). The contract calls it free text that "may change" and lists
/// no value, so the meal card words here are Wasla's guess: no real Yemeksepeti meal card order has been seen.
/// </summary>
/// <param name="Method">How the order is paid; Unknown when no word of the text says it.</param>
/// <param name="MealCard">The card, when the text names exactly one known brand.</param>
/// <param name="IsRecognised">False when the text holds a word Wasla does not know, so it should be looked at.</param>
internal sealed record YemeksepetiPaymentText(ProviderPaymentMethod Method, ProviderMealCard? MealCard, bool IsRecognised)
{
    /// <summary>Folded whole words, in the order they must follow each other. "ticket" alone is no brand.</summary>
    private static readonly (string[] Words, ProviderMealCardBrand Brand)[] Brands =
    [
        (["multinet"], ProviderMealCardBrand.Multinet),
        (["pluxee"], ProviderMealCardBrand.Pluxee),
        (["sodexo"], ProviderMealCardBrand.Pluxee),
        (["edenred"], ProviderMealCardBrand.Edenred),
        (["ticket", "restaurant"], ProviderMealCardBrand.Edenred),
        (["ticket", "restoran"], ProviderMealCardBrand.Edenred),
        (["setcard"], ProviderMealCardBrand.Setcard),
        (["set", "card"], ProviderMealCardBrand.Setcard),
        (["metropol"], ProviderMealCardBrand.MetropolCard),
        (["metropolcard"], ProviderMealCardBrand.MetropolCard),
        (["payekart"], ProviderMealCardBrand.Paye),
        (["paye"], ProviderMealCardBrand.Paye),
        (["tokenflex"], ProviderMealCardBrand.Tokenflex),
        (["iwallet"], ProviderMealCardBrand.IWallet)
    ];

    /// <summary>The other words a payment text may hold without telling Wasla anything new.</summary>
    private static readonly HashSet<string> OtherWords = new(StringComparer.Ordinal)
    {
        "kapida", "ödeme", "ödemesi", "ile", "ve", "veya", "kredi", "banka", "nakit", "online", "yemek",
        "payment", "pay", "paid", "at", "on", "the", "door", "delivery", "with", "by", "and", "or", "credit", "debit", "bank", "cash", "meal"
    };

    /// <param name="type">The text as the platform sent it.</param>
    /// <param name="paid">Whether <c>payment.status</c> says that the order is paid: then it was paid online.</param>
    public static YemeksepetiPaymentText Read(string? type, bool paid)
    {
        var words = Words(type);
        var rest = new List<string>(words);
        var brands = new HashSet<ProviderMealCardBrand>();
        foreach (var (name, brand) in Brands)
        {
            // The brand's own words say nothing about the form: "Setcard" is no card yet, "Setcard Kartı" is.
            for (var at = IndexOf(rest, name); at >= 0; at = IndexOf(rest, name))
            {
                rest.RemoveRange(at, name.Length);
                brands.Add(brand);
            }
        }

        var forms = rest.Select(Form).OfType<ProviderMealCardForm>().Distinct().ToList();
        // Two brands or two forms are a choice the text leaves open: Wasla then names none.
        var card = brands.Count == 1 ? new ProviderMealCard(brands.Single(), !paid && forms.Count == 1 ? forms[0] : null) : null;
        var isMealCard = brands.Count > 0
            || (rest.Any(w => w is "yemek" or "meal") && forms.Count > 0)
            || rest.Any(IsMealCardWord);

        var method = paid ? ProviderPaymentMethod.OnlinePayment
            : isMealCard ? ProviderPaymentMethod.MealCard
            : OtherMethod(rest);
        var known = rest.All(w => OtherWords.Contains(w) || Form(w) is not null || IsMealCardWord(w));
        return new YemeksepetiPaymentText(method, card, known && (words.Count == 0 || method != ProviderPaymentMethod.Unknown));
    }

    /// <summary>The clear words Wasla read before meal cards, also inside a longer word ("Banka/Kredi Kartıyla").</summary>
    private static ProviderPaymentMethod OtherMethod(List<string> words)
    {
        bool Has(string part) => words.Any(w => w.Contains(part, StringComparison.Ordinal));
        if (Has("cash") || Has("nakit"))
            return ProviderPaymentMethod.Cash;
        if (Has("card") || Has("kart"))
            return ProviderPaymentMethod.CreditCard;
        return Has("online") ? ProviderPaymentMethod.OnlinePayment : ProviderPaymentMethod.Unknown;
    }

    private static ProviderMealCardForm? Form(string word) => word switch
    {
        "kart" or "karti" or "kartla" or "kartiyla" or "card" or "cards" => ProviderMealCardForm.Card,
        "kod" or "kodu" or "kodla" or "koduyla" or "code" => ProviderMealCardForm.Code,
        "mobil" or "mobile" => ProviderMealCardForm.Mobile,
        _ => null
    };

    private static bool IsMealCardWord(string word) => word is "yemekkarti" or "mealcard";

    private static int IndexOf(List<string> words, string[] name)
    {
        for (var at = 0; at + name.Length <= words.Count; at++)
        {
            if (words.Skip(at).Take(name.Length).SequenceEqual(name))
                return at;
        }

        return -1;
    }

    /// <summary>
    /// The text's words in lower case. I, İ, ı and i are one letter here, because the text can be Turkish or English in
    /// either case ("MULTİNET", "MULTINET", "KARTI").
    /// </summary>
    private static List<string> Words(string? text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (var c in text ?? string.Empty)
        {
            // The dot of a decomposed "i̇" belongs to its letter.
            if (c == '\u0307')
                continue;
            if (char.IsLetterOrDigit(c))
                word.Append(c is 'I' or 'İ' or 'ı' ? 'i' : char.ToLowerInvariant(c));
            else
                End();
        }

        End();
        return words;

        void End()
        {
            if (word.Length > 0)
                words.Add(word.ToString());
            word.Clear();
        }
    }
}
