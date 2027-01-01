using System.Text.Json;
using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Orders.Services;
using Wasla.Application.Abstractions.Platform;
using Wasla.Integrations.Platform;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Application.Abstractions.Security;
using Wasla.Application.Abstractions.Signup;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;
using Wasla.Infrastructure.Platform.Yemeksepeti;
using Wasla.Integrations.Platform.Mock;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Services;
using Wasla.Application.Orders;
using Polly;
using Polly.Retry;
using Polly.Timeout;
using Wasla.Application.Abstractions.Tenant;

namespace Wasla.Infrastructure.Sync;

public sealed class OrderSyncService : IOrderSyncService
{
    /// <summary>
    /// Backfill windows per connection in one <see cref="BackfillTenantAsync"/> turn. One window per turn lets the
    /// cycle interleave tenants round-robin (<see cref="OrderSyncCycleRunner"/>).
    /// </summary>
    internal const int BackfillWindowsPerTurn = 1;

    private readonly ITenantDbContextFactory _tenantDbFactory;
    private readonly IEnumerable<IFoodPlatformClient> _platformClients;
    private readonly ISecretManager _secretManager;
    private readonly OrderIngestion _ingestion;
    private readonly IOrderAutoApproveService _autoApprove;
    private readonly ITenantChangeNotifier _notifier;
    private readonly ILogger<OrderSyncService> _logger;
    private readonly ITenantBusinessSubtypeReader? _businessSubtypeReader;
    private readonly TimeProvider _time;
    private readonly ITenantProductReader? _products;

    /// <summary>Wasla's Yemeksepeti plugin credentials (WAS-328); a Yemeksepeti connection stores none.</summary>
    private readonly YemeksepetiPluginCredentialSource? _yemeksepetiPlugin;

    private static readonly ResiliencePipeline<IReadOnlyCollection<ExternalOrderDto>> _fetchPipeline =
        new ResiliencePipelineBuilder<IReadOnlyCollection<ExternalOrderDto>>()
            .AddRetry(FetchRetry())
            .AddTimeout(TimeSpan.FromSeconds(15))
            .Build();

    /// <summary>
    /// For clients that fetch by window (<see cref="IFoodPlatformClient.MaxFetchWindow"/>, Trendyol GO). They may wait
    /// for the process-wide request limiter, so a whole-fetch timeout would count queueing as a provider timeout. Each
    /// HTTP request keeps its own HttpClient timeout, and the page cap bounds the requests per window.
    /// </summary>
    private static readonly ResiliencePipeline<IReadOnlyCollection<ExternalOrderDto>> _windowedFetchPipeline =
        new ResiliencePipelineBuilder<IReadOnlyCollection<ExternalOrderDto>>()
            .AddRetry(FetchRetry())
            .Build();

    /// <summary>
    /// Retries transient fetch failures. A 429 is not retried here: the client already retried that page after the
    /// provider's delay, and repeating the whole window would multiply requests against an exhausted quota.
    /// </summary>
    private static RetryStrategyOptions<IReadOnlyCollection<ExternalOrderDto>> FetchRetry() => new()
    {
        MaxRetryAttempts = 3,
        Delay = TimeSpan.FromSeconds(2),
        BackoffType = DelayBackoffType.Exponential,
        UseJitter = true,
        ShouldHandle = new PredicateBuilder<IReadOnlyCollection<ExternalOrderDto>>()
            .Handle<HttpRequestException>(ex => ex.StatusCode != HttpStatusCode.TooManyRequests)
            .Handle<TimeoutException>()
            .Handle<TimeoutRejectedException>()
    };

    public OrderSyncService(
        ITenantDbContextFactory tenantDbFactory,
        IEnumerable<IFoodPlatformClient> platformClients,
        ISecretManager secretManager,
        IOrderStatusMapper statusMapper,
        IOrderAutoApproveService autoApprove,
        IOrderReceiptCreationService receiptCreation,
        ITenantChangeNotifier notifier,
        ILogger<OrderSyncService> logger,
        ITenantBusinessSubtypeReader? businessSubtypeReader = null,
        TimeProvider? time = null,
        ITenantProductReader? products = null,
        YemeksepetiPluginCredentialSource? yemeksepetiPlugin = null,
        IOrderPackageFollowUp? packages = null)
    {
        _packages = packages;
        _tenantDbFactory = tenantDbFactory;
        _platformClients = platformClients;
        _secretManager = secretManager;
        _time = time ?? TimeProvider.System;
        _ingestion = new OrderIngestion(statusMapper, autoApprove, receiptCreation, notifier, logger, _time);
        _autoApprove = autoApprove;
        _notifier = notifier;
        _logger = logger;
        _businessSubtypeReader = businessSubtypeReader;
        _products = products;
        _yemeksepetiPlugin = yemeksepetiPlugin;
    }

    /// <summary>
    /// Whether Orders may still start work for the tenant (WAS-235): it is assigned to Orders now. Checked before a
    /// tenant pass and before each connection pass, so an assignment change takes effect at the next boundary; work
    /// already started is not stopped (WAS-240). Without a reader (tests that build the service directly) every tenant
    /// is served, as before.
    /// </summary>
    internal async Task<bool> ServesTenantAsync(Guid tenantId, CancellationToken ct) =>
        _products is null || await _products.IsOrdersTenantAsync(tenantId, ct).ConfigureAwait(false);

    private readonly IOrderPackageFollowUp? _packages;

    /// <summary>
    /// WAS-375: tells the platform about an order's new package (<c>Order.PackageStepDue</c>). Sent before, it is read first:
    /// a package that is no longer new settles the step, and one that could not be read is left for the next pass.
    /// Succeeds when nothing is owed any more.
    /// </summary>
    internal async Task<OrderActionResult> RepeatOwedPackageStepAsync(Guid tenantId, Guid orderId, bool askedByAPerson, CancellationToken ct)
    {
        if (_packages is null)
            return new OrderActionResult(false, OrderItemRemovals.NotToldKey);

        Guid? connectionId;
        DateTime? modifiedAt;
        await using (var db = await _tenantDbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false))
        {
            var order = await db.Orders.AsNoTracking()
                .Where(o => o.Id == orderId)
                .Select(o => new { o.Platform, o.PackageStepDue, o.PackageStepTriedAt, o.PlatformModifiedAt })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (order?.PackageStepDue is null)
                return new OrderActionResult(true, OrderItemRemovals.ToldKey);

            modifiedAt = order.PlatformModifiedAt;
            connectionId = order.PackageStepTriedAt is null
                ? null
                : await db.PlatformConnections.Where(c => c.IsActive && c.Platform == order.Platform).Select(c => (Guid?)c.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        }

        if (connectionId is { } id)
        {
            try
            {
                await ReconcileConnectionAsync(tenantId, id, modifiedAt ?? _time.GetUtcNow().UtcDateTime, ct, retry: false).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "An order's new package could not be read, so the platform is not told again yet. TenantId={TenantId}, OrderId={OrderId}", tenantId, orderId);
                return new OrderActionResult(false, OrderItemRemovals.NotToldKey);
            }
        }

