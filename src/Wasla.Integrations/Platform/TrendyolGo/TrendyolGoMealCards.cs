namespace Wasla.Integrations.Platform.TrendyolGo;

/// <summary>
/// Trendyol GO's meal card payment types (WAS-354). Get Order Packages lists the on-delivery ones, read again on
/// 2026-12-27; <c>SODEXO</c> is Pluxee there too. For an online payment it names no <c>mealCard.cardSourceType</c> value;
/// the Stage test-order request gives <c>PLUXEE</c>, <c>MULTINET</c> and <c>EDENRED</c> as examples, so the brand names
/// alone are accepted. Any other value is null, never a guess.
/// </summary>
internal static class TrendyolGoMealCards
{
    private static readonly Dictionary<string, ProviderMealCard> OnDeliveryTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SODEXO_CARD"] = new(ProviderMealCardBrand.Pluxee, ProviderMealCardForm.Card),
        ["SODEXO_CODE"] = new(ProviderMealCardBrand.Pluxee, ProviderMealCardForm.Code),
        ["MULTINET_CARD"] = new(ProviderMealCardBrand.Multinet, ProviderMealCardForm.Card),
        ["MULTINET_CODE"] = new(ProviderMealCardBrand.Multinet, ProviderMealCardForm.Code),
        ["EDENRED_CARD"] = new(ProviderMealCardBrand.Edenred, ProviderMealCardForm.Card),
        ["EDENRED_CODE"] = new(ProviderMealCardBrand.Edenred, ProviderMealCardForm.Code),
        ["SETCARD_CARD"] = new(ProviderMealCardBrand.Setcard, ProviderMealCardForm.Card),
        ["SETCARD_CODE"] = new(ProviderMealCardBrand.Setcard, ProviderMealCardForm.Code),
        ["METROPOL_CARD"] = new(ProviderMealCardBrand.MetropolCard, ProviderMealCardForm.Card),
        ["METROPOL_CODE"] = new(ProviderMealCardBrand.MetropolCard, ProviderMealCardForm.Code),
        ["TOKENFLEX_MOBILE"] = new(ProviderMealCardBrand.Tokenflex, ProviderMealCardForm.Mobile),
        ["TOKENFLEX_CODE"] = new(ProviderMealCardBrand.Tokenflex, ProviderMealCardForm.Code),
        ["PAYEKART_CARD"] = new(ProviderMealCardBrand.Paye, ProviderMealCardForm.Card),
        ["PAYEKART_CODE"] = new(ProviderMealCardBrand.Paye, ProviderMealCardForm.Code),
        ["IWALLET_CODE"] = new(ProviderMealCardBrand.IWallet, ProviderMealCardForm.Code)
    };

    private static readonly Dictionary<string, ProviderMealCard> OnlineSources = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PLUXEE"] = new(ProviderMealCardBrand.Pluxee),
        ["SODEXO"] = new(ProviderMealCardBrand.Pluxee),
        ["MULTINET"] = new(ProviderMealCardBrand.Multinet),
        ["EDENRED"] = new(ProviderMealCardBrand.Edenred),
        ["SETCARD"] = new(ProviderMealCardBrand.Setcard),
        ["METROPOL"] = new(ProviderMealCardBrand.MetropolCard),
        ["TOKENFLEX"] = new(ProviderMealCardBrand.Tokenflex),
        ["PAYEKART"] = new(ProviderMealCardBrand.Paye),
        ["IWALLET"] = new(ProviderMealCardBrand.IWallet)
    };

    /// <summary>The card of a <c>payment.onDelivery.paymentType</c>.</summary>
    public static ProviderMealCard? OnDelivery(string type) => OnDeliveryTypes.GetValueOrDefault(type);

    /// <summary>The card of a <c>payment.mealCard.cardSourceType</c>.</summary>
    public static ProviderMealCard? Online(string source) => OnlineSources.GetValueOrDefault(source);
}
