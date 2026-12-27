namespace Wasla.Integrations.Platform;

/// <summary>
/// The meal card an order is paid with, as a provider client reads it from the platform's payload (WAS-354).
/// </summary>
/// <param name="Brand">Whose card or code it is.</param>
/// <param name="Form">What the customer shows at the door; null for an online payment, which needs nothing there, and when the platform does not say.</param>
public sealed record ProviderMealCard(ProviderMealCardBrand Brand, ProviderMealCardForm? Form = null);

/// <summary>
/// A meal card brand (WAS-354). Its members, names and numeric values mirror the Orders <c>MealCardBrand</c> exactly;
/// Orders converts at its boundary, and a parity test keeps them equal.
/// </summary>
public enum ProviderMealCardBrand
{
    /// <summary>Formerly Sodexo; Trendyol GO still sends <c>SODEXO</c>.</summary>
    Pluxee = 1,
    Multinet = 2,
    Edenred = 3,
    Setcard = 4,
    MetropolCard = 5,
    Tokenflex = 6,
    Paye = 7,
    IWallet = 8
}

/// <summary>How a meal card is used at the door (WAS-354). Mirrors the Orders <c>MealCardForm</c>.</summary>
public enum ProviderMealCardForm
{
    /// <summary>The card itself, on a terminal.</summary>
    Card = 1,

    /// <summary>A code the customer gives.</summary>
    Code = 2,

    /// <summary>The brand's mobile application.</summary>
    Mobile = 3
}
