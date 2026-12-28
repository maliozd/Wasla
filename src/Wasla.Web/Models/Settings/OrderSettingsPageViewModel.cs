using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Setup;
using Wasla.Domain.Enums;

namespace Wasla.Web.Models.Settings;

/// <summary>
/// The first paint of Order settings (WAS-301): the saved order-flow settings and what they do right now, so the switches,
/// their state words and the automatic receipt summary are right before any script runs. The
/// page scripts read the same settings again through their endpoints and save through them; this model decides nothing.
/// </summary>
public sealed class OrderSettingsPageViewModel
{
    public bool AutoApproveEnabled { get; init; }

    /// <summary>Auto Approve is on but does not run yet: the restaurant is still in setup.</summary>
    public bool AutoApprovePendingSetup { get; init; }

    /// <summary>Receipts are created automatically when an order is approved (otherwise only on demand).</summary>
    public bool AutoReceiptOnAccepted { get; init; }

    /// <summary>Automatic receipts are configured but do not run yet: the restaurant is still in setup.</summary>
    public bool AutoReceiptPendingSetup { get; init; }

    /// <summary>
    /// Whether the user may open Receipt and printer settings (the <c>CanManageTenantSettings</c> policy, Owner only).
    /// Everyone else reads who changes it instead of a link.
    /// </summary>
    public bool CanManageReceiptSettings { get; init; }

    /// <summary>How the restaurant's own order numbers run, as chosen (WAS-358).</summary>
    public OrderNumberingMode OrderNumbering { get; init; }

    /// <summary>When a changed numbering starts to apply, as a sentence; null while no change is waiting.</summary>
    public string? OrderNumberingPending { get; init; }

    public static OrderSettingsPageViewModel From(TenantOrderSettingsResult settings, string? orderNumberingPending, bool canManageReceiptSettings)
    {
        var automation = new TenantAutomationStatus(
            settings.OperationalMode, settings.AutoApproveNewOrders, settings.AutoPrintReceiptOnAutoApprove);
        return new()
        {
            AutoApproveEnabled = automation.AutoApproveConfigured,
            AutoApprovePendingSetup = automation.AutoApprove == AutomationState.PendingSetup,
            AutoReceiptOnAccepted = automation.AutoReceiptConfigured,
            AutoReceiptPendingSetup = automation.AutoReceipt == AutomationState.PendingSetup,
            OrderNumbering = settings.OrderNumbering,
            OrderNumberingPending = orderNumberingPending,
            CanManageReceiptSettings = canManageReceiptSettings
        };
    }
}
