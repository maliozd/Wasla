namespace Wasla.Domain.Enums;

/// <summary>
/// The meal card an order is paid with (WAS-354), stored on <c>Order.MealCardBrand</c>. Null there means the order is not
/// paid with one, or the platform named none Wasla knows. Numbers are stored and never reused.
/// </summary>
public enum MealCardBrand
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
