using Wasla.Application.Abstractions.Setup;

namespace Wasla.Web.Models.Settings;

/// <summary>
/// The first paint of Order settings (WAS-301): the saved order-flow settings and what they do right now, so the switches,
/// their state words, the "sync is off" notice and the automatic receipt summary are right before any script runs. The
/// page scripts read the same settings again through their endpoints and save through them; this model decides nothing.
/// </summary>
public sealed class OrderSettingsPageViewModel
{
    public bool OrderSyncEnabled { get; init; }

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

    public static OrderSettingsPageViewModel From(TenantAutomationStatus status, bool canManageReceiptSettings) => new()
    {
        OrderSyncEnabled = status.OrderSyncConfigured,
        AutoApproveEnabled = status.AutoApproveConfigured,
        AutoApprovePendingSetup = status.AutoApprove == AutomationState.PendingSetup,
        AutoReceiptOnAccepted = status.AutoReceiptConfigured,
        AutoReceiptPendingSetup = status.AutoReceipt == AutomationState.PendingSetup,
        CanManageReceiptSettings = canManageReceiptSettings
    };
}
