using Wasla.Domain.Entities.TenantDb;

namespace Wasla.Application.OwnChannel;

/// <summary>A line of the cart as the customer's browser sends it: what and how many, never a price.</summary>
public sealed record OwnChannelCartLine(Guid ProductId, int Quantity, IReadOnlyList<Guid>? OptionIds, string? Note);

/// <param name="UnitPrice">One unit with its options.</param>
public sealed record OwnChannelPricedLine(
    CatalogProduct Product,
    int Quantity,
    IReadOnlyList<CatalogOption> Options,
    decimal UnitPrice,
    string? Note)
{
    public decimal Total => UnitPrice * Quantity;
}

/// <summary>
/// Prices a cart from the catalog as it is now. The browser's own prices are only compared with the result, so a changed
/// or invented price never reaches an order.
/// </summary>
public static class OwnChannelCart
{
    /// <summary>
    /// The priced lines, or null when a line cannot be sold as it was chosen: the product or an option is gone, hidden or
    /// sold out, a choice is missing or too many, or a quantity is out of range. The customer then sees the current menu.
    /// </summary>
    public static IReadOnlyList<OwnChannelPricedLine>? Price(IReadOnlyCollection<CatalogProduct> products, IReadOnlyList<OwnChannelCartLine>? lines)
    {
        if (lines is null || lines.Count is 0 or > OwnChannelLimits.OrderLines)
            return null;

        var byId = products.Where(p => !p.IsHidden && !p.IsSoldOut).ToDictionary(p => p.Id);
        var priced = new List<OwnChannelPricedLine>(lines.Count);
        foreach (var line in lines)
        {
            if (line is null
                || line.Quantity is < 1 or > OwnChannelLimits.QuantityPerLine
                || !byId.TryGetValue(line.ProductId, out var product)
                || Choose(product, line.OptionIds ?? []) is not { } options)
                return null;

            var note = string.IsNullOrWhiteSpace(line.Note) ? null : line.Note.Trim();
            if (note?.Length > OwnChannelLimits.LineNote)
                return null;

            priced.Add(new OwnChannelPricedLine(product, line.Quantity, options, product.Price + options.Sum(o => o.ExtraPrice), note));
        }

        return priced;
    }

    /// <summary>The chosen options in the menu's order, or null when they break a group's rule or are not the product's.</summary>
    private static List<CatalogOption>? Choose(CatalogProduct product, IReadOnlyList<Guid> optionIds)
    {
        var wanted = optionIds.ToHashSet();
        if (wanted.Count != optionIds.Count)
            return null;

        var chosen = new List<CatalogOption>(wanted.Count);
        foreach (var group in product.OptionGroups.OrderBy(g => g.Sequence))
        {
            var fromGroup = group.Options.Where(o => wanted.Contains(o.Id)).OrderBy(o => o.Sequence).ToList();
            if (fromGroup.Count < group.MinChoices || fromGroup.Count > group.MaxChoices)
                return null;
            chosen.AddRange(fromGroup);
        }

        return chosen.Count == wanted.Count ? chosen : null;
    }
}
