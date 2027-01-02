using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.Deliveries;

/// <summary>
/// <see cref="ICourierStepService"/> (WAS-428) over <see cref="DeliveryService"/>, which holds the rules. Every operation is
/// a row of <see cref="CourierOperation"/>.
/// </summary>
/// <remarks>
/// The operations of one courier run one after another, in every process (<see cref="TenantApplicationLock"/>): the second
/// of two requests with one number waits and finds the first one's answer, and a third is told at once that the courier is
/// busy (<see cref="CourierStepTurns"/>). A step that only writes to the tenant's database
/// stores its row in its own transaction, so the two are never apart. A trip asks a platform for each package, so its row
/// is written after it; if the process stops in between, the repeated request goes through the packages again, and a
/// package that left is answered as it stands without telling the platform twice.
/// </remarks>
internal sealed class CourierStepService(
    ITenantDbContextFactory dbFactory, DeliveryService deliveries, CourierStepTurns turns, TimeProvider time, ILogger<CourierStepService> logger)
    : ICourierStepService
{
    /// <summary>How long a request waits for the courier's running one. Shorter than the phone's own patience.</summary>
    internal static readonly TimeSpan TurnWait = TimeSpan.FromSeconds(15);

    public Task<CourierStepResult> RefuseAsync(CourierStep step, Guid packageId, DeliveryRefusalReason reason, CancellationToken ct) =>
        OnceAsync(step, CourierOperationKind.Refuse, packageId, [(int)reason], async (_, row) =>
        {
            row.Outcome = (int)CourierStepOutcome.Accepted;
            return Outcome(await deliveries
                .RefuseAsync(step.TenantId, packageId, step.CourierId, reason, (db, _) => AddAsync(db, row), CancellationToken.None)
                .ConfigureAwait(false));
        }, ct);

    public async Task<CourierStepResult> StartTripAsync(CourierStep step, IReadOnlyCollection<Guid> packageIds, CancellationToken ct)
    {
        var packages = packageIds.Distinct().ToList();
        var result = await OnceAsync(step, CourierOperationKind.StartTrip, packageId: null, packages.Order().Cast<object>(), async (db, row) =>
        {
            var departures = await deliveries
                .StartTripAsync(step.TenantId, step.CourierId, packages, DeliveryActor.Courier(step.CourierId), CancellationToken.None)
                .ConfigureAwait(false);
            if (departures.Any(d => d.Outcome == DeliveryOutcome.ModuleClosed))
                return CourierStepOutcome.ModuleClosed;
            // Nothing in it was ever this courier's: answered like any other package that is not there, and not kept.
            if (departures.All(d => d.Outcome == DeliveryOutcome.NotFound))
                return CourierStepOutcome.NotFound;

            row.Outcome = (int)CourierStepOutcome.Accepted;
            // Only the courier's own packages: a phone could otherwise fill the database with numbers it made up.
            row.Packages = JsonSerializer.Serialize(departures.Where(d => d.Outcome != DeliveryOutcome.NotFound));
            await StoreAsync(db, row).ConfigureAwait(false);
            return CourierStepOutcome.Accepted;
        }, ct).ConfigureAwait(false);

        // A package the row does not name was not there. The number allows no other packages, so the answer stays the same.
        return result.Packages is not { } stored
            ? result
            : result with { Packages = packages.Select(id => stored.FirstOrDefault(d => d.DeliveryId == id) ?? new PackageDeparture(id, DeliveryOutcome.NotFound)).ToList() };
    }

    public Task<CourierStepResult> DeliverAsync(CourierStep step, Guid packageId, DeliveryRecipient? recipient, CancellationToken ct) =>
        ReportAsync(step, CourierOperationKind.Deliver, packageId, recipient, reason: null, ct);

    public Task<CourierStepResult> ReportUndeliveredAsync(CourierStep step, Guid packageId, UndeliveredReason reason, CancellationToken ct) =>
        reason == UndeliveredReason.CourierRemoved
            ? Task.FromResult(new CourierStepResult(CourierStepOutcome.ReasonNotAllowed))
            : ReportAsync(step, CourierOperationKind.ReportUndelivered, packageId, recipient: null, reason, ct);

    private Task<CourierStepResult> ReportAsync(
        CourierStep step, CourierOperationKind kind, Guid packageId, DeliveryRecipient? recipient, UndeliveredReason? reason, CancellationToken ct)
    {
        // Before the step waits for its turn, which would make the press look later than it was.
        var arrivedAtUtc = time.GetUtcNow().UtcDateTime;
        return OnceAsync(step, kind, packageId, [(int?)recipient ?? (int?)reason ?? 0], async (_, row) =>
        {
            var another = false;
            var outcome = await deliveries.AcceptReportAsync(step.TenantId, packageId, step.CourierId, async (db, delivery, nowUtc) =>
            {
                another = await db.CourierOperations
                    .AnyAsync(o => o.DeliveryId == packageId && o.State == CourierOperationState.Waiting, CancellationToken.None)
                    .ConfigureAwait(false);
                if (another)
                    return false;

                row.Outcome = (int)CourierStepOutcome.Accepted;
                row.State = CourierOperationState.Waiting;
                row.Recipient = recipient;
                row.UndeliveredReason = reason;
                row.PressedAt = PressedAt(step.PressedAgo, arrivedAtUtc, delivery);
                row.CreatedAt = nowUtc;
                row.UndoUntil = nowUtc + CourierLimits.UndoTime;
                row.DueAt = row.UndoUntil;
                await AddAsync(db, row).ConfigureAwait(false);
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
            return another ? CourierStepOutcome.AlreadyReported : Outcome(outcome);
        }, ct);
    }

    /// <summary>
    /// When the courier pressed, or null when the phone did not say it or cannot be right: a press before the package was
    /// even given to them. One after that but before the departure happens when the departure itself arrived late; the
    /// package is then reported the moment it left.
    /// </summary>
    private static DateTime? PressedAt(TimeSpan? ago, DateTime arrivedAtUtc, Delivery delivery)
    {
        if (ago is not { } before || before < TimeSpan.Zero || before > arrivedAtUtc - delivery.AssignedAt)
            return null;

        // Without a time of departure the platform reported it, and the last change is when that was recorded.
        var leftAtUtc = delivery.DepartedAt ?? delivery.UpdatedAt;
        var pressedAtUtc = arrivedAtUtc - before;
        return pressedAtUtc < leftAtUtc ? leftAtUtc : pressedAtUtc;
    }

    public Task<CourierStepResult> UndoAsync(CourierStep step, Guid packageId, Guid undoneOperationId, CancellationToken ct) =>
        OnceAsync(step, CourierOperationKind.Undo, packageId, [undoneOperationId], async (db, row) =>
        {
            if (!await deliveries.IsOpenAsync(step.TenantId, CancellationToken.None).ConfigureAwait(false))
                return CourierStepOutcome.ModuleClosed;
            if (undoneOperationId == step.OperationId
                || !await db.Deliveries.AnyAsync(d => d.Id == packageId && d.CourierId == step.CourierId, CancellationToken.None).ConfigureAwait(false))
                return CourierStepOutcome.NotFound;

            await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
            var nowUtc = row.CreatedAt;

            // Wasla.Worker takes the report with the same condition on its state, so exactly one of the two gets it.
            var undone = await db.CourierOperations
                .Where(o => o.CourierId == step.CourierId && o.OperationId == undoneOperationId && o.DeliveryId == packageId
                            && o.State == CourierOperationState.Waiting && o.UndoUntil > nowUtc)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.State, CourierOperationState.Undone)
                    .SetProperty(o => o.DueAt, (DateTime?)null)
                    .SetProperty(o => o.UpdatedAt, nowUtc), CancellationToken.None)
                .ConfigureAwait(false) > 0;
            if (!undone)
            {
                var report = await FindAsync(db, step.CourierId, undoneOperationId).ConfigureAwait(false);
                if (report is null)
                {
                    await AddAsync(db, new CourierOperation
                    {
                        CourierId = step.CourierId,
                        OperationId = undoneOperationId,
                        Kind = CourierOperationKind.NeverArrived,
                        DeliveryId = packageId,
                        Outcome = (int)CourierStepOutcome.Undone,
                        State = CourierOperationState.Undone,
                        CreatedAt = nowUtc,
                        UpdatedAt = nowUtc
                    }).ConfigureAwait(false);
                }

                undone = report is null || (report.State == CourierOperationState.Undone && report.DeliveryId == packageId);
            }

            var outcome = undone ? CourierStepOutcome.Accepted : CourierStepOutcome.TooLate;
            row.Outcome = (int)outcome;
            await AddAsync(db, row).ConfigureAwait(false);
            await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return outcome;
        }, ct);

    /// <summary>
    /// Answers a number that was seen before from its row, and otherwise runs <paramref name="run"/>, which stores the row
    /// when the step is accepted. A refusal is stored here. An answer that may be different the next time (busy, no such
    /// package, a closed module) is not stored, so the phone may send the same number again.
    /// </summary>
    private async Task<CourierStepResult> OnceAsync(
        CourierStep step, CourierOperationKind kind, Guid? packageId, IEnumerable<object> content,
        Func<TenantDbContext, CourierOperation, Task<CourierStepOutcome>> run, CancellationToken ct)
    {
        using var place = turns.TryTake(step.CourierId);
        if (place is null)
            return new CourierStepResult(CourierStepOutcome.Busy);

        await using var db = await dbFactory.CreateAsync(step.TenantId, ct).ConfigureAwait(false);
        await using var turn = await TenantApplicationLock.TryAcquireAsync(
            db, $"Wasla.CourierPhone.{step.CourierId:D}", "A courier's steps require the tenant database on SQL Server.", TurnWait, ct).ConfigureAwait(false);
        if (turn is null)
            return new CourierStepResult(CourierStepOutcome.Busy);

        // From here the step no longer follows the request: on the road the phone often loses the connection.
        var hash = Hash(kind, packageId, content);
        if (await FindAsync(db, step.CourierId, step.OperationId).ConfigureAwait(false) is { } earlier)
            return earlier.ContentHash is null || earlier.ContentHash.AsSpan().SequenceEqual(hash) ? Answer(earlier) : new CourierStepResult(CourierStepOutcome.OperationReused);

        var nowUtc = time.GetUtcNow().UtcDateTime;
        var row = new CourierOperation
        {
            CourierId = step.CourierId,
            OperationId = step.OperationId,
            Kind = kind,
            DeliveryId = packageId,
            ContentHash = hash,
            State = CourierOperationState.Finished,
            CreatedAt = nowUtc,
            UpdatedAt = nowUtc
        };
        var outcome = await run(db, row).ConfigureAwait(false);
        if (row.Id == 0 && outcome is CourierStepOutcome.StateChanged or CourierStepOutcome.ReasonNotAllowed or CourierStepOutcome.AlreadyReported)
        {
            row.Outcome = (int)outcome;
            await StoreAsync(db, row).ConfigureAwait(false);
        }

        logger.LogInformation(
            "Courier step. CourierId={CourierId} Kind={Kind} DeliveryId={DeliveryId} Outcome={Outcome}", step.CourierId, kind, packageId, outcome);
        return row.Id == 0 ? new CourierStepResult(outcome) : Answer(row);
    }

    private static CourierStepOutcome Outcome(DeliveryOutcome outcome) => outcome switch
    {
        DeliveryOutcome.Done => CourierStepOutcome.Accepted,
        DeliveryOutcome.InvalidStatus => CourierStepOutcome.StateChanged,
        DeliveryOutcome.InvalidReason => CourierStepOutcome.ReasonNotAllowed,
        DeliveryOutcome.NotFound => CourierStepOutcome.NotFound,
        DeliveryOutcome.ModuleClosed => CourierStepOutcome.ModuleClosed,
        _ => CourierStepOutcome.Busy
    };

    private static CourierStepResult Answer(CourierOperation row) => new(
        (CourierStepOutcome)row.Outcome,
        row.UndoUntil,
        row.Packages is null ? null : JsonSerializer.Deserialize<List<PackageDeparture>>(row.Packages));

    private static Task<CourierOperation?> FindAsync(TenantDbContext db, Guid courierId, Guid operationId) =>
        db.CourierOperations.AsNoTracking()
            .FirstOrDefaultAsync(o => o.CourierId == courierId && o.OperationId == operationId, CancellationToken.None);

    private static Task AddAsync(TenantDbContext db, CourierOperation row) => DeliveryRecords.InsertAsync(db, row, CancellationToken.None);

    private static async Task StoreAsync(TenantDbContext db, CourierOperation row)
    {
        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
        await AddAsync(db, row).ConfigureAwait(false);
        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static byte[] Hash(CourierOperationKind kind, Guid? packageId, IEnumerable<object> content) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', [((int)kind), packageId, .. content])));
}
