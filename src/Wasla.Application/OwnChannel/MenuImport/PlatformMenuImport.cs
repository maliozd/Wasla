using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Enums;

namespace Wasla.Application.OwnChannel.MenuImport;

/// <summary>
/// A platform's menu as a list for the own channel (WAS-425). It changes nothing it was not told: what the platform did not
/// report stays missing, and the review screen asks for it.
/// </summary>
public static class PlatformMenuImport
{
    /// <summary>The list, or null when the menu holds more than <see cref="MenuImportLimits"/> allows.</summary>
    public static MenuImportList? ToList(PlatformMenuOverview menu, MenuImportSource source, Guid id)
    {
        var described = menu.OptionGroups.ToDictionary(g => g.Id, StringComparer.Ordinal);
        var groups = new List<MenuImportGroup>();
        var groupPlaces = new Dictionary<string, int>(StringComparer.Ordinal);

        // Only the groups a product offers are on the list, each once. One that the menu does not describe is shown without a
        // name and options, for the restaurant to leave out or to fill.
        int GroupPlace(string groupId)
        {
            if (!groupPlaces.TryGetValue(groupId, out var place))
            {
                groupPlaces[groupId] = place = groups.Count;
                groups.Add(described.TryGetValue(groupId, out var group) ? Group(group) : new MenuImportGroup(string.Empty, null, null, []));
            }

            return place;
        }

        var categories = new List<MenuImportCategory>();
        var products = new List<MenuImportProduct>();
        void AddCategory(string name, IReadOnlyList<PlatformMenuProductOverview> entries, bool inSection, bool offSale)
        {
            if (entries.Count == 0)
                return;
            foreach (var entry in entries)
                products.Add(Product(entry, categories.Count, entry.OptionGroupIds.Distinct(StringComparer.Ordinal).Select(GroupPlace).ToList(), inSection, offSale));
            categories.Add(new MenuImportCategory(name.Trim()));
        }

        foreach (var section in menu.Sections)
            AddCategory(section.Name, section.Products, inSection: true, section.IsOffSale);
        // Trendyol GO's options are products too, and the ones it sells only as an option are in no section.
        AddCategory(string.Empty, menu.UnsectionedProducts, inSection: false, offSale: false);

        // A product that several sections list is an entry in each of them.
        return products.Count > MenuImportLimits.Products || groups.Sum(g => g.Options.Count) > MenuImportLimits.Options
            ? null
            : new MenuImportList(id, source, menu.ReadAt, categories, products, groups, []);
    }

    private static MenuImportProduct Product(PlatformMenuProductOverview entry, int category, IReadOnlyList<int> groups, bool inSection, bool sectionOffSale)
    {
        var onlyAnOption = !inSection && entry.IsOption;
        var offSale = sectionOffSale || entry.Status == PlatformTargetStatus.Passive;
        return new MenuImportProduct(category, entry.Name.Trim(), entry.Description?.Trim(), new MenuImportAmount(entry.Price), offSale, groups)
        {
            Add = !onlyAnOption,
            Note = onlyAnOption ? MenuImportNote.OnlyAnOption
                : offSale ? MenuImportNote.NotOnSale
                : entry.Status == PlatformTargetStatus.Active ? MenuImportNote.None
                : MenuImportNote.SaleStatusUnknown
        };
    }

    private static MenuImportGroup Group(PlatformMenuOptionGroupOverview group)
    {
        var offSale = group.Status == PlatformTargetStatus.Passive;
        return MenuImportRules.LowerMaximum(new MenuImportGroup(
            group.Name.Trim(),
            group.Min,
            group.Max,
            group.Options.Select(o => new MenuImportOption(o.Name.Trim(), new MenuImportAmount(o.Price))
            {
                // The own channel has no sold-out option, so one that is off sale is left out unless the restaurant wants it.
                Add = o.Status != PlatformTargetStatus.Passive,
                Note = o.Status switch
                {
                    PlatformTargetStatus.Passive => MenuImportNote.NotOnSale,
                    PlatformTargetStatus.Active => MenuImportNote.None,
                    _ => MenuImportNote.SaleStatusUnknown
                }
            }).ToList())
        {
            Add = !offSale,
            // The platform documents no status for a group, so a missing one means nothing.
            Note = offSale ? MenuImportNote.NotOnSale : MenuImportNote.None
        });
    }
}
