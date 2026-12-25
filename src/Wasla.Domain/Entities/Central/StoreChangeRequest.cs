using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.Central;

/// <summary>
/// A restaurant's request to change which store one of its platform connections is connected to (WAS-347). After a
/// connection's first connection the restaurant can no longer change its store itself: it sends this request, and the
/// Wasla team applies it or turns it down in Central Admin. The requests live in CentralDb so the team sees every
/// restaurant's in one list.
/// <para>
/// A tenant has at most one open request per platform, which is per connection, since a tenant has at most one connection
/// per platform. <c>TenantId</c> is deliberately not a foreign key, as for the Yemeksepeti setups: a request is a record
/// of what was asked and decided, and the connection it names lives in the tenant's own database.
/// </para>
/// </summary>
public class StoreChangeRequest
{
    public const int StoreIdMaxLength = 128;
    public const int SupplierIdMaxLength = 64;
    public const int ReferenceMaxLength = 300;
    public const int ReasonMaxLength = 500;
    public const int DecisionNoteMaxLength = 500;

    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public FoodPlatform Platform { get; set; }

    /// <summary>The tenant's connection the request is about. Removing it withdraws the request.</summary>
    public Guid ConnectionId { get; set; }

    /// <summary>
    /// The connection's store id when the request was sent: the Trendyol GO store id, or for Yemeksepeti the Remote ID
    /// Wasla generated. Applying checks that the connection still has it.
    /// </summary>
    public string CurrentStoreId { get; set; } = string.Empty;

    /// <summary>The connection's supplier id when the request was sent (Trendyol GO), if any.</summary>
    public string? CurrentSupplierId { get; set; }

    /// <summary>Yemeksepeti: the restaurant's link or code its current setup was made with. Null for other platforms.</summary>
    public string? CurrentReference { get; set; }

    /// <summary>
    /// The store asked for: the new Trendyol GO store id, or for Yemeksepeti the restaurant code read from the new link or
    /// code.
    /// </summary>
    public string RequestedStoreId { get; set; } = string.Empty;

    /// <summary>Trendyol GO: the new supplier id; null keeps the current one.</summary>
    public string? RequestedSupplierId { get; set; }

    /// <summary>Yemeksepeti: the new link or code as the restaurant gave it (trimmed). Null for other platforms.</summary>
    public string? RequestedReference { get; set; }

    /// <summary>Why the restaurant asks, in its own words.</summary>
    public string Reason { get; set; } = string.Empty;

    public StoreChangeRequestStatus Status { get; set; }

    /// <summary>The tenant user who sent the request.</summary>
    public Guid? RequestedByUserId { get; set; }

    public DateTime RequestedAtUtc { get; set; }

    /// <summary>When the Wasla team applied or turned it down.</summary>
    public DateTime? DecidedAtUtc { get; set; }

    /// <summary>The Central Admin user who applied or turned it down.</summary>
    public Guid? DecidedByAdminUserId { get; set; }

    /// <summary>The team's note when it turned the request down; shown to the restaurant.</summary>
    public string? DecisionNote { get; set; }

    /// <summary>When the restaurant withdrew it, or removed its connection.</summary>
    public DateTime? WithdrawnAtUtc { get; set; }

    public DateTime UpdatedAtUtc { get; set; }
}
