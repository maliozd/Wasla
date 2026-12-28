using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.TenantDb;

/// <summary>
/// A provider id an order had before the platform replaced its package (WAS-375). Unique per platform like
/// <see cref="Order.ExternalOrderId"/>, so a late report of the old package finds its order and never becomes another one.
/// Platform ids only, nothing about the order customer.
/// </summary>
public class OrderPreviousPackage
{
    public FoodPlatform Platform { get; set; }
    public string ExternalOrderId { get; set; } = string.Empty;

    public Guid OrderId { get; set; }
    public Order? Order { get; set; }

    /// <summary>The preparation time the package was accepted with, when it stated one; the new package is accepted with it.</summary>
    public int? PreparationMinutes { get; set; }

    public DateTime ReplacedAt { get; set; }
}
