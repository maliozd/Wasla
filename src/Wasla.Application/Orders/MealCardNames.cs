using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>
/// The names of the meal card brands (WAS-354) as the brands write them, the same in every language, on the screens and on
/// the receipt.
/// </summary>
public static class MealCardNames
{
    public static string Get(MealCardBrand brand) => brand switch
    {
        MealCardBrand.Pluxee => "Pluxee",
        MealCardBrand.Multinet => "Multinet",
        MealCardBrand.Edenred => "Edenred",
        MealCardBrand.Setcard => "Setcard",
        MealCardBrand.MetropolCard => "MetropolCard",
        MealCardBrand.Tokenflex => "Tokenflex",
        MealCardBrand.Paye => "Paye",
        MealCardBrand.IWallet => "iWallet",
        _ => brand.ToString()
    };
}
