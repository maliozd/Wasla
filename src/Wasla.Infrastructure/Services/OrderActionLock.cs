using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// The claim on one order's lifecycle transition (WAS-104): a <see cref="TenantApplicationLock"/> on the order, held from
/// before the order's status is read until the action has called the provider and written its result. Of several
/// simultaneous actions on one order exactly one reaches the provider; a second action does not wait, it is refused
/// before reading the order.
/// </summary>
internal static class OrderActionLock
{
    /// <summary>The application lock resource of an order. Application locks are per database, so per tenant.</summary>
    internal static string ResourceFor(Guid orderId) => $"Wasla.OrderAction.{orderId:D}";

    /// <summary>The claim, or null when another action on the order holds it.</summary>
    public static Task<TenantApplicationLock?> TryAcquireAsync(TenantDbContext db, Guid orderId, CancellationToken ct) =>
        TenantApplicationLock.TryAcquireAsync(
            db,
            ResourceFor(orderId),
            "Order lifecycle actions require the tenant database on SQL Server.",
            ct);
}
