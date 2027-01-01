using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Deliveries;

/// <summary>
/// Acts on couriers' reports that can no longer be undone (WAS-428), for one tenant: writes them into the delivery and then
/// runs the order's "delivered" step, which tells the platform. Everything it needs is stored, so a restart loses nothing.
/// </summary>
/// <remarks>
/// Two processes may look at the same report. Writing it into the delivery takes it in the same transaction, which one of
/// them wins. The order's step is safe to run again: it holds the order's action claim, and a call to the platform is
/// recorded before it is made and never repeated while its answer is missing (WAS-320).
/// </remarks>
internal sealed class CourierReportFinisher(
    ITenantDbContextFactory dbFactory, DeliveryService deliveries, TimeProvider time, ILogger<CourierReportFinisher> logger)
{
    private const int MaxReports = 50;

    /// <summary>When a platform that refused the "delivered" report is asked again, and after an unexpected error.</summary>
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    /// <summary>After this the order is left to the restaurant, whose Assignment page shows that the platform did not take it.</summary>
    internal static readonly TimeSpan GivesUpAfter = TimeSpan.FromMinutes(30);

    /// <summary>Returns how many reports it finished.</summary>
    public async Task<int> FinishDueAsync(Guid tenantId, CancellationToken ct)
    {
        List<CourierOperation> due;
        await using (var db = await dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false))
        {
            var nowUtc = Now();
            due = await db.CourierOperations.AsNoTracking()
                .Where(o => o.DueAt != null && o.DueAt <= nowUtc)
                .OrderBy(o => o.DueAt).ThenBy(o => o.Id)
                .Take(MaxReports)
                .ToListAsync(ct)
                .ConfigureAwait(false);
        }

        var finished = 0;
        foreach (var report in due)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await FinishAsync(tenantId, report).ConfigureAwait(false))
                    finished++;
            }
            catch (Exception ex)
            {
                // One report never holds up the others.
                logger.LogError(ex, "A courier's report could not be finished; it is tried again. OperationRowId={OperationRowId} DeliveryId={DeliveryId}", report.Id, report.DeliveryId);
                await MoveAsync(tenantId, report.Id, report.State, report.State, Now() + RetryAfter).ConfigureAwait(false);
            }
        }

        return finished;
    }

    /// <summary>Once started it is not cancelled: a platform that was told and a record of it belong together.</summary>
    private async Task<bool> FinishAsync(Guid tenantId, CourierOperation report)
    {
        var deliveryId = report.DeliveryId!.Value;
        var handedOver = report.Kind == CourierOperationKind.Deliver;
        if (report.State == CourierOperationState.Waiting)
        {
            var next = handedOver ? CourierOperationState.Recorded : CourierOperationState.Finished;
            var recorded = await deliveries.RecordReportAsync(
                tenantId, deliveryId, report,
                async (db, nowUtc) => await MoveAsync(db, report.Id, CourierOperationState.Waiting, next, handedOver ? nowUtc : null).ConfigureAwait(false),
                CancellationToken.None).ConfigureAwait(false);
            switch (recorded)
            {
                case DeliveryOutcome.Done:
                    break;
                case DeliveryOutcome.InvalidStatus or DeliveryOutcome.NotFound:
                    logger.LogInformation("A courier's report came to nothing: the delivery had ended. DeliveryId={DeliveryId}", deliveryId);
                    return await MoveAsync(tenantId, report.Id, CourierOperationState.Waiting, CourierOperationState.Overtaken, dueAt: null).ConfigureAwait(false);
                default:
                    // Another step of the order is running, or the report was taken by another process: the next pass looks again.
                    return false;
            }

            if (!handedOver)
                return true;
        }

        var completed = await deliveries.CompleteOrderAsync(tenantId, deliveryId, DeliveryActor.System).ConfigureAwait(false);
        if (completed == DeliveryOutcome.Busy)
            return false; // Another step of the order is running; the next pass looks again.
        if (completed == DeliveryOutcome.DoneButOrderNotCompleted)
        {
            if (Now() - report.CreatedAt < GivesUpAfter)
            {
                await MoveAsync(tenantId, report.Id, CourierOperationState.Recorded, CourierOperationState.Recorded, Now() + RetryAfter).ConfigureAwait(false);
                return false;
            }

            logger.LogWarning("The platform did not take a courier's delivery; the restaurant completes the order. DeliveryId={DeliveryId}", deliveryId);
        }

        return await MoveAsync(tenantId, report.Id, CourierOperationState.Recorded, CourierOperationState.Finished, dueAt: null).ConfigureAwait(false);
    }

    private async Task<bool> MoveAsync(Guid tenantId, long id, CourierOperationState from, CourierOperationState to, DateTime? dueAt)
    {
        await using var db = await dbFactory.CreateAsync(tenantId, CancellationToken.None).ConfigureAwait(false);
        return await MoveAsync(db, id, from, to, dueAt).ConfigureAwait(false);
    }

    private async Task<bool> MoveAsync(TenantDbContext db, long id, CourierOperationState from, CourierOperationState to, DateTime? dueAt)
    {
        var nowUtc = Now();
        return await db.CourierOperations
            .Where(o => o.Id == id && o.State == from)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.State, to)
                .SetProperty(o => o.DueAt, dueAt)
                .SetProperty(o => o.UpdatedAt, nowUtc), CancellationToken.None)
            .ConfigureAwait(false) == 1;
    }

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}
