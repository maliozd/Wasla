using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Orders;

/// <summary>The saved order settings.</summary>
public sealed record TenantOrderSettingsResult(
    bool AutoApproveNewOrders,
    bool AutoPrintReceiptOnAutoApprove,
    int ReceiptPrintCopyCount)
{
    /// <summary>How the restaurant's own order numbers run, as chosen (WAS-358).</summary>
    public OrderNumberingMode OrderNumbering { get; init; } = OrderNumberingMode.KeepCounting;

    /// <summary>When <see cref="OrderNumbering"/> starts to apply, while the change is still waiting; otherwise null.</summary>
    public DateTime? OrderNumberingChangesAtUtc { get; init; }

    /// <summary>The minutes sent to Trendyol GO with every accept (WAS-356): the chosen ones, otherwise the default.</summary>
    public int TrendyolGoPreparationMinutes { get; init; } = TrendyolGoPreparationTime.DefaultMinutes;
}

/// <summary>
/// The order settings to change. A setting left null is not written, so a page opened before somebody else changed it
/// cannot put its old value back.
/// </summary>
public sealed record UpdateTenantOrderSettingsCommand(
    bool? AutoApproveNewOrders = null,
    bool? AutoPrintReceiptOnAutoApprove = null,
    int? ReceiptPrintCopyCount = null,
    int? TrendyolGoPreparationMinutes = null);

public interface ITenantOrderSettingsService
{
    Task<TenantOrderSettingsResult> GetAsync(Guid tenantId, CancellationToken ct);
    Task<TenantOrderSettingsResult> UpdateAsync(Guid tenantId, UpdateTenantOrderSettingsCommand command, CancellationToken ct);

    /// <summary>
    /// Saves only how the order numbers run (WAS-358). The other settings are neither sent nor written, so a page opened
    /// before they were changed elsewhere cannot put its old values back; <see cref="UpdateAsync"/> in turn leaves the
    /// numbering alone.
    /// </summary>
    Task<TenantOrderSettingsResult> UpdateOrderNumberingAsync(Guid tenantId, OrderNumberingMode numbering, CancellationToken ct);
}
