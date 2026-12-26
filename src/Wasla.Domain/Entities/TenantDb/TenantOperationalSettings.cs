using Wasla.Domain.Common;
using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.TenantDb;

/// <summary>
/// Per-tenant operational settings stored in the tenant database (singleton row).
/// When the row does not exist, services return safe defaults (auto-approve off). There is no order intake setting:
/// a connected platform always delivers its orders (WAS-343).
/// </summary>
public sealed class TenantOperationalSettings : BaseEntity
{
    public bool AutoApproveNewOrders { get; set; }

    public bool AutoPrintReceiptOnAutoApprove { get; set; }

    public int ReceiptPrintCopyCount { get; set; } = 1;

    /// <summary>
    /// JSON-serialized receipt template/content settings.
    /// </summary>
    public string? ReceiptTemplateSettingsJson { get; set; }

    /// <summary>
    /// When set, the tenant has dismissed the initial setup guidance.
    /// This is not operational readiness and is not cleared when a platform later disconnects.
    /// </summary>
    public DateTime? SetupGuidanceCompletedAtUtc { get; set; }

    /// <summary>
    /// Setup until the first user completes or skips guided setup, then Live. A missing row is Live, and so is a row
    /// created lazily for an existing tenant; only provisioning (and the Development tenant reset) writes Setup.
    /// </summary>
    public TenantOperationalMode OperationalMode { get; set; } = TenantOperationalMode.Live;

    /// <summary>
    /// How the restaurant chose its own order numbers to run (WAS-358). A new choice applies from
    /// <see cref="OrderNumberingChangesAtUtc"/>; until then <see cref="OrderNumberingUntilChange"/> does.
    /// </summary>
    public OrderNumberingMode OrderNumbering { get; set; } = OrderNumberingMode.KeepCounting;

    /// <summary>What applied when <see cref="OrderNumbering"/> was last changed.</summary>
    public OrderNumberingMode OrderNumberingUntilChange { get; set; } = OrderNumberingMode.KeepCounting;

    /// <summary>The 05:00 (Turkey time) at which the last change applies; null when the choice was never changed.</summary>
    public DateTime? OrderNumberingChangesAtUtc { get; set; }
}

