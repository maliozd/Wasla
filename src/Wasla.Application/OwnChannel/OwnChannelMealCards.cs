using System.Globalization;
using Wasla.Domain.Enums;

namespace Wasla.Application.OwnChannel;

/// <summary>The meal cards a restaurant takes on its own order page, stored as their numbers.</summary>
public static class OwnChannelMealCards
{
    /// <summary>The brands a restaurant can tick, in the order they are shown: those whose logo the app has.</summary>
    public static readonly IReadOnlyList<MealCardBrand> Brands =
    [
        MealCardBrand.Multinet, MealCardBrand.Pluxee, MealCardBrand.Edenred, MealCardBrand.Setcard, MealCardBrand.MetropolCard, MealCardBrand.Paye
    ];

    /// <summary>Anything that is not one of <see cref="Brands"/> is left out.</summary>
    public static IReadOnlyList<MealCardBrand> Parse(string? text)
    {
        var numbers = (text ?? string.Empty).Split(',');
        return Brands.Where(brand => numbers.Contains(Number(brand))).ToList();
    }

    public static string Join(IEnumerable<MealCardBrand> brands) => string.Join(',', Brands.Where(brands.Contains).Select(Number));

    private static string Number(MealCardBrand brand) => ((int)brand).ToString(CultureInfo.InvariantCulture);
}
