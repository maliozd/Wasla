using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Platform;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Sync;
using Wasla.Infrastructure.Tenant;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

/// <summary>A restaurant whose Trendyol GO connection has webhook events to process now.</summary>
public sealed record TrendyolGoWebhookDueConnection(Guid TenantId, Guid ConnectionId);

/// <summary>
/// Processes the stored Trendyol GO Meal webhook events of one restaurant at a time (WAS-175), after they were
/// acknowledged. An event is a signal, not an order:
/// <list type="bullet">
/// <item><c>cancelled</c> with its documented status, for an order Wasla has: that status is applied, without a request.</item>
/// <item>An event polling has covered already (a new package that is stored, or a change polling has read since): done.</item>
/// <item>Anything else: the restaurant's recent packages are read once with its own credentials, for all of its due events
/// together, and stored through the shared ingestion.</item>
/// </list>
/// The shared ingestion keeps every effect single: one order per package, automatic approval and receipts once, one live
/// notice per change. A failed attempt is repeated after <see cref="RetryDelays"/>; after the last one the event is
/// <see cref="ProviderWebhookEventStatus.Failed"/> (it can be replayed), and polling still brings the order.
/// </summary>
public sealed class TrendyolGoMealWebhookProcessor(
    CentralDbContext central,
    ITenantDbContextFactory tenants,
    OrderSyncService sync,
    IOrderStatusMapper statusMapper,
    TrendyolGoWebhookReadLimit reads,
    ILogger<TrendyolGoMealWebhookProcessor> logger,
    TimeProvider time)
{
    /// <summary>How long a claim lasts; an event whose processor stopped is taken up again after it.</summary>
    internal static readonly TimeSpan ClaimDuration = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long one restaurant's run may take. Shorter than a claim, so a run that hangs is over before its events can be
    /// taken up a second time.
    /// </summary>
    internal static readonly TimeSpan RunLimit = TimeSpan.FromSeconds(90);

    /// <summary>The events one run takes; the rest follow in the next.</summary>
    internal const int EventsPerRun = 50;

    /// <summary>
    /// The wait after each failed attempt, in order: after attempt <c>n</c> the event is processed again after
    /// <c>RetryDelays[n - 1]</c>. Short at first, because Trendyol GO was seen announcing a package a moment before it
    /// could be read. About 9 minutes in all; the failure of the last attempt makes the event Failed.
    /// </summary>
    internal static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5)
    ];

    /// <summary>The attempts an event gets: the first one and one after each delay.</summary>
    internal static int MaxAttempts => RetryDelays.Length + 1;

    /// <summary>The wait after attempt <paramref name="failedAttempt"/> (1-based) failed, or null when it was the last one.</summary>
    internal static TimeSpan? RetryDelayAfter(int failedAttempt) =>
        failedAttempt < MaxAttempts ? RetryDelays[Math.Max(failedAttempt, 1) - 1] : null;

    /// <summary>
    /// Up to <paramref name="max"/> restaurants with events to process now, the one that waits longest first, without the
    /// connections in <paramref name="busy"/>. Events of a tenant Wasla Orders does not serve stay as they are (WAS-235).
    /// </summary>
    public async Task<IReadOnlyList<TrendyolGoWebhookDueConnection>> FindDueAsync(IReadOnlyCollection<Guid> busy, int max, CancellationToken ct)
    {
        var due = await (
                from stored in DueAt(Now())
                join tenant in central.Tenants.ActiveOrdersTenants() on stored.TenantId equals tenant.Id
                where !busy.Contains(stored.ConnectionId)
                group stored by new { stored.TenantId, stored.ConnectionId } into connection
                orderby connection.Min(e => e.NextAttemptAtUtc)
                select connection.Key)
            .Take(max)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return due.Select(key => new TrendyolGoWebhookDueConnection(key.TenantId, key.ConnectionId)).ToList();
    }

    /// <summary>Processes one restaurant's due events; returns how many it took. A failure is recorded on the events, not thrown.</summary>
    public async Task<int> ProcessAsync(TrendyolGoWebhookDueConnection due, CancellationToken ct)
    {
        // Checked again right before the events are taken: the tenant may have left Wasla Orders since they were found.
        if (!await sync.ServesTenantAsync(due.TenantId, ct).ConfigureAwait(false))
            return 0;

        var events = await ClaimAsync(due, ct).ConfigureAwait(false);
        if (events.Count == 0)
            return 0;

        using var runLimit = new CancellationTokenSource(RunLimit, time);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct, runLimit.Token);
        try
        {
            await DecideAsync(due, events, run.Token, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Nothing could be decided, for example because the tenant's database is away.
            foreach (var stored in events)
                await RecordFailedAttemptAsync(stored, ex, ct).ConfigureAwait(false);
        }

        return events.Count;
    }

    /// <param name="run">Ends with the run's time limit.</param>
    /// <param name="ct">Ends with the host only: what an event came to is still written after the limit.</param>
    private async Task DecideAsync(TrendyolGoWebhookDueConnection due, List<TrendyolGoWebhookEvent> events, CancellationToken run, CancellationToken ct)
    {
        var connection = await ReadConnectionAsync(due, run).ConfigureAwait(false);
        var toRead = new List<TrendyolGoWebhookEvent>();
        foreach (var stored in events)
        {
            try
            {
                if (await DecideWithoutReadingAsync(due, connection, stored, run).ConfigureAwait(false) is { } decision)
                    await CompleteAsync(stored, decision, ct).ConfigureAwait(false);
                else
                    toRead.Add(stored);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                await RecordFailedAttemptAsync(stored, ex, ct).ConfigureAwait(false);
            }
        }

        if (toRead.Count == 0)
            return;

        Exception? failure = null;
        IReadOnlyDictionary<string, string> packages = new Dictionary<string, string>();
        try
        {
            // One read for all of them, from the oldest on, in one attempt: the events have their own repetitions.
            await reads.WaitAsync(run).ConfigureAwait(false);
            var read = await sync.ReconcileConnectionAsync(due.TenantId, due.ConnectionId, toRead.Min(EventTime), run, retry: false).ConfigureAwait(false);
            packages = read.FetchedStatuses;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            failure = ex;
        }

        foreach (var stored in toRead)
        {
            try
            {
                if (failure is not null && stored.EventType != TrendyolGoMealWebhookEvents.Created)
                    throw failure;

                // A read that failed may still have stored the new package: another order of it could not be saved.
                var orderId = await FindOrderIdAsync(due, stored, run).ConfigureAwait(false);
                if (orderId is null || !Shows(packages, stored))
                    throw failure ?? new PackageNotVisibleException();
                await CompleteAsync(stored, new Decision(ProviderWebhookEventStatus.Processed, "Reconciled", orderId), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                await RecordFailedAttemptAsync(stored, ex, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Whether the read holds what the event announced. A new package does as soon as its order is stored. For any other
    /// event the order was there before, so it proves nothing: the package itself must have been returned, and with the
    /// status a cancellation announced. On Stage a read right after a cancellation was seen without the package
    /// (2027-01-01), because the change was dated a second after the read's own end.
    /// </summary>
    private static bool Shows(IReadOnlyDictionary<string, string> packages, TrendyolGoWebhookEvent stored) =>
        stored.EventType == TrendyolGoMealWebhookEvents.Created
        || (packages.TryGetValue(stored.ExternalOrderId, out var status)
            && (stored.PackageStatus is null || string.Equals(status, stored.PackageStatus, StringComparison.OrdinalIgnoreCase)));

    /// <summary>What becomes of the event without asking Trendyol GO, or null when the packages have to be read.</summary>
    private async Task<Decision?> DecideWithoutReadingAsync(
        TrendyolGoWebhookDueConnection due,
        StoredConnection? connection,
        TrendyolGoWebhookEvent stored,
        CancellationToken ct)
    {
        // Removed since. Its orders stay as they are, as with polling.
        if (connection is null)
            return new Decision(ProviderWebhookEventStatus.Rejected, "ConnectionMissing", null);

        var orderId = await FindOrderIdAsync(due, stored, ct).ConfigureAwait(false);

        // WAS-375: Trendyol GO closes a package as UnSupplied also when only some of its products were taken out, and goes on
        // with a new one. The event does not decide which it is; the package does, so it is read. An inactive connection
        // (WAS-343) reads nothing and keeps the event's own status.
        var readsThePackage = connection.IsActive && stored.EventType == TrendyolGoMealWebhookEvents.Unsupplied;
        if (stored.PackageStatus is { } packageStatus && orderId is not null && !readsThePackage)
        {
            var observation = new OrderStatusObservation(
                FoodPlatform.TrendyolYemek,
                stored.ExternalOrderId,
                statusMapper.MapToInternalStatus(FoodPlatform.TrendyolYemek, packageStatus),
                packageStatus,
                stored.CancelReasonCode);
            var result = await sync.ApplyStatusObservationAsync(due.TenantId, due.ConnectionId, observation, milestonesObservedLive: IsRecent(stored), ct)
                .ConfigureAwait(false);
            return new Decision(ProviderWebhookEventStatus.Processed, result.Updated ? "StatusApplied" : "StatusUnchanged", orderId);
        }

        if (!connection.IsActive)
            return new Decision(ProviderWebhookEventStatus.Processed, "ConnectionInactive", null);

        // Polling was faster, or the event is an old one: after a switched-off registration a whole day of them can come.
        if (orderId is not null && (stored.EventType == TrendyolGoMealWebhookEvents.Created || PolledSince(connection, stored)))
            return new Decision(ProviderWebhookEventStatus.Processed, "AlreadyKnown", orderId);

        return null;
    }

    /// <summary>
    /// Whether polling has read everything that changed up to the event's time, with the tolerance it uses itself for clocks
    /// that differ and for changes that can be read a little late.
    /// </summary>
    private static bool PolledSince(StoredConnection connection, TrendyolGoWebhookEvent stored) =>
        connection.LastSuccessfulSync is { } polledUpTo
        && OrderFetchWindowPlanner.AsUtc(polledUpTo) >= EventTime(stored) + OrderFetchWindowPlanner.CheckpointOverlap;

    private Task<Guid?> FindOrderIdAsync(TrendyolGoWebhookDueConnection due, TrendyolGoWebhookEvent stored, CancellationToken ct) =>
        sync.FindOrderIdAsync(due.TenantId, FoodPlatform.TrendyolYemek, stored.ExternalOrderId, ct);

    private async Task<StoredConnection?> ReadConnectionAsync(TrendyolGoWebhookDueConnection due, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(due.TenantId, ct).ConfigureAwait(false);
        return await db.PlatformConnections.AsNoTracking()
            .Where(c => c.Id == due.ConnectionId && c.Platform == FoodPlatform.TrendyolYemek)
            .Select(c => new StoredConnection(c.IsActive, c.LastSuccessfulSync))
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    private IQueryable<TrendyolGoWebhookEvent> DueAt(DateTime now) =>
        central.TrendyolGoWebhookEvents.AsNoTracking()
            .Where(e => (e.Status == ProviderWebhookEventStatus.Pending && e.NextAttemptAtUtc <= now)
                        || (e.Status == ProviderWebhookEventStatus.Processing && e.LockedUntilUtc < now));

    /// <summary>
    /// Takes the restaurant's due events, oldest first. Each is taken by one conditional update, so of several processors
    /// (or Worker processes) only one gets it.
    /// </summary>
    private async Task<List<TrendyolGoWebhookEvent>> ClaimAsync(TrendyolGoWebhookDueConnection due, CancellationToken ct)
    {
        var now = Now();
        var lockedUntil = now + ClaimDuration;
        var events = await DueAt(now)
            .Where(e => e.TenantId == due.TenantId && e.ConnectionId == due.ConnectionId)
            .OrderBy(e => e.ReceivedAtUtc)
            .Take(EventsPerRun)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var claimed = new List<TrendyolGoWebhookEvent>(events.Count);
        foreach (var stored in events)
        {
            var taken = await central.TrendyolGoWebhookEvents
                .Where(e => e.Id == stored.Id && e.Status == stored.Status && e.Attempts == stored.Attempts)
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(e => e.Status, ProviderWebhookEventStatus.Processing)
                        .SetProperty(e => e.LockedUntilUtc, lockedUntil)
                        .SetProperty(e => e.Attempts, e => e.Attempts + 1),
                    ct)
                .ConfigureAwait(false);
            if (taken == 0)
                continue;

            stored.Status = ProviderWebhookEventStatus.Processing;
            stored.Attempts++;
            claimed.Add(stored);
        }

        return claimed;
    }

    /// <summary>The event while this processor still holds it: nobody has taken it up again since.</summary>
    private IQueryable<TrendyolGoWebhookEvent> Held(TrendyolGoWebhookEvent stored) =>
        central.TrendyolGoWebhookEvents
            .Where(e => e.Id == stored.Id && e.Status == ProviderWebhookEventStatus.Processing && e.Attempts == stored.Attempts);

    private async Task CompleteAsync(TrendyolGoWebhookEvent stored, Decision decision, CancellationToken ct)
    {
        var now = Now();
        await Held(stored)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(e => e.Status, decision.Status)
                    .SetProperty(e => e.Outcome, decision.Outcome)
                    .SetProperty(e => e.OrderId, decision.OrderId)
                    .SetProperty(e => e.LockedUntilUtc, (DateTime?)null)
                    .SetProperty(e => e.LastError, (string?)null)
                    .SetProperty(e => e.ProcessedAtUtc, now),
                ct)
            .ConfigureAwait(false);

        logger.LogInformation(
            "Trendyol GO Meal webhook event processed. EventId={EventId}, TenantId={TenantId}, EventType={EventType}, ExternalOrderId={ExternalOrderId}, Status={Status}, Outcome={Outcome}, OrderId={OrderId}, SecondsSinceReceived={SecondsSinceReceived}",
            stored.Id,
            stored.TenantId,
            stored.EventType,
            stored.ExternalOrderId,
            decision.Status,
            decision.Outcome,
            decision.OrderId,
            Math.Round((now - OrderFetchWindowPlanner.AsUtc(stored.ReceivedAtUtc)).TotalSeconds, 1));
    }

    private async Task RecordFailedAttemptAsync(TrendyolGoWebhookEvent stored, Exception ex, CancellationToken ct)
    {
        var retryAfter = RetryDelayAfter(stored.Attempts);
        var exhausted = retryAfter is null;
        var nextAttemptAt = Now() + (retryAfter ?? TimeSpan.Zero);
        var notVisible = ex is PackageNotVisibleException;
        var message = notVisible ? ex.Message : OrderSyncService.SanitizeErrorMessage(ex);

        await Held(stored)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(e => e.Status, exhausted ? ProviderWebhookEventStatus.Failed : ProviderWebhookEventStatus.Pending)
                    .SetProperty(e => e.NextAttemptAtUtc, nextAttemptAt)
                    .SetProperty(e => e.Outcome, notVisible ? "PackageNotVisible" : "Error")
                    .SetProperty(e => e.LastError, message)
                    .SetProperty(e => e.LockedUntilUtc, (DateTime?)null),
                ct)
            .ConfigureAwait(false);

        // The first two of these are expected now and then: the package can be read a moment after its event.
        logger.Log(
            notVisible && stored.Attempts <= 2 ? LogLevel.Information : LogLevel.Warning,
            "Trendyol GO Meal webhook event not processed yet. EventId={EventId}, TenantId={TenantId}, EventType={EventType}, ExternalOrderId={ExternalOrderId}, Attempt={Attempt}, Exhausted={Exhausted}, ErrorType={ErrorType}, Error={Error}",
            stored.Id,
            stored.TenantId,
            stored.EventType,
            stored.ExternalOrderId,
            stored.Attempts,
            exhausted,
            ex.GetType().Name,
            message);
    }

    private static DateTime EventTime(TrendyolGoWebhookEvent stored) =>
        OrderFetchWindowPlanner.AsUtc(stored.EventTimestampUtc ?? stored.ReceivedAtUtc);

    private bool IsRecent(TrendyolGoWebhookEvent stored) => Now() - EventTime(stored) <= OrderSyncService.MilestoneObservationLimit;

    private DateTime Now() => time.GetUtcNow().UtcDateTime;

    private sealed record StoredConnection(bool IsActive, DateTime? LastSuccessfulSync);

    private sealed record Decision(ProviderWebhookEventStatus Status, string Outcome, Guid? OrderId);

    /// <summary>The read succeeded but did not return the event's package, or not as the event announced it (yet).</summary>
    private sealed class PackageNotVisibleException() : Exception("Trendyol GO does not show the event's package, or its change, yet.");
}
