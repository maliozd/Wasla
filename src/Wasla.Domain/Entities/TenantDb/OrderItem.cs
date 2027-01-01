using Wasla.Domain.Common;
using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.TenantDb;

public class OrderItem : BaseEntity
{
    public Guid OrderId { get; set; }
    public Order? Order { get; set; }

    public string ProductName { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal TotalPrice { get; set; }
    public string? Notes { get; set; }

    /// <summary>
    /// What the customer wants when the restaurant does not have this item, as the platform sent it (Yemeksepeti
    /// <c>itemUnavailabilityHandling</c>). Information for the operator only. Null when the platform sent none or a value
    /// Wasla does not know, and for every item stored before Wasla recorded it.
    /// </summary>
    public OrderItemUnavailabilityHandling? UnavailabilityHandling { get; set; }

    /// <summary>
    /// Zero-based position of this line in the provider's list, as last written by order sync. Every screen and receipt
    /// shows items by Sequence, then <see cref="BaseEntity.CreatedAt"/>, then Id; rows stored before positions were kept
    /// all have 0 and so keep that fallback order.
    /// </summary>
    public int Sequence { get; set; }

    /// <summary>
    /// The <see cref="CatalogProduct"/> an order of the restaurant's own channel was placed for, so that the customer's status
    /// page can show its photo (WAS-427). Null for every other order. It is no foreign key: the product may be removed, and
    /// the line keeps its own name and price.
    /// </summary>
    public Guid? CatalogProductId { get; set; }

    public List<OrderItemOption> Options { get; set; } = new();
}
