using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Platform;
using Wasla.Integrations.Platform;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Sync;
using Wasla.Integrations.Platform.TrendyolGo;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

/// <summary>
/// Processes the stored Trendyol GO Meal webhook events of the stage pilot, after they were acknowledged. Every event
/// is claimed by one processor at a time, checked against the configured connection, and then:
/// <list type="bullet">
/// <item><c>created</c>, <c>shipped</c>, <c>delivered</c>: a targeted reconciliation reads the connection's recent
/// packages back with its own credentials and ingests them through the shared path. The <c>created</c> payload is not
/// mapped directly: its documented differences from the polling package (no <c>packageModificationDate</c>,
/// <c>timestamp</c> in place of <c>packageCreationDate</c>, <c>lines[].quantity</c>) are not yet verified against
/// stage. No event name is mapped to a status.</item>
/// <item><c>cancelled</c>, <c>unsupplied</c>: their own <c>status</c> field is a documented package status. For an
/// order Wasla has stored it is applied as a status-only observation, with the numeric <c>cancelInfo.reasonCode</c> when
/// the event has one; otherwise the event is reconciled.</item>
/// </list>
/// The shared ingestion path keeps every effect single: one order per package, auto-approve and receipts once, one live
/// notification per change. A failed attempt is retried with backoff; after the last one the event is
/// <see cref="ProviderWebhookEventStatus.Failed"/> (it can be replayed) and checkpointed polling still imports the order.
/// </summary>
public sealed class TrendyolGoMealWebhookProcessor
{
    /// <summary>How long a claim lasts; an event whose processor stopped is taken up again after it.</summary>
    internal static readonly TimeSpan ClaimDuration = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The wait after each failed attempt, in order: after attempt <c>n</c> the event is retried after
    /// <c>RetryDelays[n - 1]</c>. Every delay is used: an event gets <see cref="MaxAttempts"/> attempts (10 s, 30 s,
    /// 1 min, 2 min and 5 min apart, about 8 min 40 s in all), and the failure of the last one makes it Failed.
    /// </summary>
    internal static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5)
    ];

    /// <summary>The attempts an event gets: the first one and one retry after each delay.</summary>
    internal static int MaxAttempts => RetryDelays.Length + 1;

    /// <summary>
    /// The wait before the next attempt after attempt <paramref name="failedAttempt"/> (1-based) failed, or null when it
    /// was the last one and the event becomes Failed.
    /// </summary>
    internal static TimeSpan? RetryDelayAfter(int failedAttempt) =>
        failedAttempt < MaxAttempts ? RetryDelays[Math.Max(failedAttempt, 1) - 1] : null;

    private readonly TrendyolGoMealWebhookPilotOptions _options;
    private readonly ITenantDbContextFactory _tenants;
    private readonly OrderSyncService _sync;
    private readonly IOrderStatusMapper _statusMapper;
    private readonly ILogger<TrendyolGoMealWebhookProcessor> _logger;
    private readonly TimeProvider _time;

    public TrendyolGoMealWebhookProcessor(
        IOptions<TrendyolGoMealWebhookPilotOptions> options,
        ITenantDbContextFactory tenants,
        OrderSyncService sync,
        IOrderStatusMapper statusMapper,
        ILogger<TrendyolGoMealWebhookProcessor> logger,
        TimeProvider time)
    {
        _options = options.Value;
        _tenants = tenants;
        _sync = sync;
        _statusMapper = statusMapper;
        _logger = logger;
        _time = time;
    }

    public bool IsEnabled => _options.Enabled;

    /// <summary>Processes up to <paramref name="maxEvents"/> due events, oldest first; returns how many it processed.</summary>
    public async Task<int> ProcessDueAsync(int maxEvents, CancellationToken ct)
    {
        if (!_options.Enabled)
            return 0;

        // WAS-235: events of a tenant that is not assigned to Wasla Orders stay pending, unread and unapplied.
        if (!await ServesPilotTenantAsync(ct).ConfigureAwait(false))
            return 0;

        var now = Now();
        List<Guid> due;
        await using (var db = await _tenants.CreateAsync(_options.TenantId, ct).ConfigureAwait(false))
        {
            due = await db.ProviderWebhookEvents.AsNoTracking()
                .Where(e => (e.Status == ProviderWebhookEventStatus.Pending && e.NextAttemptAt <= now)
                            || (e.Status == ProviderWebhookEventStatus.Processing && e.LockedUntil < now))
                .OrderBy(e => e.ReceivedAt)
                .Select(e => e.Id)
                .Take(maxEvents)
                .ToListAsync(ct)
                .ConfigureAwait(false);
        }

        var processed = 0;
        foreach (var id in due)
        {
            // Checked again before every claim, the first one included: the assignment can change after the list is
            // read, and a change then stops processing before the next event is claimed.
            if (!await ServesPilotTenantAsync(ct).ConfigureAwait(false))
                break;

            if (!await TryClaimAsync(id, ct).ConfigureAwait(false))
                continue;

            await ProcessClaimedAsync(id, ct).ConfigureAwait(false);
            processed++;
        }

        return processed;
    }

    private async Task<bool> ServesPilotTenantAsync(CancellationToken ct)
    {
        if (await _sync.ServesTenantAsync(_options.TenantId, ct).ConfigureAwait(false))
            return true;

        _logger.LogWarning(
            "Trendyol GO Meal webhook events not processed: the pilot tenant is not assigned to Wasla Orders. TenantId={TenantId}",
            _options.TenantId);
        return false;
    }

    /// <summary>
    /// Puts a failed or processed event back in the queue with fresh attempts. Safe because processing is idempotent: a
    /// replay never creates a second order or repeats a side effect. Rejected and ignored events are never replayed.
    /// </summary>
    public async Task<bool> ReplayAsync(Guid eventId, CancellationToken ct)
    {
        await using var db = await _tenants.CreateAsync(_options.TenantId, ct).ConfigureAwait(false);
        return await ReplayAsync(db, eventId, Now(), ct).ConfigureAwait(false);
    }

    /// <summary><see cref="ReplayAsync(Guid, CancellationToken)"/> on a given tenant database (the CLI's).</summary>
    public static async Task<bool> ReplayAsync(TenantDbContext db, Guid eventId, DateTime now, CancellationToken ct)
    {
        var changed = await db.ProviderWebhookEvents
            .Where(e => e.Id == eventId
                        && (e.Status == ProviderWebhookEventStatus.Failed || e.Status == ProviderWebhookEventStatus.Processed))
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, ProviderWebhookEventStatus.Pending)
                .SetProperty(e => e.Attempts, 0)
                .SetProperty(e => e.NextAttemptAt, now)
                .SetProperty(e => e.LockedUntil, (DateTime?)null)
                .SetProperty(e => e.LastError, (string?)null)
                .SetProperty(e => e.UpdatedAt, now), ct)
            .ConfigureAwait(false);
        return changed == 1;
    }

    private async Task<bool> TryClaimAsync(Guid id, CancellationToken ct)
    {
        var now = Now();
        var lockedUntil = now + ClaimDuration;
        await using var db = await _tenants.CreateAsync(_options.TenantId, ct).ConfigureAwait(false);
        // One conditional update: of several processors (or Worker processes) only one moves the row to Processing.
        var claimed = await db.ProviderWebhookEvents
            .Where(e => e.Id == id
                        && ((e.Status == ProviderWebhookEventStatus.Pending && e.NextAttemptAt <= now)
                            || (e.Status == ProviderWebhookEventStatus.Processing && e.LockedUntil < now)))
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, ProviderWebhookEventStatus.Processing)
                .SetProperty(e => e.LockedUntil, lockedUntil)
                .SetProperty(e => e.Attempts, e => e.Attempts + 1)
                .SetProperty(e => e.UpdatedAt, now), ct)
            .ConfigureAwait(false);
        return claimed == 1;
    }

    private async Task ProcessClaimedAsync(Guid id, CancellationToken ct)
    {
        ProviderWebhookEvent stored;
        await using (var db = await _tenants.CreateAsync(_options.TenantId, ct).ConfigureAwait(false))
            stored = await db.ProviderWebhookEvents.AsNoTracking().SingleAsync(e => e.Id == id, ct).ConfigureAwait(false);

        Decision decision;
        try
        {
            decision = await DecideAsync(stored, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Host shutdown: the claim expires and the event is taken up again.
            throw;
        }
        catch (Exception ex)
        {
            await RecordFailedAttemptAsync(stored, ex, ct).ConfigureAwait(false);
            return;
        }

        await CompleteAsync(stored, decision, ct).ConfigureAwait(false);
    }

    private async Task<Decision> DecideAsync(ProviderWebhookEvent stored, CancellationToken ct)
    {
        var (connectionCheck, connectionActive) = await CheckConnectionAsync(ct).ConfigureAwait(false);
        if (connectionCheck is not null)
            return connectionCheck;

        // No tenant setting stops order intake (WAS-343). An inactive connection brings no new orders, but a documented
        // cancellation of an order Wasla already has from it is still applied.
        var expectedStatus = TrendyolGoMealWebhookEvents.DocumentedCancellationStatus(stored.EventType);
        var (reportedStatus, reasonCode) = ReadCancellation(stored.PayloadJson);
        if (expectedStatus is not null && reportedStatus == expectedStatus)
        {
            var orderId = await _sync.FindOrderIdAsync(_options.TenantId, FoodPlatform.TrendyolYemek, stored.ExternalOrderId, ct).ConfigureAwait(false);
            if (orderId is not null && !await MayBeAboutSingleProductsAsync(orderId.Value, ct).ConfigureAwait(false))
            {
                var observation = new OrderStatusObservation(
                    FoodPlatform.TrendyolYemek,
                    stored.ExternalOrderId,
                    _statusMapper.MapToInternalStatus(FoodPlatform.TrendyolYemek, expectedStatus),
                    expectedStatus,
                    reasonCode);
                var result = await _sync.ApplyStatusObservationAsync(
                        _options.TenantId,
                        _options.PlatformConnectionId,
                        observation,
                        milestonesObservedLive: IsRecent(stored),
                        ct)
                    .ConfigureAwait(false);
                return new Decision(ProviderWebhookEventStatus.Processed, result.Updated ? "StatusApplied" : "StatusUnchanged", orderId);
            }
        }

        if (!connectionActive)
            return new Decision(ProviderWebhookEventStatus.Processed, "ConnectionInactive", null);

        if (stored.EventType is TrendyolGoMealWebhookEvents.Created
            or TrendyolGoMealWebhookEvents.Shipped
            or TrendyolGoMealWebhookEvents.Delivered
            || expectedStatus is not null)
        {
            await _sync.ReconcileConnectionAsync(
                    _options.TenantId,
                    _options.PlatformConnectionId,
                    stored.EventTimestampUtc ?? stored.ReceivedAt,
                    ct)
                .ConfigureAwait(false);
            var orderId = await _sync.FindOrderIdAsync(_options.TenantId, FoodPlatform.TrendyolYemek, stored.ExternalOrderId, ct).ConfigureAwait(false);
            return orderId is not null
                ? new Decision(ProviderWebhookEventStatus.Processed, "Reconciled", orderId)
                : throw new PackageNotVisibleException();
        }

        // Stored as Pending but not an event Wasla acts on: never touch an order for it.
        return new Decision(ProviderWebhookEventStatus.Ignored, "UndocumentedEventType", null);
    }

    /// <summary>
    /// Products of the order were taken out, or Wasla asked for it (WAS-375). Whether Trendyol GO also sends
    /// <c>unsupplied</c> for a part of an order is not documented, so for such an order the event cancels nothing by
    /// itself: the package is read again and says what is left.
    /// </summary>
    private async Task<bool> MayBeAboutSingleProductsAsync(Guid orderId, CancellationToken ct)
    {
        await using var db = await _tenants.CreateAsync(_options.TenantId, ct).ConfigureAwait(false);
        return await db.Orders.AsNoTracking()
            .AnyAsync(o => o.Id == orderId && (o.ItemRemovalState != null || o.RemovedItemsJson != null), ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// No decision when the configured connection is the pilot's: the tenant's Trendyol GO connection with the configured
    /// seller and store, with whether it is active. Otherwise the event is refused and nothing is changed.
    /// </summary>
    private async Task<(Decision? Refusal, bool Active)> CheckConnectionAsync(CancellationToken ct)
    {
        await using var db = await _tenants.CreateAsync(_options.TenantId, ct).ConfigureAwait(false);
        var connection = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == _options.PlatformConnectionId, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("The configured platform connection is missing.");

        if (_options.IdentifiesPilotConnection(connection))
            return (null, connection.IsActive);

        _logger.LogError(
            "Trendyol GO Meal webhook pilot: the configured connection does not match the configured seller and store; the event was refused. ConnectionId={ConnectionId}",
            _options.PlatformConnectionId);
        return (new Decision(ProviderWebhookEventStatus.Rejected, "ConnectionMismatch", null), connection.IsActive);
    }

    private bool IsRecent(ProviderWebhookEvent stored) =>
        stored.EventTimestampUtc is { } at && Now() - at <= OrderSyncService.MilestoneObservationLimit;

    private async Task CompleteAsync(ProviderWebhookEvent stored, Decision decision, CancellationToken ct)
    {
        var now = Now();
        await using var db = await _tenants.CreateAsync(_options.TenantId, ct).ConfigureAwait(false);
        await db.ProviderWebhookEvents
            .Where(e => e.Id == stored.Id && e.Status == ProviderWebhookEventStatus.Processing)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, decision.Status)
                .SetProperty(e => e.Outcome, decision.Outcome)
                .SetProperty(e => e.OrderId, decision.OrderId)
                .SetProperty(e => e.LockedUntil, (DateTime?)null)
                .SetProperty(e => e.LastError, (string?)null)
                .SetProperty(e => e.ProcessedAt, now)
                .SetProperty(e => e.UpdatedAt, now), ct)
            .ConfigureAwait(false);

        _logger.LogInformation(
            "Trendyol GO Meal webhook processed. EventId={EventId}, EventType={EventType}, ExternalOrderId={ExternalOrderId}, Status={Status}, Outcome={Outcome}, OrderId={OrderId}",
            stored.Id,
            stored.EventType,
            stored.ExternalOrderId,
            decision.Status,
            decision.Outcome,
            decision.OrderId);
    }

    private async Task RecordFailedAttemptAsync(ProviderWebhookEvent stored, Exception ex, CancellationToken ct)
    {
        var now = Now();
        var attempt = stored.Attempts;
        var retryAfter = RetryDelayAfter(attempt);
        var exhausted = retryAfter is null;
        var nextAttemptAt = now + (retryAfter ?? TimeSpan.Zero);
        var message = ex is PackageNotVisibleException
            ? "The reconciliation did not return the package yet."
            : OrderSyncService.SanitizeErrorMessage(ex);

        await using var db = await _tenants.CreateAsync(_options.TenantId, ct).ConfigureAwait(false);
        await db.ProviderWebhookEvents
            .Where(e => e.Id == stored.Id && e.Status == ProviderWebhookEventStatus.Processing)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, exhausted ? ProviderWebhookEventStatus.Failed : ProviderWebhookEventStatus.Pending)
                .SetProperty(e => e.NextAttemptAt, nextAttemptAt)
                .SetProperty(e => e.Outcome, ex is PackageNotVisibleException ? "PackageNotVisible" : "Error")
                .SetProperty(e => e.LastError, message)
                .SetProperty(e => e.LockedUntil, (DateTime?)null)
                .SetProperty(e => e.UpdatedAt, now), ct)
            .ConfigureAwait(false);

        _logger.LogWarning(
            "Trendyol GO Meal webhook processing attempt failed. EventId={EventId}, EventType={EventType}, ExternalOrderId={ExternalOrderId}, Attempt={Attempt}, Exhausted={Exhausted}, ErrorType={ErrorType}, Error={Error}",
            stored.Id,
            stored.EventType,
            stored.ExternalOrderId,
            attempt,
            exhausted,
            ex.GetType().Name,
            message);
    }

    /// <summary>The payload's <c>status</c> and its <c>cancelInfo.reasonCode</c>; either is null when absent or not of its documented shape.</summary>
    private static (string? Status, int? ReasonCode) ReadCancellation(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            var status = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("status", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
            var reasonCode = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("cancelInfo", out var cancelInfo)
                ? TrendyolGoCancelInfo.ReasonCode(cancelInfo)
                : null;
            return (status, reasonCode);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    private sealed record Decision(ProviderWebhookEventStatus Status, string Outcome, Guid? OrderId);

    /// <summary>The reconciliation succeeded but did not return the event's package (yet): retried with backoff.</summary>
    private sealed class PackageNotVisibleException() : Exception("The reconciliation did not return the package.");
}
