using Wasla.Domain.Common;
using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.TenantDb;

/// <summary>
/// What Wasla last asked for and last saw for one branch or product of a platform connection (WAS-261, M1). One row per
/// connection and target, unique on <see cref="ConnectionId"/>, <see cref="TargetKind"/> and
/// <see cref="ProviderTargetId"/>. A product row exists only once Wasla has changed that product; no catalog copy is
/// stored, the menu is read live. The desired state is the user's request and is never shown as the provider's state.
/// </summary>
/// <remarks>
/// <see cref="ConnectionId"/> has no foreign key, like <see cref="SyncLog"/> and <see cref="IntegrationError"/>: a
/// connection can be deleted, and its rows must not block that or be deleted with it.
/// </remarks>
public class PlatformTargetState : BaseEntity
{
    /// <summary>The <see cref="PlatformConnection"/> the target belongs to.</summary>
    public Guid ConnectionId { get; set; }

    public PlatformTargetKind TargetKind { get; set; }

    /// <summary>
    /// The provider's id of the target: the store id for the branch, the product id from the menu read for a product.
    /// Never taken from a request without the tenant's own connection.
    /// </summary>
    public string ProviderTargetId { get; set; } = string.Empty;

    /// <summary>
    /// The connection's <see cref="PlatformConnection.StoreId"/> when this row was last written. A row of an earlier
    /// store is never shown as the current store's state.
    /// </summary>
    public string StoreIdSnapshot { get; set; } = string.Empty;

    // --- Desired: what a user last asked for ---

    /// <summary>
    /// The status a user last asked for. Null on a store row that has been observed but never changed, and on a price
    /// row (<see cref="PlatformTargetKind.ProductPrice"/>).
    /// </summary>
    public PlatformTargetStatus? DesiredStatus { get; set; }

    /// <summary>The selling price a user last asked for, on a price row only (WAS-295).</summary>
    public decimal? DesiredPrice { get; set; }

    /// <summary>
    /// Raised by one with every recorded command for the target, in the command's own transaction; the command keeps
    /// the value it raised it to. Zero while there is no desired state.
    /// </summary>
    public int DesiredVersion { get; set; }

    /// <summary>The user who asked for <see cref="DesiredStatus"/>. Not a foreign key: users can be deleted.</summary>
    public Guid? DesiredByUserId { get; set; }

    public DateTime? DesiredAt { get; set; }

    // --- Observed: only a value read from the provider ---

    /// <summary>The status the provider last showed, or <see cref="PlatformTargetStatus.Unrecognized"/>. Null until read.</summary>
    public PlatformTargetStatus? ObservedStatus { get; set; }

    /// <summary>The selling price the provider last showed, on a price row only (WAS-295). Null until read.</summary>
    public decimal? ObservedPrice { get; set; }

    /// <summary>When <see cref="ObservedStatus"/> or <see cref="ObservedPrice"/> was read from the provider.</summary>
    public DateTime? ObservedAt { get; set; }

    public PlatformTargetReconciliation Reconciliation { get; set; }
}
