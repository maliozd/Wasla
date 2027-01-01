using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Web.Models.OwnChannel;

namespace Wasla.Web.OwnChannel;

/// <summary>
/// Where the product form shows a refusal. The service names the problem and not the group or option it found it in, so the
/// entries it can be about are looked up here; the decision stays the service's. A problem with no such entry is shown at
/// the heading of the options.
/// </summary>
public static class CatalogProblemPlace
{
    public static void Add(Dictionary<string, string> errors, CatalogProductForm form, CatalogProblem problem, string text)
    {
        var fields = Fields(form, problem).ToList();
        foreach (var field in fields.Count > 0 ? fields : [nameof(form.Groups)])
            errors[field] = text;
    }

    private static IEnumerable<string> Fields(CatalogProductForm form, CatalogProblem problem) => problem switch
    {
        CatalogProblem.NameRequired or CatalogProblem.NameTooLong => [nameof(form.Name)],
        CatalogProblem.DescriptionTooLong => [nameof(form.Description)],
        CatalogProblem.PriceInvalid => [nameof(form.Price)],
        CatalogProblem.NotFound => [nameof(form.CategoryId)],
        CatalogProblem.OptionGroupInvalid => Groups(form, g => IsBadName(g.Name) || g.Options.Count == 0),
        CatalogProblem.ChoiceRuleInvalid => Groups(form, g => g.Min is not >= 0 || g.Max is not >= 1 || g.Min > g.Max || g.Max > g.Options.Count),
        CatalogProblem.OptionInvalid => form.Groups.SelectMany((g, i) => g.Options
            .Select((o, j) => (Option: o, Key: OwnChannelProductViewModel.OptionKey(i, j)))
            .Where(x => IsBadName(x.Option.Name))
            .Select(x => x.Key)),
        _ when form.Groups.Count == 0 => [string.Empty],
        _ => []
    };

    private static IEnumerable<string> Groups(CatalogProductForm form, Func<CatalogOptionGroupForm, bool> isBad) =>
        form.Groups.Select((g, i) => (Group: g, Key: OwnChannelProductViewModel.GroupKey(i))).Where(x => isBad(x.Group)).Select(x => x.Key);

    private static bool IsBadName(string? name) => string.IsNullOrWhiteSpace(name) || name.Trim().Length > OwnChannelLimits.OptionName;
}