        return await _packages.SendOwedStepAsync(tenantId, orderId, askedByAPerson, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// WAS-375, after a pass has stored what the platform shows: sends the steps that new packages still owe, and ends the
    /// requests without a known result whose order a complete poll has read since and found unchanged. The Worker never
    /// sends such a request itself, except the one repetition on a platform that reports the result in a notice and sent
    /// none. A failure is logged and left for the next pass.
    /// </summary>
    private async Task FollowUpPackagesAsync(Guid tenantId, TenantDbContext db, CancellationToken ct)
    {
        if (_packages is null)
            return;

        try
        {
            var dueBefore = _time.GetUtcNow().UtcDateTime - OrderItemRemovals.PackageStepPause;
            var owed = await db.Orders.AsNoTracking()
                .Where(o => (o.InternalStatus == OrderStatus.Preparing || o.InternalStatus == OrderStatus.ReadyForPickup)
                    && o.PackageStepDue != null
                    && o.PackageStepTries < OrderItemRemovals.MaxPackageStepTries
                    && (o.PackageStepTriedAt == null || o.PackageStepTriedAt <= dueBefore))
                .OrderBy(o => o.ReceivedAt)
                .Select(o => o.Id)
                .Take(OrderIngestion.RecoveryBatchSize)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var orderId in owed)
                await RepeatOwedPackageStepAsync(tenantId, orderId, askedByAPerson: false, ct).ConfigureAwait(false);

            // The checkpoint is the time up to which every changed package has been read. How old the request must be is
            // checked again where it is settled.
            var open = await db.Orders.AsNoTracking()
                .Where(o => (o.InternalStatus == OrderStatus.New || o.InternalStatus == OrderStatus.Preparing || o.InternalStatus == OrderStatus.ReadyForPickup)
                    && o.Platform != FoodPlatform.Yemeksepeti
                    && o.PackageClosedAt == null
                    && (o.ItemRemovalState == OrderItemRemovalState.Calling || o.ItemRemovalState == OrderItemRemovalState.Checking
                        || o.ItemRemovalState == OrderItemRemovalState.Unconfirmed || o.ItemRemovalState == OrderItemRemovalState.Accepted))
                .Select(o => new
                {
                    o.Id,
                    o.ItemRemovalSentAt,
                    ReadUpTo = db.PlatformConnections.Where(c => c.IsActive && c.Platform == o.Platform).Select(c => c.LastSuccessfulSync).FirstOrDefault()
                })
                .Take(OrderIngestion.RecoveryBatchSize)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var order in open)
            {
                if (order.ReadUpTo is { } readUpTo && order.ItemRemovalSentAt + OrderItemRemovals.BelievedAfter <= readUpTo)
                    await _packages.SettleUnchangedRemovalAsync(tenantId, order.Id, readUpTo, ct).ConfigureAwait(false);
            }

            // Yemeksepeti's orders cannot be read: its notice brings the result, or none comes.
            var nowUtc = _time.GetUtcNow().UtcDateTime;
            var sentBefore = nowUtc - OrderItemRemovals.NoticeWaitsFor;
            var unanswered = await db.Orders.AsNoTracking()
                .Where(o => o.Platform == FoodPlatform.Yemeksepeti
                    && (o.InternalStatus == OrderStatus.Preparing || o.InternalStatus == OrderStatus.ReadyForPickup)
                    && (o.ItemRemovalState == OrderItemRemovalState.Calling || o.ItemRemovalState == OrderItemRemovalState.Checking)
                    && o.ItemRemovalSentAt <= sentBefore)
                .OrderBy(o => o.ItemRemovalSentAt)
                .Select(o => o.Id)
                .Take(OrderIngestion.RecoveryBatchSize)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var orderId in unanswered)
                await _packages.FollowUpMissingNoticeAsync(tenantId, orderId, nowUtc, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Following up replaced packages failed; the next pass tries again. TenantId={TenantId}", tenantId);
        }
    }

    private OrderSyncTenantResult NotServed(Guid tenantId, string pass)
    {
        _logger.LogInformation(
            "Order {Pass} skipped: the tenant is not assigned to Wasla Orders. TenantId={TenantId}",
            pass,
            tenantId);
        return new OrderSyncTenantResult(tenantId, 0, 0, 0, 0, 0, 0, 0) { WasNotOrdersTenant = true };
    }

    /// <summary>Checks the assignment before a connection pass; logs and returns false when the tenant has left Orders.</summary>
    private async Task<bool> ServesConnectionAsync(Guid tenantId, PlatformConnection connection, string pass, CancellationToken ct)
    {
        if (await ServesTenantAsync(tenantId, ct).ConfigureAwait(false))
            return true;

        _logger.LogInformation(
            "Order {Pass} stopped before connection {ConnectionId}: the tenant is no longer assigned to Wasla Orders. TenantId={TenantId}",
            pass,
            connection.Id,
            tenantId);
        return false;
    }

    public async Task SyncTenantAsync(Guid tenantId, CancellationToken ct)
    {
        await SyncTenantWithResultAsync(tenantId, ct).ConfigureAwait(false);
    }

    public async Task<OrderSyncTenantResult> SyncTenantWithResultAsync(Guid tenantId, CancellationToken ct)
    {
        var swTenant = Stopwatch.StartNew();
        if (!await ServesTenantAsync(tenantId, ct).ConfigureAwait(false))
            return NotServed(tenantId, "sync");

        // No tenant setting stops order intake (WAS-343): every Orders tenant's active connections are synchronized.
        await using var db = await _tenantDbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        // WAS-319: before anything that depends on a connection, because an order that left is ended without one.
        await UnreportedDeliveryCloser.CloseDueAsync(tenantId, db, _time.GetUtcNow().UtcDateTime, _notifier, _logger, ct).ConfigureAwait(false);
        // WAS-417: the own channel has no connection at all.
        await UnansweredOrderCanceller.CancelDueAsync(tenantId, db, _time.GetUtcNow().UtcDateTime, _notifier, _logger, ct).ConfigureAwait(false);

        // Same clock as LastSyncAttempt and the fetch windows, so "behind" (checkpoint older than the last attempt) is exact.
        var now = _time.GetUtcNow().UtcDateTime;
        // Load all connections so we can log *why* a connection was skipped.
        var allConnections = await db.PlatformConnections.ToListAsync(ct).ConfigureAwait(false);
        var activeConnections = allConnections.Where(c => c.IsActive).ToList();

        var dueConnections = activeConnections
            .Where(c =>
                (c.CircuitOpenUntil == null || c.CircuitOpenUntil <= now) &&
                (c.LastSyncAttempt == null || c.LastSyncAttempt.Value.AddSeconds(c.SyncIntervalSeconds) <= now))
            .ToList();

        if (activeConnections.Count == 0)
        {
            _logger.LogInformation(
                "No active platform connections for tenant {TenantId}",
                tenantId);
            await _ingestion.RecoverPendingAutomationAsync(tenantId, db, ct, ownChannelOnly: true).ConfigureAwait(false);
            return new OrderSyncTenantResult(tenantId, 0, 0, 0, 0, 0, 0, 0);
        }

        if (dueConnections.Count == 0)
        {
            _logger.LogDebug(
                "No due platform connections for tenant {TenantId}. ActiveConnections={ActiveConnectionCount}",
                tenantId,
                activeConnections.Count);
            await _ingestion.RecoverPendingAutomationAsync(tenantId, db, ct, ownChannelOnly: true).ConfigureAwait(false);
            return new OrderSyncTenantResult(tenantId, activeConnections.Count, 0, 0, 0, 0, 0, 0);
        }

        foreach (var c in activeConnections)
        {
            if (c.CircuitOpenUntil != null && c.CircuitOpenUntil > now)
            {
                _logger.LogInformation(
                    "Skipping platform connection {ConnectionId} because circuit is open until {CircuitOpenUntilUtc}. TenantId={TenantId}, Platform={Platform}, StoreId={StoreId}",
                    c.Id,
                    c.CircuitOpenUntil,
                    tenantId,
                    c.Platform,
                    c.StoreId);
            }
            else if (c.LastSyncAttempt != null && c.LastSyncAttempt.Value.AddSeconds(c.SyncIntervalSeconds) > now)
            {
                _logger.LogDebug(
                    "Skipping platform connection {ConnectionId} because sync interval has not elapsed. TenantId={TenantId}, Platform={Platform}, StoreId={StoreId}, LastAttemptUtc={LastAttemptUtc}, IntervalSeconds={IntervalSeconds}",
                    c.Id,
                    tenantId,
                    c.Platform,
                    c.StoreId,
                    c.LastSyncAttempt,
                    c.SyncIntervalSeconds);
            }
        }

        var connectionResults = new List<OrderSyncConnectionResult>(dueConnections.Count);
        var stopped = false;

        var mockGenerationScope = await BeginMockGenerationScopeAsync(tenantId, db, ct).ConfigureAwait(false);
        try
        {
            foreach (var connection in dueConnections)
            {
                if (!await ServesConnectionAsync(tenantId, connection, "sync", ct).ConfigureAwait(false))
                {
                    stopped = true;
                    break;
                }

                var result = await SyncConnectionAsync(tenantId, db, connection, OrderSyncPass.Current, ct).ConfigureAwait(false);
                connectionResults.Add(result);
            }
        }
        finally
        {
            mockGenerationScope?.Dispose();
        }

        // WAS-178: after the provider statuses of this pass are stored, run what a stopped process left on its orders.
        if (!stopped)
        {
            await _ingestion.RecoverPendingAutomationAsync(tenantId, db, ct).ConfigureAwait(false);
            await FollowUpPackagesAsync(tenantId, db, ct).ConfigureAwait(false);
        }

        swTenant.Stop();
        return Summarize(tenantId, connectionResults, swTenant.ElapsedMilliseconds, "sync") with { WasNotOrdersTenant = stopped };
    }

    /// <summary>The recovery of one tenant's pending new-order automation on its own context (WAS-178); for tests.</summary>
    internal async Task RecoverPendingAutomationAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await _tenantDbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        await _ingestion.RecoverPendingAutomationAsync(tenantId, db, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// One backfill turn: for every active connection whose last attempt succeeded and whose order history is still
    /// behind (see <see cref="IsHistoryBehind"/>), fetches the oldest missing window and moves the checkpoint to its end.
    /// The last turn reaches now, so the checkpoint ends at or after the hot window the current pass fetched, in the
    /// same cycle. Connections that are current, have an open circuit, or whose last attempt failed are left alone.
    /// </summary>
    public async Task<OrderSyncTenantResult> BackfillTenantAsync(Guid tenantId, CancellationToken ct)
    {
        var swTenant = Stopwatch.StartNew();
        if (!await ServesTenantAsync(tenantId, ct).ConfigureAwait(false))
            return NotServed(tenantId, "backfill");

        await using var db = await _tenantDbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        var now = _time.GetUtcNow().UtcDateTime;
        var connections = await db.PlatformConnections
            .Where(c => c.IsActive && c.ConsecutiveFailures == 0)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var behind = connections
            .Where(c => c.CircuitOpenUntil == null || c.CircuitOpenUntil <= now)
            .Where(c => IsHistoryBehind(c, ClientFor(c)))
            .ToList();

        var connectionResults = new List<OrderSyncConnectionResult>(behind.Count);
        var stopped = false;
        foreach (var connection in behind)
        {
            if (!await ServesConnectionAsync(tenantId, connection, "backfill", ct).ConfigureAwait(false))
            {
                stopped = true;
                break;
            }

            var result = await SyncConnectionAsync(tenantId, db, connection, OrderSyncPass.Backfill, ct).ConfigureAwait(false);
            connectionResults.Add(result);
        }

        swTenant.Stop();
        return Summarize(tenantId, connectionResults, swTenant.ElapsedMilliseconds, "backfill") with { WasNotOrdersTenant = stopped };
    }

    /// <summary>
    /// A targeted reconciliation of one connection, outside the polling cycle: fetches the window from
    /// <paramref name="sinceUtc"/> (less the checkpoint overlap, at most one fetch window back) to now with the connection's
    /// own credentials, and ingests every order through the shared path. It never moves the checkpoint, the last attempt
    /// or the failure counters, so the polling pass and its outage recovery are unaffected; a failure is thrown to the
    /// caller. Used to read what a Trendyol GO webhook event announced (WAS-175).
    /// </summary>
    /// <param name="retry">False for a caller that somebody waits for: one attempt instead of several with pauses.</param>
    internal async Task<OrderReconcileResult> ReconcileConnectionAsync(Guid tenantId, Guid connectionId, DateTime sinceUtc, CancellationToken ct, bool retry = true)
    {
        await using var db = await _tenantDbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var connection = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == connectionId, ct)
            .ConfigureAwait(false);
        if (connection is not { IsActive: true })
            throw new InvalidOperationException("The platform connection is missing or inactive.");

        var nowUtc = _time.GetUtcNow().UtcDateTime;
        if (connection.CircuitOpenUntil is { } openUntil && openUntil > nowUtc)
            throw new InvalidOperationException("The platform connection's circuit is open.");

        var client = ClientFor(connection) ?? throw new InvalidOperationException($"No IFoodPlatformClient registered for platform '{connection.Platform}'.");
        if (client.MaxFetchWindow is not { } maxWindow)
            throw new InvalidOperationException("Targeted reconciliation needs a client that fetches by window.");

        var start = OrderFetchWindowPlanner.AsUtc(sinceUtc) - OrderFetchWindowPlanner.CheckpointOverlap;
        if (start < nowUtc - maxWindow)
            start = nowUtc - maxWindow;
        if (start > nowUtc - OrderFetchWindowPlanner.CheckpointOverlap)
            start = nowUtc - OrderFetchWindowPlanner.CheckpointOverlap;
        var window = new OrderFetchWindow(start, nowUtc);

        var providerConnection = connection.ToProviderContext(_secretManager, _yemeksepetiPlugin);
        var orders = await (retry ? _windowedFetchPipeline : ResiliencePipeline<IReadOnlyCollection<ExternalOrderDto>>.Empty).ExecuteAsync(
                async token => await client.FetchOrdersAsync(providerConnection, window, token).ConfigureAwait(false),
                ct)
            .ConfigureAwait(false);

        // The window ends now and, for an event processed promptly, is short: its changes are dated like normal polling's.
        var milestonesObservedLive = window.EndUtc - window.StartUtc <= MilestoneObservationLimit;
        int inserted = 0, updated = 0, unchanged = 0, skipped = 0;
        await IngestFetchedOrdersAsync(tenantId, db, connection, orders, nowUtc, milestonesObservedLive, r =>
        {
            if (r.Inserted) inserted++;
            if (r.Updated) updated++;
            if (r.Unchanged) unchanged++;
            if (r.Skipped) skipped++;
        }, ct).ConfigureAwait(false);

        _logger.LogInformation(
            "Targeted reconciliation completed. TenantId={TenantId}, ConnectionId={ConnectionId}, Platform={Platform}, WindowStartUtc={WindowStartUtc:O}, WindowEndUtc={WindowEndUtc:O}, Fetched={FetchedCount}, Inserted={InsertedCount}, Updated={UpdatedCount}, Unchanged={UnchangedCount}, Skipped={SkippedCount}",
            tenantId,
            connection.Id,
            connection.Platform,
            window.StartUtc,
            window.EndUtc,
            orders.Count,
            inserted,
            updated,
            unchanged,
            skipped);

        var statuses = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var order in orders)
            statuses[order.ExternalOrderId] = order.ExternalStatus;
        return new OrderReconcileResult(orders.Count, inserted, updated, unchanged, skipped, statuses);
    }

    /// <summary>
    /// Stores one fetch's orders, oldest first. An order whose values the database refuses
    /// (<see cref="OrderIngestion.RefusedValueReason"/>) is left out and the others are still stored; after the last one the
    /// fetch fails, so its window is fetched again. Without this, one such order would keep every newer order out for as
    /// long as its window is fetched. Every other failure ends the fetch at once.
    /// </summary>
    /// <param name="stored">Called for each order that was handled, before the next one is saved.</param>
    /// <exception cref="DbUpdateException">
    /// At least one order was refused. The message has the first reason and the number of refused orders. The database's
    /// own exception is not passed on, because its text can hold a customer's data (SQL error 2628 quotes the value).
    /// </exception>
    private async Task IngestFetchedOrdersAsync(
        Guid tenantId,
        TenantDbContext db,
        PlatformConnection connection,
        IReadOnlyCollection<ExternalOrderDto> orders,
        DateTime nowUtc,
        bool milestonesObservedLive,
        Action<OrderUpsertResult> stored,
        CancellationToken ct)
    {
        var refused = 0;
        string? firstReason = null;
        foreach (var external in OrderIngestion.OldestFirst(orders, nowUtc))
        {
            OrderUpsertResult result;
            try
            {
                result = await _ingestion.IngestPackageAsync(tenantId, db, connection, external, milestonesObservedLive, ct).ConfigureAwait(false);
            }
            catch (DbUpdateException ex) when (OrderIngestion.RefusedValueReason(ex) is { } reason)
            {
                // Its transaction is rolled back, but its changes are still tracked: the next order's save would write them.
                DiscardUnsavedChanges(db);
                refused++;
                firstReason ??= reason;
                _logger.LogError(
                    "Order could not be saved; the other orders of the fetch are still stored. TenantId={TenantId}, ConnectionId={ConnectionId}, Platform={Platform}, ExternalOrderId={ExternalOrderId}, Reason={Reason}",
                    tenantId,
                    connection.Id,
                    connection.Platform,
                    external.ExternalOrderId,
                    reason);
                continue;
            }

            stored(result);
        }

        if (refused > 0)
            throw new DbUpdateException($"{refused} of {orders.Count} fetched orders could not be saved. First: {firstReason}.");
    }

    /// <summary>
    /// Applies a status-only observation for one connection of the tenant (see
    /// <see cref="OrderIngestion.ApplyStatusObservationAsync"/>): never creates an order or changes its contents. An
    /// inactive connection is accepted (WAS-343): it brings no new orders, but a provider's cancellation or pickup of an
    /// order Wasla already has from it is still applied.
    /// </summary>
    internal async Task<OrderUpsertResult> ApplyStatusObservationAsync(
        Guid tenantId,
        Guid connectionId,
        OrderStatusObservation observation,
        bool milestonesObservedLive,
        CancellationToken ct)
    {
        await using var db = await _tenantDbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var connection = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == connectionId, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("The platform connection is missing.");

        return await _ingestion.ApplyStatusObservationAsync(tenantId, db, connection, observation, milestonesObservedLive, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Applies a platform's notice about its courier at the restaurant to an order Wasla has
    /// (<see cref="OrderIngestion.ApplyCourierNoticeAsync"/>, WAS-376).
    /// </summary>
    internal async Task<bool> ApplyCourierNoticeAsync(Guid tenantId, Guid orderId, CourierNotice notice, DateTime? occurredAtUtc, CancellationToken ct)
    {
        await using var db = await _tenantDbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return await _ingestion.ApplyCourierNoticeAsync(tenantId, db, orderId, notice, occurredAtUtc, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies Yemeksepeti's notice that products were taken out of an order Wasla has, with the updated order it carries
    /// (<see cref="OrderIngestion.ApplyItemChangeAsync"/>, WAS-375).
    /// </summary>
    internal async Task<bool> ApplyItemChangeAsync(Guid tenantId, Guid orderId, string? updatedOrderJson, CancellationToken ct)
    {
        await using var db = await _tenantDbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return await _ingestion.ApplyItemChangeAsync(tenantId, db, orderId, updatedOrderJson, ct).ConfigureAwait(false);
    }

    /// <summary>The notice that they were not (<see cref="OrderIngestion.RefuseItemChangeAsync"/>).</summary>
    internal async Task<bool> RefuseItemChangeAsync(Guid tenantId, Guid orderId, CancellationToken ct)
    {
        await using var db = await _tenantDbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return await _ingestion.RefuseItemChangeAsync(tenantId, db, orderId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Stores one order a provider pushed to Wasla (Yemeksepeti Direct flow, WAS-306) through the same ingestion as
    /// polling: the Platform + ExternalOrderId idempotency, the connection check, automation and receipts. A repeated
    /// delivery of the same order updates or leaves the existing order; it never creates a second one. A new order's
    /// automatic approval is stored as owed but not run, because the provider waits for this request's answer: the
    /// caller runs it with <see cref="RunPushedOrderAutomationAsync"/> after answering (WAS-339).
    /// </summary>
    internal async Task<OrderUpsertResult> IngestPushedOrderAsync(
        Guid tenantId,
        Guid connectionId,
        ExternalOrderDto external,
        CancellationToken ct)
    {
        await using var db = await _tenantDbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var connection = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == connectionId, ct)
            .ConfigureAwait(false);
        if (connection is not { IsActive: true })
            throw new InvalidOperationException("The platform connection is missing or inactive.");

        // Pushed the moment the order exists: its times are observed live, as a prompt poll would see them.
        return await _ingestion.IngestPackageAsync(tenantId, db, connection, external, milestonesObservedLive: true, ct, deferNewOrderAutomation: true)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The new-order automation a pushed order owes, run after the provider has its answer (WAS-339): the automatic
    /// approval through the same service and rules as a polled order's, then the first receipt it owes. It does nothing
    /// for an order that owes no approval, one already approved, or one whose approval another process holds (the
    /// order action claim). If it does not run, the order keeps its approval Due and the Worker's recovery runs it
    /// (WAS-178).
    /// </summary>
    internal Task RunPushedOrderAutomationAsync(Guid tenantId, Guid orderId, CancellationToken ct) =>
        _autoApprove.ProcessNewlyInsertedOrderAsync(tenantId, orderId, OrderStatus.New, ct);

    /// <summary>The id of the tenant's order for a provider order id, or null when Wasla has not stored it.</summary>
    internal async Task<Guid?> FindOrderIdAsync(Guid tenantId, FoodPlatform platform, string externalOrderId, CancellationToken ct)
    {
        await using var db = await _tenantDbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var key = OrderIngestion.IdempotencyKey(platform, externalOrderId);
        return await db.Orders.AsNoTracking()
            .Where(o => o.IdempotencyKey == key)
            .Select(o => (Guid?)o.Id)
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false)
            // WAS-375: the package the order had before the platform replaced it.
            ?? await db.OrderPreviousPackages.AsNoTracking()
                .Where(p => p.Platform == platform && p.ExternalOrderId == externalOrderId)
                .Select(p => (Guid?)p.OrderId)
                .SingleOrDefaultAsync(ct)
                .ConfigureAwait(false);
    }

    private IFoodPlatformClient? ClientFor(PlatformConnection connection) =>
        _platformClients.FirstOrDefault(c => c.Platform.ToFoodPlatform() == connection.Platform);

    /// <summary>
    /// A windowed connection's history is behind while its checkpoint is older than its last current-pass attempt.
    /// A current pass that covers everything since the checkpoint moves it to that attempt's instant (the window ends
    /// at the same <c>now</c> stored as <c>LastSyncAttempt</c>); only a hot window fetched ahead of a gap leaves it
    /// older. Backfill keeps going until it has caught up, so it never stops just short of the hot window.
    /// </summary>
    private static bool IsHistoryBehind(PlatformConnection connection, IFoodPlatformClient? client) =>
        client?.MaxFetchWindow is not null
        && connection.LastSuccessfulSync is { } checkpoint
        && connection.LastSyncAttempt is { } attempt
        && OrderFetchWindowPlanner.AsUtc(checkpoint) < OrderFetchWindowPlanner.AsUtc(attempt);

    private OrderSyncTenantResult Summarize(
        Guid tenantId,
        IReadOnlyList<OrderSyncConnectionResult> connectionResults,
        long elapsedMs,
        string pass)
    {
        var result = new OrderSyncTenantResult(
            tenantId,
            connectionResults.Count,
            connectionResults.Sum(r => r.FetchedCount),
            connectionResults.Sum(r => r.InsertedCount),
            connectionResults.Sum(r => r.UpdatedCount),
            connectionResults.Sum(r => r.SkippedCount),
            connectionResults.Sum(r => r.UnchangedCount),
            connectionResults.Count(r => r.IsFailed))
        {
            Connections = connectionResults
                .Select(r => new OrderSyncConnectionSummary(
                    r.Platform.ToString(),
                    r.StoreId,
                    r.FetchedCount,
                    r.InsertedCount,
                    r.UpdatedCount,
                    r.SkippedCount,
                    r.UnchangedCount,
                    r.IsFailed,
                    r.ElapsedMs))
                .ToList(),
            BackfillPending = connectionResults.Any(r => r.BackfillPending)
        };

        _logger.LogDebug(
            "Completed {Pass} for tenant {TenantId}. Connections={ConnectionCount}, Fetched={FetchedCount}, Inserted={InsertedCount}, Updated={UpdatedCount}, Skipped={SkippedCount}, Unchanged={UnchangedCount}, FailedConnections={FailedConnections}, BackfillPending={BackfillPending}, ElapsedMs={ElapsedMs}",
            pass,
            tenantId,
            result.ConnectionCount,
            result.FetchedCount,
            result.InsertedCount,
            result.UpdatedCount,
            result.SkippedCount,
            result.UnchangedCount,
            result.FailedConnections,
            result.BackfillPending,
            elapsedMs);

        return result;
    }

    private static readonly Guid TenantOperationalSettingsSingletonId =
        Guid.Parse("00000000-0000-0000-0000-000000000001");

    private async Task<IDisposable?> BeginMockGenerationScopeAsync(
        Guid tenantId,
        TenantDbContext db,
        CancellationToken ct)
    {
        if (_businessSubtypeReader is null)
            return null;

        var codes = await _businessSubtypeReader.GetSubtypeCodesAsync(tenantId, ct).ConfigureAwait(false);
        if (codes is null)
            return null;

        var culture = await ReadReceiptLanguageAsync(db, ct).ConfigureAwait(false);
        return MockOrderGenerationContext.Begin(MockScenarioNames.ForSubtypeCodes(codes), culture);
    }

    private static async Task<string> ReadReceiptLanguageAsync(TenantDbContext db, CancellationToken ct)
    {
        var json = await db.TenantOperationalSettings.AsNoTracking()
            .Where(x => x.Id == TenantOperationalSettingsSingletonId)
            .Select(x => x.ReceiptTemplateSettingsJson)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(json))
            return ReceiptLanguageCodes.Turkish;

        try
        {
            using var document = JsonDocument.Parse(json);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name.Equals("ReceiptLanguage", StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.String)
                {
                    return ReceiptLanguageCodes.Normalize(property.Value.GetString());
                }
            }
        }
        catch (JsonException)
        {
            return ReceiptLanguageCodes.Turkish;
        }

        return ReceiptLanguageCodes.Turkish;
    }

    private async Task<OrderSyncConnectionResult> SyncConnectionAsync(
        Guid tenantId,
        TenantDbContext db,
        PlatformConnection connection,
        OrderSyncPass pass,
        CancellationToken ct)
    {
        var swConn = Stopwatch.StartNew();
        // The current pass plans its window to end at exactly the instant it stores as LastSyncAttempt.
        var nowUtc = _time.GetUtcNow().UtcDateTime;
        if (pass == OrderSyncPass.Current)
        {
            // Saved before any provider call, so no unsaved tenant change is held while the request limiter waits.
            connection.LastSyncAttempt = nowUtc;
            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            catch (DbUpdateConcurrencyException)
            {
                // A connection has no concurrency token, so the update found no row: it was removed after this pass
                // loaded it. Nothing was fetched; the pass goes on with the tenant's other connections.
                return RemovedDuringSync(tenantId, db, connection, syncLog: null, swConn);
            }
        }

        var syncLog = new SyncLog
        {
            PlatformConnectionId = connection.Id,
            StartedAt = DateTime.UtcNow,
            Status = SyncStatus.Running
        };
        OrderFetchWindow? failedWindow = null;

        try
        {
            var client = _platformClients.FirstOrDefault(c => c.Platform.ToFoodPlatform() == connection.Platform);
            if (client is null)
            {
                throw new InvalidOperationException($"No IFoodPlatformClient registered for platform '{connection.Platform}'.");
            }

            _logger.LogDebug(
                "Starting platform sync. TenantId={TenantId}, ConnectionId={ConnectionId}, Platform={Platform}, StoreId={StoreId}, IsActive={IsActive}, SyncIntervalSeconds={SyncIntervalSeconds}, LastSuccessfulSyncAt={LastSuccessfulSyncAtUtc}, LastSyncAttemptAt={LastSyncAttemptAtUtc}, CircuitOpenUntil={CircuitOpenUntilUtc}",
                tenantId,
                connection.Id,
                connection.Platform,
                connection.StoreId,
                connection.IsActive,
                connection.SyncIntervalSeconds,
                connection.LastSuccessfulSync,
                connection.LastSyncAttempt,
                connection.CircuitOpenUntil);

            // Trendyol supplier id resolution (MVP):
            // If SupplierId is not explicitly set, StoreId is used as the supplier id.
            if (connection.Platform == FoodPlatform.TrendyolYemek)
            {
                if (string.IsNullOrWhiteSpace(connection.SupplierId) && !string.IsNullOrWhiteSpace(connection.StoreId))
                {
                    _logger.LogDebug(
                        "Resolved Trendyol supplier id from StoreId for connection {ConnectionId}. TenantId={TenantId}",
                        connection.Id,
                        tenantId);
                }

                if (string.IsNullOrWhiteSpace(connection.SupplierId) && string.IsNullOrWhiteSpace(connection.StoreId))
                {
                    _logger.LogWarning(
                        "Skipping TrendyolYemek connection {ConnectionId} because supplier id could not be resolved. StoreId is empty and no supplierId setting exists. TenantId={TenantId}",
                        connection.Id,
                        tenantId);

                    syncLog.Status = SyncStatus.Failed;
                    syncLog.FinishedAt = DateTime.UtcNow;
                    syncLog.ErrorMessage = "Supplier id could not be resolved (StoreId empty, SupplierId empty)";
                    db.SyncLogs.Add(syncLog);
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);

                    swConn.Stop();
                    return new OrderSyncConnectionResult(tenantId, connection.Id, connection.Platform, connection.StoreId, 0, 0, 0, 0, 0, IsFailed: true)
                        { ElapsedMs = swConn.ElapsedMilliseconds };
                }
            }

            // LastSuccessfulSync is the checkpoint: everything the provider reports as modified before it has been
            // fetched and persisted. It moves to a window's end only after every page of that window is fetched and
            // every order in it is upserted, and only for a window that starts at the checkpoint, so it never skips
            // data. A hot window fetched ahead of a history gap leaves it where it is.
            IReadOnlyList<OrderFetchWindow> windows;
            bool advancesCheckpoint;
            if (pass == OrderSyncPass.Current)
            {
                var current = OrderFetchWindowPlanner.PlanCurrent(connection.LastSuccessfulSync, nowUtc, client.MaxFetchWindow);
                windows = [current.Window];
                advancesCheckpoint = current.AdvancesCheckpoint;
                if (!advancesCheckpoint)
                {
                    _logger.LogInformation(
                        "Order history is behind; fetching the current window first. TenantId={TenantId}, ConnectionId={ConnectionId}, Platform={Platform}, CheckpointUtc={CheckpointUtc:O}, CurrentWindowStartUtc={CurrentWindowStartUtc:O}, CurrentWindowEndUtc={CurrentWindowEndUtc:O}",
                        tenantId,
                        connection.Id,
                        connection.Platform,
                        connection.LastSuccessfulSync,
                        current.Window.StartUtc,
                        current.Window.EndUtc);
                }
            }
            else
            {
                windows = OrderFetchWindowPlanner.PlanBackfill(
                    connection.LastSuccessfulSync!.Value,
                    nowUtc,
                    client.MaxFetchWindow!.Value,
                    BackfillWindowsPerTurn);
                advancesCheckpoint = true;
            }

            var fetchPipeline = client.MaxFetchWindow is null ? _fetchPipeline : _windowedFetchPipeline;
            // The connection as this pass loaded it: every window and retry of the pass uses these values and
            // credentials, and an edit saved meanwhile is used from the next pass on.
            var providerConnection = connection.ToProviderContext(_secretManager, _yemeksepetiPlugin);
            var connFetched = 0;
            var connInserted = 0;
            var connUpdated = 0;
            var connSkipped = 0;
            var connUnchanged = 0;
            var swUpsert = new Stopwatch();

            foreach (var window in windows)
            {
                ct.ThrowIfCancellationRequested();
                failedWindow = window;

                // The whole window is fetched (and throttled) before anything from it is applied to the tenant database.
                var swFetch = Stopwatch.StartNew();
                var externalOrders = await fetchPipeline.ExecuteAsync(
                        async token => await client.FetchOrdersAsync(providerConnection, window, token).ConfigureAwait(false),
                        ct)
                    .ConfigureAwait(false);
                swFetch.Stop();

                connFetched += externalOrders.Count;
                syncLog.OrdersFetched = connFetched;

                _logger.LogDebug(
                    "Provider returned {OrderCount} orders. Pass={Pass}, Platform={Platform}, StoreId={StoreId}, ConnectionId={ConnectionId}, TenantId={TenantId}, WindowStartUtc={WindowStartUtc:O}, WindowEndUtc={WindowEndUtc:O}, FetchElapsedMs={FetchElapsedMs}, SampleExternalOrderIds={SampleExternalOrderIds}",
                    externalOrders.Count,
                    pass,
                    connection.Platform,
                    connection.StoreId,
                    connection.Id,
                    tenantId,
                    window.StartUtc,
                    window.EndUtc,
                    swFetch.ElapsedMilliseconds,
                    externalOrders.Select(x => x.ExternalOrderId).Where(x => !string.IsNullOrWhiteSpace(x)).Take(10).ToArray());

                swUpsert.Start();
                // A status change found in this window happened inside it: everything the provider modified before the
                // window was already fetched by the windows that moved the checkpoint here. Only a current window that
                // starts at the checkpoint and is short enough dates such a change by when Wasla saw it; otherwise the
                // change may be hours old and its milestone time stays unknown (see MilestoneObservationLimit).
                var milestonesObservedLive = pass == OrderSyncPass.Current
                    && advancesCheckpoint
                    && window.EndUtc - window.StartUtc <= MilestoneObservationLimit;

                await IngestFetchedOrdersAsync(tenantId, db, connection, externalOrders, nowUtc, milestonesObservedLive, r =>
                {
                    if (r.Inserted) { syncLog.OrdersInserted++; connInserted++; }
                    if (r.Updated) { syncLog.OrdersUpdated++; connUpdated++; }
                    if (r.Skipped) { connSkipped++; }
                    if (r.Unchanged) { connUnchanged++; }
                }, ct).ConfigureAwait(false);
                swUpsert.Stop();

                if (advancesCheckpoint)
                {
                    // Saved at once: a completed window is never re-fetched because a later wait or failure lost it.
                    connection.LastSuccessfulSync = window.EndUtc;
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                }
            }

            failedWindow = null;
            connection.ConsecutiveFailures = 0;
            connection.CircuitOpenUntil = null;

            var backfillPending = IsHistoryBehind(connection, client);
            if (pass == OrderSyncPass.Backfill && !backfillPending)
            {
                _logger.LogInformation(
                    "Order history recovered. TenantId={TenantId}, ConnectionId={ConnectionId}, Platform={Platform}, CheckpointUtc={CheckpointUtc:O}",
                    tenantId,
                    connection.Id,
                    connection.Platform,
                    connection.LastSuccessfulSync);
            }

            syncLog.Status = SyncStatus.Success;
            syncLog.FinishedAt = DateTime.UtcNow;

            db.SyncLogs.Add(syncLog);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            swConn.Stop();
            _logger.LogDebug(
                "Completed platform sync. Pass={Pass}, TenantId={TenantId}, ConnectionId={ConnectionId}, Platform={Platform}, StoreId={StoreId}, Fetched={FetchedCount}, Inserted={InsertedCount}, Updated={UpdatedCount}, Skipped={SkippedCount}, Unchanged={UnchangedCount}, UpsertElapsedMs={UpsertElapsedMs}, ElapsedMs={ElapsedMs}",
                pass,
                tenantId,
                connection.Id,
                connection.Platform,
                connection.StoreId,
                connFetched,
                connInserted,
                connUpdated,
                connSkipped,
                connUnchanged,
                swUpsert.ElapsedMilliseconds,
                swConn.ElapsedMilliseconds);

            return new OrderSyncConnectionResult(
                tenantId,
                connection.Id,
                connection.Platform,
                connection.StoreId,
                connFetched,
                connInserted,
                connUpdated,
                connSkipped,
                connUnchanged,
                IsFailed: false)
            { ElapsedMs = swConn.ElapsedMilliseconds, BackfillPending = backfillPending };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A failed save leaves its changes tracked (an order graph still Added, an update's scalars and new items
            // after its transaction rolled back, an unsaved checkpoint). Drop them before anything else is saved, so
            // neither the failure report nor a later connection of this pass can write them.
            DiscardUnsavedChanges(db);

            syncLog.Status = SyncStatus.Failed;
            syncLog.FinishedAt = DateTime.UtcNow;
            syncLog.ErrorMessage = SanitizeErrorMessage(ex);

            if (!await RecordFailureAsync(tenantId, db, connection, syncLog, ex, ct).ConfigureAwait(false))
                return RemovedDuringSync(tenantId, db, connection, syncLog, swConn);

            swConn.Stop();
            _logger.LogError(
                ex,
                "Platform connection sync failed. Pass={Pass}, TenantId={TenantId}, ConnectionId={ConnectionId}, Platform={Platform}, StoreId={StoreId}, WindowStartUtc={WindowStartUtc:O}, WindowEndUtc={WindowEndUtc:O}, CheckpointUtc={CheckpointUtc:O}, ElapsedMs={ElapsedMs}",
                pass,
                tenantId,
                connection.Id,
                connection.Platform,
                connection.StoreId,
                failedWindow?.StartUtc,
                failedWindow?.EndUtc,
                connection.LastSuccessfulSync,
                swConn.ElapsedMilliseconds);

            return new OrderSyncConnectionResult(tenantId, connection.Id, connection.Platform, connection.StoreId, syncLog.OrdersFetched, syncLog.OrdersInserted, syncLog.OrdersUpdated, 0, 0, IsFailed: true)
                { ElapsedMs = swConn.ElapsedMilliseconds };
        }
    }

    /// <summary>
    /// Forgets what a failed attempt left in the change tracker. Every completed step of a sync is saved at once, so
    /// nothing pending belongs to a completed step: order, item and option entities are detached (parent and children
    /// together, so a detached item cannot be found again through a tracked order), and a connection goes back to its
    /// stored values.
    /// </summary>
    private static void DiscardUnsavedChanges(TenantDbContext db)
    {
        foreach (var entry in db.ChangeTracker.Entries().ToList())
        {
            if (entry.Entity is PlatformConnection)
            {
                entry.CurrentValues.SetValues(entry.OriginalValues);
                entry.State = EntityState.Unchanged;
            }
            else
            {
                entry.State = EntityState.Detached;
            }
        }
    }

    /// <summary>
    /// The operator removed the connection while this pass was syncing it (an update of its row found none). Orders the
    /// pass already stored stay; no failure is recorded for a connection that no longer exists, and the pass stops
    /// tracking it so no later save of the pass touches it.
    /// </summary>
    private OrderSyncConnectionResult RemovedDuringSync(
        Guid tenantId,
        TenantDbContext db,
        PlatformConnection connection,
        SyncLog? syncLog,
        Stopwatch swConn)
    {
        db.Entry(connection).State = EntityState.Detached;
        swConn.Stop();
        _logger.LogInformation(
            "Platform connection was removed during sync; nothing more is recorded for it. TenantId={TenantId}, ConnectionId={ConnectionId}, Platform={Platform}",
            tenantId,
            connection.Id,
            connection.Platform);

        return new OrderSyncConnectionResult(
            tenantId,
            connection.Id,
            connection.Platform,
            connection.StoreId,
            syncLog?.OrdersFetched ?? 0,
            syncLog?.OrdersInserted ?? 0,
            syncLog?.OrdersUpdated ?? 0,
            0,
            0,
            IsFailed: false)
        { ElapsedMs = swConn.ElapsedMilliseconds };
    }

    /// <summary>
    /// Saves the failure report through a new context of the same tenant, so it can write only the
    /// <see cref="SyncLog"/>, the <see cref="IntegrationError"/> and the connection's failure counters. False, with
    /// nothing written, when the connection was removed meanwhile.
    /// </summary>
    private async Task<bool> RecordFailureAsync(
        Guid tenantId,
        TenantDbContext db,
        PlatformConnection connection,
        SyncLog syncLog,
        Exception ex,
        CancellationToken ct)
    {
        await using var report = await _tenantDbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var stored = await report.PlatformConnections
            .SingleOrDefaultAsync(c => c.Id == connection.Id, ct)
            .ConfigureAwait(false);
        if (stored is null)
            return false;

        stored.ConsecutiveFailures++;
        if (stored.ConsecutiveFailures >= 5)
        {
            stored.CircuitOpenUntil = _time.GetUtcNow().UtcDateTime.AddMinutes(5);
        }

        report.SyncLogs.Add(syncLog);
        report.IntegrationErrors.Add(new IntegrationError
        {
            Platform = connection.Platform,
            PlatformConnectionId = connection.Id,
            ErrorType = ex.GetType().Name,
            ErrorMessage = syncLog.ErrorMessage ?? "Unknown error",
            IsResolved = false
        });

        await report.SaveChangesAsync(ct).ConfigureAwait(false);

        // The pass keeps tracking this connection: make its copy match what was stored, with nothing pending.
        var entry = db.Entry(connection);
        entry.CurrentValues.SetValues(stored);
        entry.OriginalValues.SetValues(stored);
        entry.State = EntityState.Unchanged;
        return true;
    }

    /// <summary>
    /// Longest current fetch window whose status changes are dated by when Wasla saw them (<c>AcceptedAt</c>,
    /// <c>DeliveredAt</c>, <c>CancelledAt</c>). Normal polling reads from five minutes before the checkpoint
    /// (<see cref="OrderFetchWindowPlanner.CheckpointOverlap"/>) to now, so its changes are minutes old at most. A longer
    /// window is recovery after a gap (or a first sync, which looks back an hour): a change in it can be anywhere in the
    /// window, and no provider field dates it (Trendyol GO <c>packageModificationDate</c> is the latest modification of
    /// any kind), so the milestone stays null rather than claiming the recovery time.
    /// </summary>
    internal static readonly TimeSpan MilestoneObservationLimit = TimeSpan.FromMinutes(15);

    private static readonly Regex CredentialFragment = new(
        @"(?i)\b(password|pwd|secret|token)\s*=\s*[^;,\s]+",
        RegexOptions.Compiled);

    internal static string SanitizeErrorMessage(Exception ex)
    {
        var msg = ex.Message ?? "Unknown error";
        msg = msg.Replace("\r", " ").Replace("\n", " ").Trim();

        var bodyIndex = msg.IndexOf("Body:", StringComparison.OrdinalIgnoreCase);
        if (bodyIndex >= 0)
            msg = msg[..bodyIndex].Trim().TrimEnd('.', ':', '-', ' ');

        msg = CredentialFragment.Replace(msg, "$1=[redacted]");
        if (string.IsNullOrWhiteSpace(msg))
            msg = ex.GetType().Name;

        return msg.Length <= 500 ? msg : msg[..500];
    }
}

/// <summary>Which part of a connection's work a sync call does.</summary>
internal enum OrderSyncPass
{
    /// <summary>The window ending now (all of the gap when it fits one window, otherwise the hot window).</summary>
    Current,

    /// <summary>The oldest missing window after a history gap.</summary>
    Backfill
}

/// <summary>What a targeted reconciliation fetched and did.</summary>
/// <param name="FetchedStatuses">The provider's status of every fetched order, by its external order id.</param>
internal sealed record OrderReconcileResult(
    int FetchedCount,
    int InsertedCount,
    int UpdatedCount,
    int UnchangedCount,
    int SkippedCount,
    IReadOnlyDictionary<string, string> FetchedStatuses);
