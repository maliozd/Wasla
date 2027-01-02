using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Setup;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;
using Wasla.Web.Models.Plans;

namespace Wasla.Web.Models.Settings;

/// <summary>
/// The first paint of Order settings (WAS-301): the saved order-flow settings and what they do right now, so the switches,
/// their state words and the automatic receipt summary are right before any script runs. The
/// page scripts read the same settings again through their endpoints and save through them; this model decides nothing.
/// </summary>
public sealed class OrderSettingsPageViewModel
{
    /// <summary>The saved setting. Without the package (<see cref="AutoApprovalOffer"/>) it stays saved and has no effect.</summary>
    public bool AutoApproveEnabled { get; init; }

    /// <summary>Set for a business whose package has no automatic approval: the row says so in place of its switch.</summary>
    public PackageOfferModel? AutoApprovalOffer { get; init; }

    /// <summary>Receipts are created automatically when an order is approved (otherwise only on demand).</summary>
    public bool AutoReceiptOnAccepted { get; init; }

    /// <summary>
    /// Whether the user may open Receipt and printer settings (the <c>CanManageTenantSettings</c> policy, Owner only).
    /// Everyone else reads who changes it instead of a link.
    /// </summary>
    public bool CanManageReceiptSettings { get; init; }

    /// <summary>How the restaurant's own order numbers run, as chosen (WAS-358).</summary>
    public OrderNumberingMode OrderNumbering { get; init; }

    /// <summary>When a changed numbering starts to apply, as a sentence; null while no change is waiting.</summary>
    public string? OrderNumberingPending { get; init; }

    /// <summary>
    /// The minutes sent to Trendyol GO with every accept (WAS-356), the default included; null without a Trendyol GO
    /// connection, and then the page has no row for it.
    /// </summary>
    public int? TrendyolGoPreparationMinutes { get; init; }

    /// <summary>The list offers steps of five minutes, and the value in use when it is another one.</summary>
    public IEnumerable<int> PreparationMinuteChoices =>
        Enumerable.Range(TrendyolGoPreparationTime.MinMinutes, TrendyolGoPreparationTime.MaxMinutes - TrendyolGoPreparationTime.MinMinutes + 1)
            .Where(minutes => minutes % 5 == 0)
            .Union(TrendyolGoPreparationMinutes is { } current ? [current] : [])
            .Order();

    public static OrderSettingsPageViewModel From(
        TenantOrderSettingsResult settings, string? orderNumberingPending, bool canManageReceiptSettings, bool hasTrendyolGo,
        PackageOfferModel? autoApprovalOffer)
    {
        return new()
        {
            AutoApproveEnabled = settings.AutoApproveNewOrders,
            AutoApprovalOffer = autoApprovalOffer,
            AutoReceiptOnAccepted = settings.AutoPrintReceiptOnAutoApprove,
            OrderNumbering = settings.OrderNumbering,
            OrderNumberingPending = orderNumberingPending,
            CanManageReceiptSettings = canManageReceiptSettings,
            TrendyolGoPreparationMinutes = hasTrendyolGo ? settings.TrendyolGoPreparationMinutes : null
        };
    }
}
