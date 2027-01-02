namespace Wasla.Application.Abstractions.Setup;

/// <summary>Whether an automation runs. Numbers are the names' order only; the names travel to the browser.</summary>
public enum AutomationState
{
    Off = 0,
    Active = 1
}

/// <summary>
/// The tenant's saved automation settings, read from the tenant's settings row: automatic approval and automatic receipts
/// run when they are on. Order intake is not a setting: a connected platform always delivers its orders (WAS-343).
/// </summary>
public sealed record TenantAutomationStatus(bool AutoApproveConfigured, bool AutoReceiptConfigured)
{
    /// <summary>A tenant without a settings row: no automatic approval or receipts.</summary>
    public static TenantAutomationStatus WithoutSettings { get; } = new(false, false);

    /// <summary>
    /// The restaurant has an own order page that is not public (WAS-410). Read with the settings, so that the Live Screen's poll asks
    /// whether the page was stopped only for such a restaurant.
    /// </summary>
    public bool OwnPageIsOff { get; init; }

    public AutomationState AutoApprove => State(AutoApproveConfigured);

    public AutomationState AutoReceipt => State(AutoReceiptConfigured);

    private static AutomationState State(bool on) => on ? AutomationState.Active : AutomationState.Off;
}
