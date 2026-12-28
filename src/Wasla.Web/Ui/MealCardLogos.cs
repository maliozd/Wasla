using Wasla.Domain.Enums;

namespace Wasla.Web.Ui;

/// <summary>A meal card brand's logo and the size it is shown at, in CSS pixels.</summary>
public sealed record MealCardLogo(string Path, int Width, int Height);

/// <summary>
/// The logos that stand for a meal card brand's name on the order screens (WAS-380). Each file comes from the brand's own
/// site; where from and when is in docs/frontend/design-system.md. The receipt and the Api keep the words.
/// </summary>
public static class MealCardLogos
{
    /// <summary>Null for a brand that publishes no SVG logo (Tokenflex, iWallet): the screens then write its name.</summary>
    public static MealCardLogo? Get(MealCardBrand brand) => brand switch
    {
        // A wordmark is 18 px high; the two nearly square logos need 26 px for their letters to be read.
        MealCardBrand.Pluxee => new("~/images/meal-cards/pluxee.svg", 63, 18),
        MealCardBrand.Multinet => new("~/images/meal-cards/multinet.svg", 69, 18),
        MealCardBrand.Edenred => new("~/images/meal-cards/edenred.svg", 43, 26),
        MealCardBrand.Setcard => new("~/images/meal-cards/setcard.svg", 60, 18),
        MealCardBrand.MetropolCard => new("~/images/meal-cards/metropolcard.svg", 64, 18),
        MealCardBrand.Paye => new("~/images/meal-cards/paye.svg", 44, 26),
        _ => null
    };
}
