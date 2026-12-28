using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Deliveries;

/// <summary>
/// Orders the restaurant's own couriers carry (WAS-373): giving them to a courier, and every step until the package is
/// handed over or the order is closed. The rules are in docs/orders/lifecycle.md, "Courier deliveries".
/// </summary>
/// <remarks>
/// The caller authorizes the person: <c>CanManageOrders</c> for the restaurant, the courier's own sign-in for a courier.
/// The service checks the module (<see cref="ICourierModuleGate"/>, except for <see cref="CloseUndeliveredAsync"/>), the tenant's product, and that a courier touches only
/// their own deliveries; another courier's delivery is answered as <see cref="DeliveryOutcome.NotFound"/>.
/// </remarks>
public interface IDeliveryService
{
    /// <summary>
    /// Gives each order to the courier: a ready order the restaurant delivers itself, or an order whose package came back
    /// undelivered. Each order is decided on its own, so one that somebody else gave away first does not stop the others.
    /// The order's status does not change: the courier has not left yet.
    /// </summary>
    Task<IReadOnlyList<OrderAssignment>> AssignAsync(Guid tenantId, Guid courierId, IReadOnlyCollection<Guid> orderIds, Guid userId, CancellationToken ct);

    /// <summary>The restaurant takes an assignment back before the courier left.</summary>
    Task<DeliveryOutcome> WithdrawAsync(Guid tenantId, Guid deliveryId, Guid userId, CancellationToken ct);

    /// <summary>
    /// The courier does not take the package, before leaving. <see cref="DeliveryRefusalReason.PlatformRefused"/> is
    /// accepted only for a package whose departure the platform refused.
    /// </summary>
    Task<DeliveryOutcome> RefuseAsync(Guid tenantId, Guid deliveryId, Guid courierId, DeliveryRefusalReason reason, CancellationToken ct);

    /// <summary>
    /// The courier leaves with the given packages; every other package stays at the restaurant. Each package leaves on its
    /// own, through the order's "on the way" step, so the platform is told once per order and never for a package that
    /// already left before. Repeating the call is safe: a package on the way is answered as it stands.
    /// </summary>
    Task<IReadOnlyList<PackageDeparture>> StartTripAsync(Guid tenantId, Guid courierId, IReadOnlyCollection<Guid> deliveryIds, DeliveryActor actor, CancellationToken ct);

    /// <summary>
    /// The package was handed over. The delivery is recorded first and stands whatever the platform answers; then the
    /// order's "delivered" step runs. Repeating the call runs only an order step that has not been sent yet.
    /// </summary>
    Task<DeliveryOutcome> CompleteAsync(Guid tenantId, Guid deliveryId, DeliveryRecipient? recipient, DeliveryActor actor, CancellationToken ct);

    /// <summary>The package could not be handed over. The order stays as it is and does not close on its own.</summary>
    Task<DeliveryOutcome> ReportUndeliveredAsync(Guid tenantId, Guid deliveryId, UndeliveredReason reason, DeliveryActor actor, CancellationToken ct);

    /// <summary>
    /// The restaurant gives up on an order whose package came back: the order becomes <see cref="OrderStatus.Failed"/> in
    /// Wasla and nothing is sent to the platform. The one operation that also works while the courier package is closed.
    /// </summary>
    Task<DeliveryOutcome> CloseUndeliveredAsync(Guid tenantId, Guid orderId, Guid userId, CancellationToken ct);
}

/// <summary>Who takes a delivery step: a panel user of the restaurant, or a courier.</summary>
public sealed record DeliveryActor
{
    private DeliveryActor(DeliveryActorKind kind, Guid? id)
    {
        Kind = kind;
        Id = id;
    }

    public DeliveryActorKind Kind { get; }
    public Guid? Id { get; }

    /// <summary>The restaurant, by the order's own button, which names no user.</summary>
    public static DeliveryActor UnnamedRestaurant { get; } = new(DeliveryActorKind.Restaurant, null);

    public static DeliveryActor Platform { get; } = new(DeliveryActorKind.Platform, null);
    public static DeliveryActor System { get; } = new(DeliveryActorKind.System, null);

    public static DeliveryActor Restaurant(Guid userId) => new(DeliveryActorKind.Restaurant, userId);
    public static DeliveryActor Courier(Guid courierId) => new(DeliveryActorKind.Courier, courierId);
}

/// <summary>How giving one order ended. <paramref name="DeliveryId"/> is set exactly when it was given.</summary>
public sealed record OrderAssignment(Guid OrderId, DeliveryOutcome Outcome, Guid? DeliveryId = null);

/// <summary>How leaving with one package ended.</summary>
public sealed record PackageDeparture(Guid DeliveryId, DeliveryOutcome Outcome);

/// <summary>The answer to a delivery step. No text: each screen says it in the user's language.</summary>
public enum DeliveryOutcome
{
    Done = 1,

    /// <summary>
    /// The step is recorded and stands, but the platform's answer to it, or to the order's departure, is missing. Wasla
    /// sends nothing again; a status from the platform settles the order.
    /// </summary>
    DoneWithoutPlatformAnswer = 2,

    /// <summary>The package was handed over and that is recorded, but the platform did not take the report: the order stays on the way.</summary>
    DoneButOrderNotCompleted = 3,

    /// <summary>The platform certainly refused the departure: the package did not leave.</summary>
    PlatformRefused = 4,

    /// <summary>The order cannot take the step for a reason that is not the platform's answer, for example a removed connection.</summary>
    OrderStepRefused = 5,

    /// <summary>The tenant does not have the courier module, or Wasla Orders does not serve it.</summary>
    ModuleClosed = 10,

    /// <summary>No such order or delivery, or not one of this courier's.</summary>
    NotFound = 11,

    /// <summary>No such courier, or a removed one.</summary>
    CourierNotFound = 12,

    /// <summary>The order is not ready to be given to a courier.</summary>
    OrderNotReady = 13,

    /// <summary>The restaurant does not deliver this order with its own courier, or that is not known.</summary>
    NotDeliveredByRestaurant = 14,

    /// <summary>Another courier, or this one, already has the order.</summary>
    AlreadyWithCourier = 15,

    /// <summary>The delivery is no longer in a state that allows the step.</summary>
    InvalidStatus = 16,

    /// <summary>The reason is missing, unknown or does not apply.</summary>
    InvalidReason = 17,

    /// <summary>Another step of the same order is running at this moment.</summary>
    Busy = 18
}
