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
    /// Live for every tenant, a new one included; a missing row is Live too. Setup is only what an earlier release
    /// stored for a tenant that had not finished guided setup yet (see <see cref="TenantOperationalMode"/>).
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

    /// <summary>
    /// The average preparation time sent to Trendyol GO with every accept, in minutes (WAS-356); null when the restaurant
    /// chose none, and then the default is sent.
    /// </summary>
    public int? TrendyolGoPreparationMinutes { get; set; }
}

