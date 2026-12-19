using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// The connection lock of platform branch and menu commands (WAS-269; decision record, "Connection lock"): one
/// <see cref="TenantApplicationLock"/> per platform connection, shared by branch and product commands, because Trendyol GO
/// answers 409 to concurrent changes on one branch. A request holds it from before anything is recorded until the
/// result of its read-back is written; the takeover holds it only for its database check. It is separate from the
/// per-order lock of order actions, so neither blocks the other.
/// </summary>
internal static class PlatformCommandLock
{
    /// <summary>The application lock resource of a connection. Application locks are per database, so per tenant.</summary>
    internal static string ResourceFor(Guid connectionId) => $"Wasla.PlatformCommand.{connectionId:D}";

    /// <summary>The lock, or null when a request or the takeover holds it for the connection. Never waits.</summary>
    public static Task<TenantApplicationLock?> TryAcquireAsync(TenantDbContext db, Guid connectionId, CancellationToken ct) =>
        TenantApplicationLock.TryAcquireAsync(
            db,
            ResourceFor(connectionId),
            "Platform branch and menu commands require the tenant database on SQL Server.",
            ct);
}
