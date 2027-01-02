using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Web.Models.OwnChannel;

namespace Wasla.Web.OwnChannel;

/// <summary>A typed product for the services.</summary>
public static class CatalogProductReader
{
    /// <summary>
    /// The most fields a product may have: each option sends four and each group five. ASP.NET Core's own limit, 1024, would
    /// refuse a product that <see cref="OwnChannelLimits"/> allows.
    /// </summary>
    public const int MaxFields = OwnChannelLimits.OptionGroups * (5 + 4 * OwnChannelLimits.OptionsPerGroup) + 20;

    /// <summary>An amount that cannot be read is an error at its field, never a price of zero.</summary>
    public static CatalogProductInput Read(Guid? id, CatalogProductForm form, IDictionary<string, string> errors, IStringLocalizer localizer)
    {
        if (!OwnChannelAmount.TryParse(form.Price, out var price))
            errors[nameof(form.Price)] = localizer.Text(CatalogProblem.PriceInvalid);

        // A group or an option that was opened and never written is no mistake. What is stored already is not dropped like that.
        foreach (var group in form.Groups)
            group.Options.RemoveAll(o => o.Id is null && string.IsNullOrWhiteSpace(o.Name) && string.IsNullOrWhiteSpace(o.ExtraPrice));
        form.Groups.RemoveAll(g => g.Id is null && g.Options.Count == 0 && string.IsNullOrWhiteSpace(g.Name));

        var groups = form.Groups.Select((group, g) => new CatalogOptionGroupInput(
            group.Id,
            group.Name,
            group.Min ?? -1,
            group.Max ?? -1,
            group.Options.Select((option, o) =>
            {
                if (!OwnChannelAmount.TryParseOrZero(option.ExtraPrice, out var extra))
                    errors[OwnChannelProductViewModel.OptionKey(g, o)] = localizer.Text(CatalogProblem.OptionInvalid);
                return new CatalogOptionInput(option.Id, option.Name, extra);
            }).ToList())).ToList();

        return new CatalogProductInput(id, form.Version, form.CategoryId ?? Guid.Empty, form.Name, form.Description, price, groups);
    }
}
