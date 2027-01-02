using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Deliveries;

/// <summary>
/// Acts on couriers' reports that can no longer be undone (WAS-428), for one tenant, in two passes: it writes them into the
/// deliveries, and it runs the orders' "delivered" steps, which tell the platforms and can take long. Everything it needs is
/// stored, so a restart loses nothing.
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

    /// <summary>When a try that failed is made again: the platform refused the "delivered" report, or an unexpected error.</summary>
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long after the first failed try the tries go on. Then the order is left to the restaurant, whose Assignment page
    /// shows that the platform did not take it.
    /// </summary>
    internal static readonly TimeSpan GivesUpAfter = TimeSpan.FromMinutes(30);

    /// <param name="Finished">How many reports need nothing more.</param>
    /// <param name="AnyToTell">A handover is recorded and its order's step is due.</param>
    internal readonly record struct Recorded(int Finished, bool AnyToTell);

    /// <summary>Writes the due reports into their deliveries. It calls nobody outside the tenant's database.</summary>
    public async Task<Recorded> RecordDueAsync(Guid tenantId, CancellationToken ct)
    {
        var finished = await EachDueAsync(tenantId, CourierOperationState.Waiting, RecordAsync, CourierOperationState.Overtaken, ct).ConfigureAwait(false);
        await using var db = await dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return new Recorded(finished, await Due(db, CourierOperationState.Recorded).AnyAsync(ct).ConfigureAwait(false));
    }

    /// <summary>Runs the "delivered" step of the orders whose handover is recorded. Returns how many reports it finished.</summary>
    public Task<int> TellDueAsync(Guid tenantId, CancellationToken ct) =>
        EachDueAsync(tenantId, CourierOperationState.Recorded, TellAsync, CourierOperationState.Finished, ct);

    /// <param name="endsAs">What becomes of a report whose tries all failed.</param>
    private async Task<int> EachDueAsync(
        Guid tenantId, CourierOperationState state, Func<Guid, CourierOperation, Task<bool>> handle, CourierOperationState endsAs, CancellationToken ct)
    {
        // First only the ids, from the index alone, then each report on its own. Read together, the search would hold the
        // index while it waits for a report that somebody else is taking, who then waits for the index.
        await using var db = await dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var due = await Due(db, state).OrderBy(o => o.DueAt).ThenBy(o => o.Id).Select(o => o.Id).Take(MaxReports).ToListAsync(ct).ConfigureAwait(false);

        var finished = 0;
        foreach (var id in due)
        {
            if (await db.CourierOperations.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id && o.State == state, ct).ConfigureAwait(false) is not { } report)
                continue;

            bool done;
            try
            {
                // Once started it is not cancelled: a platform that was told and a record of it belong together.
                done = await handle(tenantId, report).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // One report never holds up the others.
                logger.LogError(ex, "A courier's report could not be finished. OperationRowId={OperationRowId} DeliveryId={DeliveryId} State={State}", report.Id, report.DeliveryId, state);
                done = await TryLaterAsync(tenantId, report, endsAs).ConfigureAwait(false);
            }

            if (done)
                finished++;
        }

        return finished;
    }

    /// <summary>Returns whether the report needs nothing more.</summary>
    private async Task<bool> RecordAsync(Guid tenantId, CourierOperation report)
    {
        var deliveryId = report.DeliveryId!.Value;
        var handedOver = report.Kind == CourierOperationKind.Deliver;
        var recorded = await deliveries.RecordReportAsync(
            tenantId, deliveryId, report,
            (db, nowUtc) => MoveAsync(db, report, handedOver ? CourierOperationState.Recorded : CourierOperationState.Finished, handedOver ? nowUtc : null),
            CancellationToken.None).ConfigureAwait(false);
        switch (recorded)
        {
            case DeliveryOutcome.Done:
                return !handedOver;
            case DeliveryOutcome.InvalidStatus or DeliveryOutcome.NotFound:
                logger.LogInformation("A courier's report came to nothing: the delivery had ended. DeliveryId={DeliveryId}", deliveryId);
                return await MoveAsync(tenantId, report, CourierOperationState.Overtaken).ConfigureAwait(false);
            default:
                // Another step of the order is running, or the report was taken by another process: the next pass looks again.
                return false;
        }
    }

    /// <inheritdoc cref="RecordAsync"/>
    private async Task<bool> TellAsync(Guid tenantId, CourierOperation report) =>
        await deliveries.CompleteOrderAsync(tenantId, report.DeliveryId!.Value, DeliveryActor.System).ConfigureAwait(false) switch
        {
            DeliveryOutcome.Busy => false, // Another step of the order is running; the next pass looks again.
            DeliveryOutcome.DoneButOrderNotCompleted => await TryLaterAsync(tenantId, report, CourierOperationState.Finished).ConfigureAwait(false),
            _ => await MoveAsync(tenantId, report, CourierOperationState.Finished).ConfigureAwait(false)
        };

    /// <summary>Makes the try again in a minute, until <see cref="GivesUpAfter"/> has passed since the first one that failed. Returns whether it ended.</summary>
    private async Task<bool> TryLaterAsync(Guid tenantId, CourierOperation report, CourierOperationState endsAs)
    {
        var nowUtc = Now();
        var failingSince = report.FailingSince ?? nowUtc;
        var ends = nowUtc - failingSince >= GivesUpAfter;
        await using var db = await dbFactory.CreateAsync(tenantId, CancellationToken.None).ConfigureAwait(false);
        var moved = await MoveAsync(db, report, ends ? endsAs : report.State, ends ? null : nowUtc + RetryAfter, failingSince).ConfigureAwait(false);
        if (!ends || !moved)
            return false;

        logger.LogWarning(
            "Wasla stopped trying to finish a courier's report; the restaurant completes the order. DeliveryId={DeliveryId} State={State} FailingSinceUtc={FailingSinceUtc}",
            report.DeliveryId, report.State, failingSince);
        return true;
    }

    private async Task<bool> MoveAsync(Guid tenantId, CourierOperation report, CourierOperationState to)
    {
        await using var db = await dbFactory.CreateAsync(tenantId, CancellationToken.None).ConfigureAwait(false);
        return await MoveAsync(db, report, to, dueAt: null).ConfigureAwait(false);
    }

    /// <summary>Only while the report still stands where it was read, so of two processes one moves it.</summary>
    /// <param name="failingSince">Given for a try that failed; the first one stays. Without it the tries of the next state count anew.</param>
    private async Task<bool> MoveAsync(TenantDbContext db, CourierOperation report, CourierOperationState to, DateTime? dueAt, DateTime? failingSince = null)
    {
        var nowUtc = Now();
        return await db.CourierOperations
            .Where(o => o.Id == report.Id && o.State == report.State)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.State, to)
                .SetProperty(o => o.DueAt, dueAt)
                .SetProperty(o => o.FailingSince, o => failingSince == null ? null : o.FailingSince ?? failingSince)
                .SetProperty(o => o.UpdatedAt, nowUtc), CancellationToken.None)
            .ConfigureAwait(false) == 1;
    }

    private IQueryable<CourierOperation> Due(TenantDbContext db, CourierOperationState state)
    {
        var nowUtc = Now();
        return db.CourierOperations.AsNoTracking().Where(o => o.State == state && o.DueAt != null && o.DueAt <= nowUtc);
    }

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}
