using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.Central;

/// <summary>
/// One Trendyol GO Meal webhook event of a restaurant on Wasla (WAS-175), stored before Trendyol GO is answered. Only what
/// is needed to act on it is kept: which restaurant, which package, which kind of event, when. Never the body, the
/// customer, the address, the products or the amounts; the order itself is read from Trendyol GO with the restaurant's own
/// credentials. Events of other restaurants are not stored at all. Repeated deliveries of one event share one row through
/// <see cref="DedupKey"/>. The rows also tell which restaurant a package belongs to, because only the first event of a
/// package names the seller and the store.
/// </summary>
public class TrendyolGoWebhookEvent
{
    public const int EventTypeMaxLength = 32;
    public const int ExternalOrderIdMaxLength = 128;
    public const int DedupKeyMaxLength = 44;
    public const int PackageStatusMaxLength = 32;
    public const int OutcomeMaxLength = 64;
    public const int LastErrorMaxLength = 500;

    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    /// <summary>The Trendyol GO connection in the tenant's database.</summary>
    public Guid ConnectionId { get; set; }

    /// <summary>The documented event type, for example <c>created</c>.</summary>
    public string EventType { get; set; } = string.Empty;

    /// <summary>The package id: Trendyol GO's id of the order, the same as in the order itself.</summary>
    public string ExternalOrderId { get; set; } = string.Empty;

    /// <summary>Unique per event: SHA-256 of the event type, the package id and the event's own time (Base64).</summary>
    public string DedupKey { get; set; } = string.Empty;

    /// <summary>The event's <c>timestamp</c>, when it carries a plausible one.</summary>
    public DateTime? EventTimestampUtc { get; set; }

    /// <summary>
    /// The package status a cancellation event states, only when it is the documented one (<c>Cancelled</c>,
    /// <c>UnSupplied</c>).
    /// </summary>
    public string? PackageStatus { get; set; }

    /// <summary>The numeric cancellation reason beside <see cref="PackageStatus"/>, when there is one.</summary>
    public int? CancelReasonCode { get; set; }

    public DateTime ReceivedAtUtc { get; set; }

    public DateTime LastDeliveredAtUtc { get; set; }

    /// <summary>How many times Trendyol GO delivered this event.</summary>
    public int DeliveryCount { get; set; } = 1;

    public ProviderWebhookEventStatus Status { get; set; }

    /// <summary>Processing attempts so far.</summary>
    public int Attempts { get; set; }

    /// <summary>When a pending event may be processed (again).</summary>
    public DateTime NextAttemptAtUtc { get; set; }

    /// <summary>While processing: the claim ends at this time, so a stopped processor's event is taken up again.</summary>
    public DateTime? LockedUntilUtc { get; set; }

    /// <summary>What processing did, for example <c>Reconciled</c>; never customer data.</summary>
    public string? Outcome { get; set; }

    /// <summary>A sanitized failure message: no payload, credentials or customer data.</summary>
    public string? LastError { get; set; }

    /// <summary>The order in the tenant's database, once the event was matched to it.</summary>
    public Guid? OrderId { get; set; }

    public DateTime? ProcessedAtUtc { get; set; }
}
