using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.PlatformManagement;

/// <summary>
/// Records what a provider read showed for a branch or product (WAS-272; decision record
/// <c>docs/integrations/platform-store-management.md</c>, "Desired and observed state" and "Changes made outside
/// Wasla"): the observed status and the time it was read on the target's <c>PlatformTargetState</c> row, and drift.
/// It is the one place an observation is recorded apart from a command's own read-back. The Worker's branch observation
/// calls it, and a branch or menu screen may call it with the reads it makes.
/// </summary>
/// <remarks>
/// <para>
/// It never calls a provider, never sends a write and never re-applies a desired state. It does not check the rollout
/// gate or the tenant's Orders assignment: the caller has checked them for its request or round, as for
/// <see cref="IPlatformCommandTakeover"/>.
/// </para>
/// <para>
/// Rules, in order:
/// </para>
/// <list type="bullet">
/// <item>Nothing is recorded when the connection is gone or no longer has the store the read was made under, when the
/// target's row belongs to an earlier store, or when a newer observation is already stored.</item>
/// <item>A product gets an observation only on its existing row: a product Wasla never changed has none, and no catalog
/// copy is made. A branch without a row gets one that holds the observation only, with no desired state.</item>
/// <item>While a command of the target is open (<c>Pending</c>, <c>Sending</c>, or <c>Unknown</c> inside its window),
/// only the observation is stored: that command's own path decides the reconciliation.</item>
/// <item>With no command open: no desired state, or the observation equals it, gives <c>InSync</c>. A different
/// observation of a target that was <c>InSync</c> or <c>Drifted</c> gives <c>Drifted</c>, logged at Information level
/// with the connection id, target kind, target id and both statuses. A different observation keeps <c>Failed</c>,
/// <c>Unknown</c> and <c>Pending</c>: the latest request was never confirmed, so it is not a change made outside
/// Wasla.</item>
/// <item>A recorded branch observation also goes into the branch's status history (<c>PlatformBranchStatusPeriod</c>,
/// WAS-282), which the open time report reads. A history that cannot be written is logged and changes nothing else.</item>
/// <item>An observation never turns a command into <c>Verified</c>: only a verification attempt inside the window does.</item>
/// </list>
/// </remarks>
public interface IPlatformTargetObservationRecorder
{
    Task<PlatformTargetObservationResult> RecordAsync(Guid tenantId, PlatformTargetObservationReport report, CancellationToken ct);

    /// <summary>
    /// Records what one menu read showed, for every product that has a row, by the rules above. A product whose status only
    /// repeats gets the time of this read too, so an older read that is recorded later cannot undo it. All of those together
    /// cost a small fixed number of queries, however long the menu is; a product whose status or reconciliation changes
    /// costs queries of its own.
    /// </summary>
    Task RecordProductsAsync(Guid tenantId, PlatformProductObservationsReport report, CancellationToken ct);
}

/// <summary>
/// One status a provider read showed, under the connection's store as it was when the read was made.
/// </summary>
/// <param name="ConnectionId">The tenant's platform connection the read was made with.</param>
/// <param name="TargetKind">The branch (<see cref="PlatformTargetKind.Store"/>) or a product.</param>
/// <param name="ProviderTargetId">The product id from the menu read, or the connection's store id for the branch.</param>
/// <param name="StoreId">The connection's store id the read was made under.</param>
/// <param name="SupplierId">The connection's supplier id the read was made under, if it has one.</param>
/// <param name="ObservedStatus">
/// What the read showed: Open, Closed or Unrecognized for a branch; Active, Passive or Unrecognized for a product.
/// </param>
/// <param name="ObservedAt">
/// When the read started, in UTC, not when its answer arrived: a command verified while the read was under way is then
/// newer than the read.
/// </param>
/// <param name="WorkingHours">
/// The weekly working hours the same branch read showed, kept with the branch's status history (WAS-282); null when it
/// showed none, and always for a product.
/// </param>
public sealed record PlatformTargetObservationReport(
    Guid ConnectionId,
    PlatformTargetKind TargetKind,
    string ProviderTargetId,
    string StoreId,
    string? SupplierId,
    PlatformTargetStatus ObservedStatus,
    DateTime ObservedAt,
    IReadOnlyList<PlatformWorkingPeriodView>? WorkingHours = null);

/// <summary>The products one menu read showed, under the connection's store as it was when the read was made.</summary>
/// <param name="ConnectionId">The tenant's platform connection the read was made with.</param>
/// <param name="StoreId">The connection's store id the read was made under.</param>
/// <param name="SupplierId">The connection's supplier id the read was made under, if it has one.</param>
/// <param name="ObservedAt">When the read started, in UTC, as in <see cref="PlatformTargetObservationReport"/>.</param>
/// <param name="Products">The read's products. When an id repeats, its first entry counts.</param>
public sealed record PlatformProductObservationsReport(
    Guid ConnectionId,
    string StoreId,
    string? SupplierId,
    DateTime ObservedAt,
    IReadOnlyList<PlatformProductObservation> Products);

/// <summary>One product of a menu read: Active, Passive or Unrecognized.</summary>
public sealed record PlatformProductObservation(string ProviderTargetId, PlatformTargetStatus ObservedStatus);

/// <summary>What <see cref="IPlatformTargetObservationRecorder.RecordAsync"/> did.</summary>
public enum PlatformTargetObservationResult
{
    /// <summary>
    /// Nothing was stored: the connection is gone or its store changed, the target has no row (a product Wasla never
    /// changed) or a row of an earlier store, or a newer observation is already stored. The default value.
    /// </summary>
    NotRecorded = 0,

    /// <summary>The observation was stored and the target is not drifted.</summary>
    Recorded = 1,

    /// <summary>The observation was stored and the target is <c>Drifted</c>: a change made outside Wasla.</summary>
    Drifted = 2
}
