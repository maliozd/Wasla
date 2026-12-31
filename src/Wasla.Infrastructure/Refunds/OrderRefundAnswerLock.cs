using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.Refunds;

/// <summary>
/// The claim on answering one refund request (WAS-379): a <see cref="TenantApplicationLock"/> held from before the request is
/// read until every call has its result. Of several people, or two presses, one reaches the platform; the others are refused
/// at once.
/// </summary>
internal static class OrderRefundAnswerLock
{
    internal static string ResourceFor(Guid requestId) => $"Wasla.RefundAnswer.{requestId:D}";

    /// <summary>The claim, or null when someone else holds it.</summary>
    public static Task<TenantApplicationLock?> TryAcquireAsync(TenantDbContext db, Guid requestId, CancellationToken ct) =>
        TenantApplicationLock.TryAcquireAsync(db, ResourceFor(requestId), "Answering refund requests requires the tenant database on SQL Server.", ct);
}
