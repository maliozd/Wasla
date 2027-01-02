using Wasla.Application.Abstractions.Deliveries;
using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Couriers;

/// <summary>
/// The steps of a courier, taken on their phone (WAS-428). The rules of a delivery are <see cref="IDeliveryService"/>'s;
/// this adds what a phone needs: the same operation number counts once and gets the same answer, also when two requests
/// arrive together, after a restart and hours later, and a report at the door can be taken back for a few seconds.
/// The contract is docs/orders/courier-app-api.md.
/// </summary>
/// <remarks>
/// The caller has signed the phone in (<see cref="ICourierPhoneAccess.FindCourierAsync"/>). A package of another courier
/// is <see cref="CourierStepOutcome.NotFound"/>. Once a step started it no longer follows the request: a phone that
/// loses its connection finds the result under the same number.
/// </remarks>
public interface ICourierStepService
{
    /// <summary>The courier does not take a package they were given, before leaving.</summary>
    Task<CourierStepResult> RefuseAsync(CourierStep step, Guid packageId, DeliveryRefusalReason reason, CancellationToken ct);

    /// <summary>
    /// The courier leaves with these packages. Each one is decided on its own (<see cref="CourierStepResult.Packages"/>),
    /// and that answer is final for the number: trying a package again takes a new one.
    /// </summary>
    Task<CourierStepResult> StartTripAsync(CourierStep step, IReadOnlyCollection<Guid> packageIds, CancellationToken ct);

    /// <summary>
    /// The package was handed over, when the courier pressed (<see cref="CourierStep.PressedAgo"/>). It waits for
    /// <see cref="CourierLimits.UndoTime"/> from now; then the delivery is recorded and the platform is told, by Wasla.Worker.
    /// </summary>
    Task<CourierStepResult> DeliverAsync(CourierStep step, Guid packageId, DeliveryRecipient? recipient, CancellationToken ct);

    /// <summary>The package could not be handed over. It waits like a handover; no platform is ever told.</summary>
    Task<CourierStepResult> ReportUndeliveredAsync(CourierStep step, Guid packageId, UndeliveredReason reason, CancellationToken ct);

    /// <summary>
    /// Takes a waiting report back. A report that has not arrived yet is stopped for good: when it arrives after all, it is
    /// answered <see cref="CourierStepOutcome.Undone"/> and changes nothing.
    /// </summary>
    /// <param name="undoneOperationId">The number of the report.</param>
    Task<CourierStepResult> UndoAsync(CourierStep step, Guid packageId, Guid undoneOperationId, CancellationToken ct);
}

/// <summary>Who takes a step, and the number their phone gave it.</summary>
/// <param name="PressedAgo">
/// How long before this request the courier pressed, when the phone knows it. Only a report at the door uses it: what
/// happened there is recorded with that time, never before the package left and never after the request arrived. It is no
/// part of what the number stands for, because it grows with every repeat; the first request that arrives counts.
/// </param>
public sealed record CourierStep(Guid TenantId, Guid CourierId, Guid OperationId, TimeSpan? PressedAgo = null);

/// <param name="UndoUntilUtc">Set for an accepted report at the door.</param>
/// <param name="Packages">Set for a trip that was decided.</param>
public sealed record CourierStepResult(
    CourierStepOutcome Outcome, DateTime? UndoUntilUtc = null, IReadOnlyList<PackageDeparture>? Packages = null);

/// <summary>The answer to a courier's step. Numbers up to 19 are stored with the operation and never reused.</summary>
public enum CourierStepOutcome
{
    Accepted = 1,

    /// <summary>The package is no longer where the step needs it. What became of it is read separately.</summary>
    StateChanged = 10,

    /// <summary>The reason does not apply, for example "the platform refused" for a package it did not refuse.</summary>
    ReasonNotAllowed = 11,

    /// <summary>Another report about the package is waiting. It is undone first, or stands.</summary>
    AlreadyReported = 12,

    /// <summary>The report can no longer be taken back.</summary>
    TooLate = 13,

    /// <summary>The operation was undone before it arrived.</summary>
    Undone = 14,

    /// <summary>The number already belongs to a different operation.</summary>
    OperationReused = 20,

    /// <summary>No such package, or not this courier's.</summary>
    NotFound = 21,

    /// <summary>Something else of the order, or of this courier, is running. The same number may be sent again.</summary>
    Busy = 22,

    /// <summary>The business no longer has the courier package.</summary>
    ModuleClosed = 23
}
