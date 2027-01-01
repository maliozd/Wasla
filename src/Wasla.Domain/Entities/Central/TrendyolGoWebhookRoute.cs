namespace Wasla.Domain.Entities.Central;

/// <summary>
/// Which restaurant a Trendyol GO seller and store belong to (WAS-175): one row per tenant with an active Trendyol GO
/// connection. The connections themselves live in each tenant's own database; Wasla.Worker copies these identifiers here,
/// so that a webhook event, which arrives without a tenant, finds its restaurant with one read. Two tenants may hold the
/// same store: such an event is given to neither.
/// </summary>
public class TrendyolGoWebhookRoute
{
    /// <summary>The longest connection value it can hold: a connection without a supplier id uses its store id as the seller.</summary>
    public const int IdentifierMaxLength = 128;

    /// <summary>The key: a tenant has at most one Trendyol GO connection.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The connection in the tenant's database.</summary>
    public Guid ConnectionId { get; set; }

    /// <summary>The seller (supplier) id, trimmed and, when it is a number, without leading zeros.</summary>
    public string SellerId { get; set; } = string.Empty;

    /// <summary>The store id, in the same form.</summary>
    public string StoreId { get; set; } = string.Empty;

    public DateTime UpdatedAtUtc { get; set; }
}
