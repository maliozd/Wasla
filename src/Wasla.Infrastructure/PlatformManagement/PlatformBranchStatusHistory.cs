using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// Writes a branch's status history (WAS-282): one row per stretch of equal reads, not one per read. A read that shows the
/// same state soon enough after the last one makes the current stretch longer; a different state ends it at this read and
/// starts the next; a read after a longer pause starts a new stretch and leaves the pause unmeasured.
/// </summary>
internal static class PlatformBranchStatusHistory
{
    /// <summary>
    /// The longest pause between two reads that still counts as watching: one and a half observation intervals. One
    /// missed or failed read is already a longer pause, so its time is not measured.
    /// </summary>
    internal static TimeSpan LongestPause { get; } = PlatformCommandWorkerSchedule.BranchObservationInterval * 1.5;

    private const int MaxAttempts = 3;

    /// <summary>
    /// Records one read. Every write holds only while the current stretch is as it was read, so of two writers at once one
    /// decides again on the other's result. False when they kept changing it; the next read continues from there.
    /// </summary>
    internal static async Task<bool> RecordAsync(
        TenantDbContext db,
        PlatformConnection connection,
        PlatformTargetStatus status,
        string? workingHours,
        DateTime observedAt,
        DateTime nowUtc,
        CancellationToken ct)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            db.ChangeTracker.Clear();
            var current = await db.PlatformBranchStatusPeriods
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.ConnectionId == connection.Id && p.IsCurrent, ct)
                .ConfigureAwait(false);
            if (current is not null && observedAt <= current.Until)
                return true;

            var watched = current is not null
                          && observedAt - current.Until <= LongestPause
                          && ProviderIdentifier.Same(current.StoreId, connection.StoreId);
            if (watched && current!.Status == status && string.Equals(current.WorkingHours, workingHours, StringComparison.Ordinal))
            {
                if (await Unchanged(db, current)
                        .ExecuteUpdateAsync(s => s.SetProperty(p => p.Until, observedAt).SetProperty(p => p.UpdatedAt, nowUtc), ct)
                        .ConfigureAwait(false) == 1)
                    return true;
                continue;
            }

            if (await StartNextAsync(db, current, connection, status, workingHours, observedAt, watched, nowUtc, ct).ConfigureAwait(false))
                return true;
        }

        return false;
    }

    private static IQueryable<PlatformBranchStatusPeriod> Unchanged(TenantDbContext db, PlatformBranchStatusPeriod current) =>
        db.PlatformBranchStatusPeriods.Where(p => p.Id == current.Id && p.IsCurrent && p.Until == current.Until);

    private static async Task<bool> StartNextAsync(
        TenantDbContext db,
        PlatformBranchStatusPeriod? current,
        PlatformConnection connection,
        PlatformTargetStatus status,
        string? workingHours,
        DateTime observedAt,
        bool watched,
        DateTime nowUtc,
        CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            if (current is not null)
            {
                var until = watched ? observedAt : current.Until;
                if (await Unchanged(db, current)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(p => p.IsCurrent, false)
                            .SetProperty(p => p.Until, until)
                            .SetProperty(p => p.UpdatedAt, nowUtc), ct)
                        .ConfigureAwait(false) == 0)
                {
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                    return false;
                }
            }

            db.PlatformBranchStatusPeriods.Add(new PlatformBranchStatusPeriod
            {
                ConnectionId = connection.Id,
                Platform = connection.Platform,
                StoreId = connection.StoreId,
                Status = status,
                WorkingHours = workingHours,
                StartedAt = observedAt,
                Until = observedAt,
                IsCurrent = true,
                CreatedAt = nowUtc,
                UpdatedAt = nowUtc
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException ex) when (BillingSubscriptionStore.IsUniqueViolation(ex))
        {
            // Another writer started this connection's first stretch meanwhile.
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return false;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }
}
