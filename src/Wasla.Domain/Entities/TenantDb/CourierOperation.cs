using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.TenantDb;

/// <summary>
/// One operation a courier's phone sent (WAS-428), under the number the phone gave it: what makes the same number count
/// once and get the same answer, however often and however late it arrives. A report of a handover, or of a package that
/// could not be handed over, also waits here until it can no longer be undone.
/// </summary>
/// <remarks>Identifiers and codes only: no name, address or other customer data. Rows are kept, like the delivery's history.</remarks>
public class CourierOperation
{
    public long Id { get; set; }

    public Guid CourierId { get; set; }

    /// <summary>The phone's number for the operation, unique among the courier's.</summary>
    public Guid OperationId { get; set; }

    public CourierOperationKind Kind { get; set; }

    /// <summary>The package. Null for <see cref="CourierOperationKind.StartTrip"/>, which takes several.</summary>
    public Guid? DeliveryId { get; set; }

    /// <summary>
    /// SHA-256 of what was asked, so a number used again for something else is refused instead of answered. Null exactly
    /// for <see cref="CourierOperationKind.NeverArrived"/>.
    /// </summary>
    public byte[]? ContentHash { get; set; }

    /// <summary>The answer, <c>CourierStepOutcome</c>.</summary>
    public int Outcome { get; set; }

    /// <summary>
    /// How each package of a trip left, as JSON of identifiers and numbers. Only for <see cref="CourierOperationKind.StartTrip"/>,
    /// and without the numbers that were no package of the courier's.
    /// </summary>
    public string? Packages { get; set; }

    public CourierOperationState State { get; set; }

    /// <summary>Who took the package, for <see cref="CourierOperationKind.Deliver"/>.</summary>
    public DeliveryRecipient? Recipient { get; set; }

    /// <summary>Why it could not be handed over, for <see cref="CourierOperationKind.ReportUndelivered"/>.</summary>
    public UndeliveredReason? UndeliveredReason { get; set; }

    /// <summary>Until when a report can be undone. Part of the answer, so it never changes.</summary>
    public DateTime? UndoUntil { get; set; }

    /// <summary>When Wasla acts on the operation next. Set exactly while it is waiting or recorded.</summary>
    public DateTime? DueAt { get; set; }

    /// <summary>
    /// When the first try failed to take a report out of its <see cref="State"/>: to record it, or to tell the platform.
    /// The tries end half an hour later. Null while none failed.
    /// </summary>
    public DateTime? FailingSince { get; set; }

    /// <summary>
    /// For a report at the door: when the courier pressed, counted back from the arrival. Null when the phone did not say
    /// it, or said something impossible. See <see cref="ReportedAt"/>.
    /// </summary>
    public DateTime? PressedAt { get; set; }

    /// <summary>When the operation arrived. The time to take a report back runs from here.</summary>
    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    /// <summary>The time the delivery and the order get from a report: when the courier pressed, otherwise when it arrived.</summary>
    public DateTime ReportedAt => PressedAt ?? CreatedAt;
}
