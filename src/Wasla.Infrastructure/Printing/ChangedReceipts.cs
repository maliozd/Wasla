using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Printing;

/// <summary>When a receipt is headed as the one of a changed order (WAS-375).</summary>
internal static class ChangedReceipts
{
    /// <summary>
    /// Whether an earlier receipt with the products that are gone may lie in the kitchen: one made before the change that
    /// was not cancelled. An order that changed before its first receipt has nothing to replace.
    /// </summary>
    public static async Task<bool> ReplacesAnotherAsync(TenantDbContext db, Order order, CancellationToken ct) =>
        order.ItemsChangedAt is { } changedAt
        && await db.PrintJobs
            .AsNoTracking()
            .AnyAsync(j => j.OrderId == order.Id && j.Type == PrintJobType.Receipt && j.Status != PrintJobStatus.Cancelled && j.CreatedAt < changedAt, ct)
            .ConfigureAwait(false);
}
