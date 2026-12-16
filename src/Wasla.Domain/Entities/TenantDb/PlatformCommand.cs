using Wasla.Domain.Common;
using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.TenantDb;

/// <summary>
/// One requested change of a branch or product status on a food platform, and its audit trail (WAS-261, M1): who
/// asked, when, for what, what the provider answered and what was read back. A command sends at most one write and is
/// never resent, so it has no send-retry fields; its only repeated work is reading the provider state back within the
/// verification window. <see cref="BaseEntity.CreatedAt"/> is the time the request was recorded.
/// </summary>
/// <remarks>
/// <see cref="ConnectionId"/> and <see cref="RequestedByUserId"/> have no foreign key: the audit trail outlives a
/// deleted connection or user, and a command of a removed connection is cancelled, not deleted.
/// </remarks>
public class PlatformCommand : BaseEntity
{
    /// <summary>The <see cref="PlatformConnection"/> the command was recorded under.</summary>
    public Guid ConnectionId { get; set; }

    public PlatformTargetKind TargetKind { get; set; }

    /// <summary>The provider's id of the target, as on <see cref="PlatformTargetState.ProviderTargetId"/>.</summary>
    public string ProviderTargetId { get; set; } = string.Empty;

    /// <summary>
    /// The status the command asks for: Open or Closed for a store, Active or Passive for a product. Null exactly for a
    /// price command (<see cref="PlatformTargetKind.ProductPrice"/>), which asks for <see cref="TargetPrice"/> instead.
    /// </summary>
    public PlatformTargetStatus? TargetStatus { get; set; }

    /// <summary>
    /// The selling price a price command asks for (WAS-295), greater than 0 with two decimals; null for every other
    /// command.
    /// </summary>
    public decimal? TargetPrice { get; set; }

    /// <summary>
    /// The provider's reference for an accepted asynchronous write (WAS-295, Trendyol GO's <c>batchRequestId</c>),
    /// recorded with the write's result. A verification attempt reads the write's outcome under it. Null when the write
    /// got no usable reference: such a price command is never verified.
    /// </summary>
    public string? ProviderRequestId { get; set; }

    /// <summary>The target's <see cref="PlatformTargetState.DesiredVersion"/> this command raised it to.</summary>
    public int DesiredVersion { get; set; }

    /// <summary>Unique: a repeated request with the same key returns this command and does nothing else.</summary>
    public string IdempotencyKey { get; set; } = string.Empty;

    /// <summary>
    /// The connection's <see cref="PlatformConnection.StoreId"/> at request time. Before sending and before each
    /// read, it must still match the connection, or the command is cancelled.
    /// </summary>
    public string StoreIdSnapshot { get; set; } = string.Empty;

    /// <summary>The connection's <see cref="PlatformConnection.SupplierId"/> at request time, checked with the store.</summary>
    public string? SupplierIdSnapshot { get; set; }

    public PlatformCommandStatus Status { get; set; } = PlatformCommandStatus.Pending;

    // --- Result ---

    /// <summary>The HTTP status of the single write's response. Null when it was not sent or no response came.</summary>
    public int? ProviderStatusCode { get; set; }

    /// <summary>Why the command ended as it did, as a dotted key only; never provider text.</summary>
    public string? Outcome { get; set; }

    /// <summary>A sanitized failure message: no provider body, credentials or headers.</summary>
    public string? LastError { get; set; }

    /// <summary>The user who asked. Not a foreign key: users can be deleted.</summary>
    public Guid RequestedByUserId { get; set; }

    /// <summary>
    /// The status the latest read of the target returned, or <see cref="PlatformTargetStatus.Unrecognized"/>. Null
    /// while no read has returned one.
    /// </summary>
    public PlatformTargetStatus? ReadBackStatus { get; set; }

    /// <summary>
    /// The price the latest menu read showed for a price command's product (WAS-295); null while no read showed one, and
    /// for every other command.
    /// </summary>
    public decimal? ReadBackPrice { get; set; }

    /// <summary>
    /// When the read of <see cref="ReadBackStatus"/> or <see cref="ReadBackPrice"/> was made. For a Verified command, the
    /// read that verified it.
    /// </summary>
    public DateTime? ReadBackAt { get; set; }

    /// <summary>When the command became Unknown; its verification window is timed from here.</summary>
    public DateTime? UnknownAt { get; set; }

    // --- Verification only: reading the target back, never sending again ---

    /// <summary>Verification reads made so far, the request's read-back included. A failed read counts.</summary>
    public int VerificationAttempts { get; set; }

    /// <summary>When the next verification read is due. Null when no further read is due.</summary>
    public DateTime? NextReadAt { get; set; }

    /// <summary>While a Worker reads the target back: the claim expires at this time, so a stopped Worker's read is taken up again.</summary>
    public DateTime? LockedUntil { get; set; }
}
