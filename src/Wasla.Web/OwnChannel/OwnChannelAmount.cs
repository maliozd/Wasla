using System.Globalization;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Web.PlatformManagement;
using Wasla.Web.Ui;

namespace Wasla.Web.OwnChannel;

/// <summary>
/// An amount the restaurant types for its own order page. Comma and point both mean the decimal separator in every language,
/// so "129,90" and "129.90" are the same price. At most two digits may follow it: "1.250" could be meant as 1,250 or as
/// 1.25, so it is refused instead of guessed. An amount above <see cref="OwnChannelLimits.MaxPrice"/> is refused here as
/// well, where its field is known; the service checks it again.
/// </summary>
public static class OwnChannelAmount
{
    private static readonly HashSet<char> Separators = [',', '.', '٫'];

    public static bool TryParse(string? text, out decimal amount) =>
        PlatformPriceInput.TryParse(text, Separators, out amount) && amount.Scale <= 2 && amount <= OwnChannelLimits.MaxPrice;

    /// <summary>The same, with an empty field as zero.</summary>
    public static bool TryParseOrZero(string? text, out decimal amount)
    {
        amount = 0m;
        return string.IsNullOrWhiteSpace(text) || TryParse(text, out amount);
    }

    /// <summary>An amount as the field shows it: two decimals in the page's language, no group separator.</summary>
    public static string Format(decimal amount) => PlatformPriceInput.Format(amount, CultureInfo.CurrentCulture);
}

/// <summary>The sentences for what the own channel refused or misses, with their limits filled in.</summary>
public static class OwnChannelTexts
{
    private const decimal ExampleAmount = 129.90m;

    /// <summary>Today's opening hours at the top of the order page.</summary>
    public static string TodayText(this IStringLocalizer localizer, OwnChannelDayHours? today) => today switch
    {
        null => localizer["OwnChannel.Store.Today.Closed"].Value,
        _ when today.Opens == today.Closes => localizer["OwnChannel.Store.Today.AllDay"].Value,
        _ => localizer["OwnChannel.Store.Today", $"{today.Opens:t} – {today.Closes:t}"].Value
    };

    public static string Text(this IStringLocalizer localizer, OwnChannelProblem problem) => problem switch
    {
        OwnChannelProblem.DeliveryAreasTooMany => localizer[$"OwnChannel.Problem.{problem}", OwnChannelLimits.DeliveryAreas, OwnChannelLimits.DeliveryAreaName].Value,
        OwnChannelProblem.PickupAddressTooLong => localizer[$"OwnChannel.Problem.{problem}", OwnChannelLimits.PickupAddress].Value,
        OwnChannelProblem.DeliveryAmountInvalid => localizer[$"OwnChannel.Problem.{problem}", OrderUiHelper.FormatMoney(OwnChannelLimits.MaxPrice), OwnChannelAmount.Format(ExampleAmount)].Value,
        _ => localizer[$"OwnChannel.Problem.{problem}"].Value
    };

    public static string Text(this IStringLocalizer localizer, CatalogProblem problem) => problem switch
    {
        CatalogProblem.PriceInvalid or CatalogProblem.OptionInvalid =>
            localizer[$"OwnChannel.Catalog.Problem.{problem}", OrderUiHelper.FormatMoney(OwnChannelLimits.MaxPrice), OwnChannelAmount.Format(ExampleAmount)].Value,
        CatalogProblem.DescriptionTooLong => localizer[$"OwnChannel.Catalog.Problem.{problem}", OwnChannelLimits.ProductDescription].Value,
        CatalogProblem.TooMany => localizer[
            $"OwnChannel.Catalog.Problem.{problem}",
            OwnChannelLimits.Categories, OwnChannelLimits.Products, OwnChannelLimits.OptionGroups, OwnChannelLimits.OptionsPerGroup].Value,
        _ => localizer[$"OwnChannel.Catalog.Problem.{problem}"].Value
    };

    public static string Text(this IStringLocalizer localizer, ProductPhotoProblem problem) => problem == ProductPhotoProblem.ProductGone
        ? localizer.Text(CatalogProblem.NotFound)
        : localizer[$"OwnChannel.Photo.Problem.{problem}", ProductPhotoRules.RestaurantMegabytes].Value;
}
