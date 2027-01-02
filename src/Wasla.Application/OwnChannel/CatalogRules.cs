using Wasla.Application.Abstractions.OwnChannel;

namespace Wasla.Application.OwnChannel;

/// <summary>
/// What a category and a product of the own channel's menu may be (<see cref="OwnChannelLimits"/>). <see cref="ICatalogService"/>
/// stores by these rules, and a list that is still under review (WAS-425) is held to them as well.
/// </summary>
public static class CatalogRules
{
    public static CatalogProblem? CategoryProblem(string? name) => NameProblem(name, OwnChannelLimits.CategoryName);

    public static CatalogProblem? ProductProblem(CatalogProductInput input)
    {
        if (NameProblem(input.Name, OwnChannelLimits.ProductName) is { } nameProblem)
            return nameProblem;
        if (input.Description?.Trim().Length > OwnChannelLimits.ProductDescription)
            return CatalogProblem.DescriptionTooLong;
        if (input.Price is not > 0m || !IsAmount(input.Price.Value))
            return CatalogProblem.PriceInvalid;
        if (input.OptionGroups.Count > OwnChannelLimits.OptionGroups)
            return CatalogProblem.TooMany;

        foreach (var group in input.OptionGroups)
        {
            if (NameProblem(group.Name, OwnChannelLimits.OptionName) is not null || group.Options.Count == 0)
                return CatalogProblem.OptionGroupInvalid;
            if (group.Options.Count > OwnChannelLimits.OptionsPerGroup)
                return CatalogProblem.TooMany;
            if (group.Options.Any(o => NameProblem(o.Name, OwnChannelLimits.OptionName) is not null || !IsAmount(o.ExtraPrice ?? 0m)))
                return CatalogProblem.OptionInvalid;
            // A customer must be able to fulfil the rule with the options there are.
            if (group.MinChoices < 0 || group.MaxChoices < 1 || group.MinChoices > group.MaxChoices || group.MaxChoices > group.Options.Count)
                return CatalogProblem.ChoiceRuleInvalid;
        }

        return null;
    }

    public static bool IsAmount(decimal amount) =>
        amount is >= 0m and <= OwnChannelLimits.MaxPrice && decimal.Round(amount, 2) == amount;

    private static CatalogProblem? NameProblem(string? name, int maxLength) =>
        string.IsNullOrWhiteSpace(name) ? CatalogProblem.NameRequired
        : name.Trim().Length > maxLength ? CatalogProblem.NameTooLong
        : null;
}
