namespace Wasla.Domain.Entities.TenantDb;

/// <summary>
/// The last order number given in one sequence of <see cref="Order.WaslaOrderNumber"/> (WAS-358). Kept apart from the
/// orders, so deleting an order never frees its number. Row 0 belongs to the sequence that never restarts and also holds
/// the highest number the restaurant has ever had; every other row is one numbering day.
/// </summary>
public class OrderNumberCounter
{
    /// <summary>0 for counting on, otherwise the numbering day as yyyyMMdd.</summary>
    public int Sequence { get; set; }

    public int LastNumber { get; set; }
}
