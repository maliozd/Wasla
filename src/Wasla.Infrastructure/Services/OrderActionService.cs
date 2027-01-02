using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Platform;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Yemeksepeti;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Application.Abstractions.Security;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Deliveries;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;
using Wasla.Infrastructure.Platform.Yemeksepeti;
using Wasla.Infrastructure.Realtime;
using Wasla.Application.Abstractions.Tenant;

namespace Wasla.Infrastructure.Services;

public sealed partial class OrderActionService : IOrderActionService, IDeliveryOrderSteps
{
    private readonly ITenantDbContextFactory _dbFactory;
    private readonly ILogger<OrderActionService> _logger;
    private readonly IEnumerable<IFoodPlatformClient> _clients;
    private readonly ISecretManager _secretManager;
    private readonly ITenantChangeNotifier _notifier;
    private readonly ITenantProductReader? _products;

    /// <summary>Wasla's Yemeksepeti plugin credentials (WAS-328); a Yemeksepeti connection stores none.</summary>
    private readonly YemeksepetiPluginCredentialSource? _yemeksepetiPlugin;

    /// <summary>Whether some units of a Yemeksepeti product may be taken out (WAS-375); never tried, so off by default.</summary>
    private readonly bool _reducesYemeksepetiQuantity;

    public OrderActionService(
        ITenantDbContextFactory dbFactory,
        IEnumerable<IFoodPlatformClient> clients,
        ISecretManager secretManager,
        ITenantChangeNotifier notifier,
        ILogger<OrderActionService> logger,
        ITenantProductReader? products = null,
        YemeksepetiPluginCredentialSource? yemeksepetiPlugin = null,
        IOptions<YemeksepetiOptions>? yemeksepeti = null)
    {
        _reducesYemeksepetiQuantity = OrderItemRemovalLines.ReducesQuantity(yemeksepeti);
        _dbFactory = dbFactory;
        _clients = clients;
        _secretManager = secretManager;
        _notifier = notifier;
        _logger = logger;
        _products = products;
        _yemeksepetiPlugin = yemeksepetiPlugin;
    }

    /// <summary>
    /// WAS-235: an order action for a tenant that is not assigned to Wasla Orders is refused before the tenant database
    /// is opened or a provider is called, with the generic action failure (the tenant is treated like an inactive one).
    /// Without a reader (tests that build the service directly) every tenant is served, as before.
    /// </summary>
    private async Task<bool> RefusesTenantAsync(Guid tenantId, Guid orderId, CancellationToken ct)
    {
        if (_products is null || await _products.IsOrdersTenantAsync(tenantId, ct))
            return false;

        _logger.LogInformation(
            "Order action refused: the tenant is not assigned to Wasla Orders. TenantId={TenantId} OrderId={OrderId}",
            tenantId,
            orderId);
        return true;
    }

    public async Task<bool> TryUpdateStatusAsync(
        Guid tenantId,
        Guid orderId,
        OrderStatus newStatus,
        CancellationToken ct)
    {
        if (await RefusesTenantAsync(tenantId, orderId, ct))
            return false;

        await using var db = await _dbFactory.CreateAsync(tenantId, ct);

        // Only allow actions while still New to avoid clobbering worker-driven updates. The write itself checks that,
        // so of simultaneous callers only one changes the order.
        var version = await CommitTransitionAsync(db, orderId, OrderStatus.New, newStatus, ct);
        _logger.LogInformation("Order action updated status: orderId={OrderId} newStatus={NewStatus} saved={Saved}", orderId, newStatus, version is not null);
        if (version is not { } changed)
            return false;
        await PublishChangedAsync(tenantId, orderId, changed);
        return true;
    }

    // Accepting an order starts its preparation (WAS-185): New moves straight to Preparing and sets AcceptedAt.
    public async Task<OrderActionResult> TryApproveAsync(Guid tenantId, Guid orderId, CancellationToken ct)
    {
        return await ExecuteAsync(tenantId, orderId, OrderStatus.Preparing, rejectReasonId: null, ct);
    }

    public async Task<OrderActionResult> TryRejectAsync(Guid tenantId, Guid orderId, int? reasonId, CancellationToken ct)
    {
        return await ExecuteAsync(tenantId, orderId, OrderStatus.Cancelled, reasonId, ct);
    }

    private async Task<OrderActionResult> ExecuteAsync(Guid tenantId, Guid orderId, OrderStatus target, int? rejectReasonId, CancellationToken ct)
    {
        if (target is not (OrderStatus.Preparing or OrderStatus.Cancelled))
            return new OrderActionResult(false, "Orders.ActionFailed");

        if (await RefusesTenantAsync(tenantId, orderId, ct))
            return new OrderActionResult(false, "Orders.ActionFailed");

        await using var db = await _dbFactory.CreateAsync(tenantId, ct);

        // Claim the order's transition before reading it: another action on the same order, from any process, is
        // refused here and never reaches the provider (WAS-104).
        await using var claim = await OrderActionLock.TryAcquireAsync(db, orderId, ct);
        if (claim is null)
            return Contested(orderId, target);

        var order = await db.Orders
            .AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null) return new OrderActionResult(false, "Orders.ActionFailed");

        if (order.InternalStatus != OrderStatus.New)
            return new OrderActionResult(false, "Orders.InvalidStatusForAction");

        // WAS-178: an automatic accept whose result is unknown may have reached the provider. Wasla sends nothing more for
        // the order, neither an accept nor a reject; the operator checks it on the provider's panel, and a provider
        // status observed by sync settles it.
        if (order.AutoApproveState is OrderAutoApproveState.Unconfirmed or OrderAutoApproveState.Calling)
            return await RefuseUnconfirmedAutoApproveAsync(tenantId, db, order, target);

        // The reason must be one the stored order's platform offers. A refused reason changes nothing and calls no
        // provider.
        if (target == OrderStatus.Cancelled && OrderRejectReasons.Refusal(order.Platform, rejectReasonId) is { } refusal)
        {
            _logger.LogInformation(
                "Order reject refused: reason missing or not offered by the platform. OrderId={OrderId} Platform={Platform} ReasonId={ReasonId}",
                orderId,
                order.Platform,
                rejectReasonId);
            return new OrderActionResult(false, refusal);
        }

        // WAS-411: nobody outside Wasla is told about an order of the restaurant's own channel, so its decision is the write.
        if (!FoodPlatforms.HasProvider(order.Platform))
            return await DecideInWaslaAsync(tenantId, db, order, target, rejectReasonId);

        var (providerRefusal, connection, client) = await ResolveProviderAsync(db, order, target, ct);
        if (providerRefusal is not null)
            return providerRefusal;

        var providerConnection = connection!.ToProviderContext(_secretManager, _yemeksepetiPlugin);

        // Read before anything is written or sent, so a read that fails leaves the order as it is.
        var preparationMinutes = target == OrderStatus.Preparing ? await PreparationMinutesAsync(db, order.Platform, ct) : 0;

        // WAS-178: the operator decides this order now, so a pending automatic approval ends before the provider call,
        // under the same claim, whatever the call's outcome. A failed accept or reject is then never followed by an
        // automatic accept. A failed write throws here, before any provider call. The pending first receipt stays.
        if (order.AutoApproveState == OrderAutoApproveState.Due)
            await SettleAutoApproveAsync(db, orderId, OrderAutoApproveState.Due, ct);

        // From here the action owns the transition. The provider call and the local write that records it no longer
        // follow the request: an aborted request must not leave a provider change without its local status. The
        // provider HTTP clients bound the call with their own timeouts.
        try
        {
            if (target == OrderStatus.Preparing)
            {
                await client!.AcceptOrderAsync(providerConnection, new ProviderOrderReference(order.ExternalOrderId, order.RawPayloadJson), preparationMinutes, CancellationToken.None);
            }
            else
            {
                var providerOrder = new ProviderOrderReference(order.ExternalOrderId, order.RawPayloadJson);
                await client!.RejectOrderAsync(providerConnection, providerOrder, rejectReasonId, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Provider action failed. OrderId={OrderId} Platform={Platform} Target={Target}", orderId, order.Platform, target);
            return new OrderActionResult(false, target == OrderStatus.Preparing ? "Orders.ApproveFailed" : "Orders.RejectFailed");
        }

        // Only now is the rejection known to have happened: a refused provider call returned above with nothing recorded.
        // The reason passed OrderRejectReasons above, so it is one this order's platform offers.
        RecordedCancellation? rejection = target == OrderStatus.Cancelled
            ? new RecordedCancellation(OrderCancellationOrigin.OperatorRejected, rejectReasonId is null ? null : order.Platform, rejectReasonId)
            : null;

        if (await CommitTransitionAsync(db, orderId, OrderStatus.New, target, CancellationToken.None, rejection, calledPackage: order.ExternalOrderId) is not { } version)
        {
            if (rejection is { } lostRace)
                await RecordOverItsEchoAsync(tenantId, db, orderId, lostRace);
            return StatusChangedAfterProviderCall(orderId, order.Platform, OrderStatus.New, target);
        }

        await PublishChangedAsync(tenantId, orderId, version);
        return new OrderActionResult(true, target == OrderStatus.Preparing ? "Orders.ApproveSuccess" : "Orders.RejectSuccess");
    }

    /// <summary>
    /// Accepts or rejects a New order that has no provider (WAS-411), under the caller's claim: the local write alone, with
    /// the same milestones, version and notification as an order whose provider was called first. The caller checked that
    /// <paramref name="rejectReasonId"/> is one of the order's reasons (<see cref="OrderRejectReasons"/>).
    /// </summary>
    private async Task<OrderActionResult> DecideInWaslaAsync(
        Guid tenantId, TenantDbContext db, Order order, OrderStatus target, int? rejectReasonId)
    {
        RecordedCancellation? rejection = target == OrderStatus.Cancelled
            ? new RecordedCancellation(OrderCancellationOrigin.OperatorRejected, order.Platform, rejectReasonId)
            : null;
        if (await CommitTransitionAsync(db, order.Id, OrderStatus.New, target, CancellationToken.None, rejection) is not { } version)
            return new OrderActionResult(false, "Orders.InvalidStatusForAction");

        await PublishChangedAsync(tenantId, order.Id, version);
        return new OrderActionResult(true, target == OrderStatus.Preparing ? "Orders.ApproveSuccess" : "Orders.RejectSuccess");
    }

    public async Task<OrderActionResult> TryAutoApproveAsync(Guid tenantId, Guid orderId, CancellationToken ct)
    {
        if (await RefusesTenantAsync(tenantId, orderId, ct))
            return new OrderActionResult(false, "Orders.ActionFailed");

        await using var db = await _dbFactory.CreateAsync(tenantId, ct);

        // The same claim as an operator's action (WAS-104). Held from before the read until the result is written, so an
        // approval whose provider call is still running keeps every other action, this one included, away from the order.
        await using var claim = await OrderActionLock.TryAcquireAsync(db, orderId, ct);
        if (claim is null)
            return Contested(orderId, OrderStatus.Preparing);

        var order = await db.Orders
            .AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null)
            return new OrderActionResult(false, "Orders.ActionFailed");

        if (order.AutoApproveState == OrderAutoApproveState.Calling)
        {
            // The claim was free, so the process that started this call has stopped before recording its result.
            await MarkAutoApproveUnconfirmedAsync(tenantId, db, order, ct);
            return new OrderActionResult(false, OrderAutoApprovePolicy.UnconfirmedKey);
        }

        if (order.AutoApproveState != OrderAutoApproveState.Due)
            return new OrderActionResult(false, "Orders.InvalidStatusForAction");

        if (order.InternalStatus != OrderStatus.New)
        {
            await SettleAutoApproveAsync(db, orderId, OrderAutoApproveState.Due, ct);
            return new OrderActionResult(false, "Orders.InvalidStatusForAction");
        }

        // Refused before any provider call (no connection or client, the store not confirmed, WAS-241): nothing was sent
        // and nothing will be. The order stays New for the operator, as before.
        var (refusal, connection, client) = await ResolveProviderAsync(db, order, OrderStatus.Preparing, ct);
        if (refusal is not null)
        {
            await SettleAutoApproveAsync(db, orderId, OrderAutoApproveState.Due, ct);
            return refusal;
        }

        var providerConnection = connection!.ToProviderContext(_secretManager, _yemeksepetiPlugin);

        // Read while the order is still Due: a read that fails is then safe to run again.
        var preparationMinutes = await PreparationMinutesAsync(db, order.Platform, ct);

        // Recorded before the call and committed on its own. A stop from here on leaves Calling, never Due, so nothing
        // calls the provider again for this order. A stop before it leaves Due, which is safe to run again.
        var startedAtUtc = DateTime.UtcNow;
        var marked = await db.Orders
            .Where(o => o.Id == orderId && o.InternalStatus == OrderStatus.New && o.AutoApproveState == OrderAutoApproveState.Due)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.AutoApproveState, OrderAutoApproveState.Calling)
                .SetProperty(o => o.AutoApproveCallStartedAt, startedAtUtc), ct);
        if (marked <= 0)
            return new OrderActionResult(false, "Orders.InvalidStatusForAction");

        // From here the approval owns the call and the write that records its result, as an operator's action does.
        try
        {
            await client!.AcceptOrderAsync(providerConnection, new ProviderOrderReference(order.ExternalOrderId, order.RawPayloadJson), preparationMinutes, CancellationToken.None);
        }
        catch (Exception ex) when (OrderAutoApprovePolicy.CertainlyNotSent(ex))
        {
            _logger.LogWarning(
                ex,
                "Automatic approval failed before a request was sent; the order stays New. OrderId={OrderId} Platform={Platform}",
                orderId,
                order.Platform);
            await SettleAutoApproveAsync(db, orderId, OrderAutoApproveState.Calling, CancellationToken.None);
            return new OrderActionResult(false, "Orders.ApproveFailed");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Automatic approval result is unknown; Wasla sends no further accept or reject for the order. OrderId={OrderId} Platform={Platform} CallStartedAtUtc={CallStartedAtUtc}",
                orderId,
                order.Platform,
                startedAtUtc);
            await MarkAutoApproveUnconfirmedAsync(tenantId, db, order, CancellationToken.None);
            return new OrderActionResult(false, OrderAutoApprovePolicy.UnconfirmedKey);
        }

        if (await CommitTransitionAsync(db, orderId, OrderStatus.New, OrderStatus.Preparing, CancellationToken.None, milestoneSource: OrderMilestoneSource.AutomaticApproval, calledPackage: order.ExternalOrderId) is not { } version)
            return StatusChangedAfterProviderCall(orderId, order.Platform, OrderStatus.New, OrderStatus.Preparing);

        await PublishChangedAsync(tenantId, orderId, version);
        return new OrderActionResult(true, "Orders.ApproveSuccess");
    }

    /// <summary>
    /// The preparation time an accept states, in minutes (WAS-356): the restaurant's setting for Trendyol GO, its default
    /// while none was chosen. Every other platform gets 0, "none stated": Yemeksepeti's client then works out its own
    /// acceptance time.
    /// </summary>
    private static async Task<int> PreparationMinutesAsync(TenantDbContext db, FoodPlatform platform, CancellationToken ct) =>
        platform != FoodPlatform.TrendyolYemek
            ? 0
            : await db.TenantOperationalSettings.AsNoTracking()
                .Where(s => s.Id == TenantOperationalModes.SettingsId)
                .Select(s => s.TrendyolGoPreparationMinutes)
                .FirstOrDefaultAsync(ct) ?? TrendyolGoPreparationTime.DefaultMinutes;

    /// <summary>
    /// The tenant's one connection for the order's platform (IX_PlatformConnections_Platform) and its client, or the
    /// refusal. The connection is used only while it still has the store the order was imported under (WAS-241).
    /// </summary>
    private async Task<(OrderActionResult? Refusal, PlatformConnection? Connection, IFoodPlatformClient? Client)> ResolveProviderAsync(
        TenantDbContext db,
        Order order,
        OrderStatus target,
        CancellationToken ct)
    {
        var connection = await db.PlatformConnections
            .AsNoTracking()
            .Where(c => c.IsActive && c.Platform == order.Platform)
            .OrderBy(c => c.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (connection is null)
            return (new OrderActionResult(false, "Orders.ActionFailed"), null, null);

        var client = _clients.FirstOrDefault(c => c.Platform.ToFoodPlatform() == order.Platform);
        if (client is null)
            return (new OrderActionResult(false, "Orders.ActionFailed"), null, null);

        if (RefuseUnconfirmedStore(order, connection, target) is { } storeRefusal)
            return (storeRefusal, null, null);

        return (null, connection, client);
    }

    /// <summary>
    /// An operator's accept or reject of an order whose automatic accept has an unknown result: refused before any
    /// provider call. A Calling order reached here holds no claim of its own process, so that process stopped during the
    /// call; the order is marked Unconfirmed first, so screens show it.
    /// </summary>
    private async Task<OrderActionResult> RefuseUnconfirmedAutoApproveAsync(Guid tenantId, TenantDbContext db, Order order, OrderStatus target)
    {
        if (order.AutoApproveState == OrderAutoApproveState.Calling)
            await MarkAutoApproveUnconfirmedAsync(tenantId, db, order, CancellationToken.None);

        _logger.LogInformation(
            "Order action refused: the automatic approval's result is unknown, so the provider was not called. OrderId={OrderId} Platform={Platform} Target={Target}",
            order.Id,
            order.Platform,
            target);
        return new OrderActionResult(false, OrderAutoApprovePolicy.UnconfirmedKey);
    }

    /// <summary>
    /// Calling → Unconfirmed with the order's <c>ChangeVersion</c> raised in the same transaction, then the live
    /// notification, so open screens show the operator notice. Only while the order is still New.
    /// </summary>
    private async Task MarkAutoApproveUnconfirmedAsync(Guid tenantId, TenantDbContext db, Order order, CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var rows = await db.Orders
            .Where(o => o.Id == order.Id && o.InternalStatus == OrderStatus.New && o.AutoApproveState == OrderAutoApproveState.Calling)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.AutoApproveState, OrderAutoApproveState.Unconfirmed)
                .SetProperty(o => o.UpdatedAt, o => o.UpdatedAt > nowUtc ? o.UpdatedAt : nowUtc), ct);
        if (rows <= 0)
        {
            await tx.RollbackAsync(ct);
            return;
        }

        var version = await OrderChangeVersions.NextAsync(db, order.Id, ct);
        await tx.CommitAsync(ct);

        _logger.LogWarning(
            "Automatic approval marked unconfirmed: the operator checks the order on the provider's panel, and the next provider status settles it. OrderId={OrderId} Platform={Platform}",
            order.Id,
            order.Platform);
        await PublishChangedAsync(tenantId, order.Id, version);
    }

    /// <summary>Ends a pending automatic approval that made no provider call, while it is still in <paramref name="expected"/>.</summary>
    private static Task<int> SettleAutoApproveAsync(TenantDbContext db, Guid orderId, OrderAutoApproveState expected, CancellationToken ct) =>
        db.Orders
            .Where(o => o.Id == orderId && o.AutoApproveState == expected)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.AutoApproveState, (OrderAutoApproveState?)null)
                .SetProperty(o => o.AutoApproveCallStartedAt, (DateTime?)null), ct);

    /// <summary>
    /// The provider carried out this rejection or cancellation, but sync stored the provider's own report of it first
    /// (WAS-200). Only a status the provider documents as the restaurant's own cancellation is this action's echo, so only
    /// that is replaced by what the operator chose. An unknown origin or a cancellation not from the restaurant stands:
    /// replacing it would be a guess. The status is untouched. False when there was no such echo.
    /// </summary>
    private async Task<bool> RecordOverItsEchoAsync(Guid tenantId, TenantDbContext db, Guid orderId, RecordedCancellation action)
    {
        var nowUtc = DateTime.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
        var rows = await db.Orders
            .Where(o => o.Id == orderId
                        && o.InternalStatus == OrderStatus.Cancelled
                        && o.CancellationOrigin == OrderCancellationOrigin.RestaurantOnPlatform)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.CancellationOrigin, action.Origin)
                .SetProperty(o => o.CancellationReasonPlatform, action.ReasonPlatform)
                .SetProperty(o => o.CancellationReasonCode, action.ReasonCode)
                .SetProperty(o => o.UpdatedAt, o => o.UpdatedAt > nowUtc ? o.UpdatedAt : nowUtc), CancellationToken.None);
        if (rows <= 0)
        {
            await tx.RollbackAsync(CancellationToken.None);
            return false;
        }

        var version = await OrderChangeVersions.NextAsync(db, orderId, CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);
        await PublishChangedAsync(tenantId, orderId, version);
        return true;
    }

    /// <summary>What an action knows about a cancellation it makes; written with the status (WAS-200).</summary>
    private readonly record struct RecordedCancellation(OrderCancellationOrigin Origin, FoodPlatform? ReasonPlatform, int? ReasonCode);

    // EN: Shared interface still uses Trendyol-shaped names; MarkInvoicedAsync here means ReadyForPickup for all implementing platforms (rename deferred).
    // TR: Ortak interface hâlâ Trendyol etkili isimler taşır; burada MarkInvoicedAsync tüm platformlarda ReadyForPickup anlamına gelir (isim değişikliği ertelendi).
    public Task<OrderActionResult> MarkReadyForPickupAsync(Guid tenantId, Guid orderId, CancellationToken ct) =>
        TransitionLifecycleAsync(
            tenantId,
            orderId,
            requiredCurrent: OrderStatus.Preparing,
            nextStatus: OrderStatus.ReadyForPickup,
            platformCall: static (client, connection, order, token) =>
                client.MarkInvoicedAsync(connection, new ProviderOrderReference(order.ExternalOrderId, order.RawPayloadJson), token),
            successKey: "Orders.MarkReadySuccess",
            ct,
            // WAS-338: the Yemeksepeti call (preparation-completed) is recorded before it is made, like the pickup handover.
            // Trendyol GO's invoiced call keeps its behavior: a failure may be tried again, and polling reports the result.
            recordsCall: static order => order.Platform == FoodPlatform.Yemeksepeti);

    // EN: MarkShippedAsync is the shared courier handoff / OnTheWay step despite the method name.
    // TR: MarkShippedAsync, isim Trendyol etkili olsa da burada ortak kurye teslimi / OnTheWay adımıdır.
    // User command only, for the restaurant's own courier (WAS-319): a platform's courier reports its pickup through provider
    // sync, so every other order is refused before any provider call. The client gets the stored order (Yemeksepeti reads
    // its callback address and order type), and the call is recorded before it is made (WAS-320).
    public Task<OrderActionResult> MarkOnTheWayAsync(Guid tenantId, Guid orderId, CancellationToken ct) =>
        LeaveAsync(tenantId, orderId, departure: null, ct);

    Task<OrderActionResult> IDeliveryOrderSteps.DepartAsync(Guid tenantId, Guid orderId, Guid deliveryId, DeliveryActor actor, CancellationToken ct) =>
        LeaveAsync(tenantId, orderId, new CourierDeparture(deliveryId, actor), ct);

    Task<OrderActionResult> IDeliveryOrderSteps.CompleteAsync(Guid tenantId, Guid orderId, DateTime deliveredAtUtc, CancellationToken ct) =>
        CompleteAsync(tenantId, orderId, deliveredAtUtc, ct);

    /// <summary>The courier's delivery an "on the way" step is taken for (WAS-373), and who takes it.</summary>
    private sealed record CourierDeparture(Guid DeliveryId, DeliveryActor Actor);

    private Task<OrderActionResult> LeaveAsync(Guid tenantId, Guid orderId, CourierDeparture? departure, CancellationToken ct) =>
        TransitionLifecycleAsync(
            tenantId,
            orderId,
            requiredCurrent: OrderStatus.ReadyForPickup,
            nextStatus: OrderStatus.OnTheWay,
            platformCall: static (client, connection, order, token) =>
                client.MarkShippedAsync(connection, new ProviderOrderReference(order.ExternalOrderId, order.RawPayloadJson), token),
            successKey: "Orders.HandToCourierSuccess",
            ct,
            refuseUserCommand: static order => OrderDeliveryPolicy.RefuseCourierPickup(order.Platform, order.FulfillmentMode),
            recordsCall: static _ => true,
            departure: departure);

    // User command only. Provider sync applies Delivered through its own merge, which this guard does not touch. The
    // policy decides per order (WAS-318): a customer pickup the restaurant completes starts from ReadyForPickup, with no
    // OnTheWay; the restaurant's own courier and every Yemeksepeti delivery start from OnTheWay (WAS-319); an order whose
    // delivery the platform reports is refused. The client gets the stored order (Yemeksepeti reads its callback address
    // and order type), and the call is recorded before it is made (WAS-320). A Yemeksepeti delivery has no delivered
    // report, so it is completed in Wasla alone.
    public Task<OrderActionResult> MarkDeliveredAsync(Guid tenantId, Guid orderId, CancellationToken ct) =>
        CompleteAsync(tenantId, orderId, deliveredAtUtc: null, ct);

    private Task<OrderActionResult> CompleteAsync(Guid tenantId, Guid orderId, DateTime? deliveredAtUtc, CancellationToken ct) =>
        TransitionLifecycleAsync(
            tenantId,
            orderId,
            requiredCurrent: OrderStatus.OnTheWay,
            nextStatus: OrderStatus.Delivered,
            platformCall: static (client, connection, order, token) =>
                client.MarkDeliveredAsync(connection, new ProviderOrderReference(order.ExternalOrderId, order.RawPayloadJson), token),
            successKey: "Orders.MarkDeliveredSuccess",
            ct,
            refuseUserCommand: static order => OrderDeliveryPolicy.RestaurantCompletesFrom(order.Platform, order.FulfillmentMode) is null
                ? OrderDeliveryPolicy.UserDeliveryNotAllowedKey
                : null,
            requiredCurrentFor: static order => OrderDeliveryPolicy.RestaurantCompletesFrom(order.Platform, order.FulfillmentMode),
            recordsCall: static _ => true,
            endsInWaslaAlone: static order => OrderDeliveryPolicy.DeliveryIsKnownOnlyToWasla(order.Platform, order.FulfillmentMode),
            deliveredAtUtc: deliveredAtUtc);

    private delegate Task LifecyclePlatformCall(
        IFoodPlatformClient client,
        ProviderConnectionContext connection,
        Order order,
        CancellationToken ct);

    private async Task<OrderActionResult> TransitionLifecycleAsync(
        Guid tenantId,
        Guid orderId,
        OrderStatus requiredCurrent,
        OrderStatus nextStatus,
        LifecyclePlatformCall? platformCall,
        string successKey,
        CancellationToken ct,
        Func<Order, string?>? refuseUserCommand = null,
        Func<Order, OrderStatus?>? requiredCurrentFor = null,
        Func<Order, bool>? recordsCall = null,
        Func<Order, bool>? endsInWaslaAlone = null,
        CourierDeparture? departure = null,
        DateTime? deliveredAtUtc = null)
    {
        if (await RefusesTenantAsync(tenantId, orderId, ct))
            return new OrderActionResult(false, "Orders.ActionFailed");

        await using var db = await _dbFactory.CreateAsync(tenantId, ct);

        await using var claim = await OrderActionLock.TryAcquireAsync(db, orderId, ct);
        if (claim is null)
            return Contested(orderId, nextStatus);

        var order = await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null) return new OrderActionResult(false, "Orders.ActionFailed");

        // The order's own starting status when the step depends on the order (WAS-318), otherwise the step's.
        requiredCurrent = requiredCurrentFor?.Invoke(order) ?? requiredCurrent;
        if (order.InternalStatus != requiredCurrent)
            return new OrderActionResult(false, "Orders.InvalidStatusForAction");

        var refusal = refuseUserCommand?.Invoke(order);
        if (refusal is not null)
            return new OrderActionResult(false, refusal);

        // WAS-375: the platform does not know yet that the restaurant makes this order's new package, so it would refuse
        // "ready". The kitchen's step is kept, and the follow-up tells the platform both, in their order.
        var toldLater = nextStatus == OrderStatus.ReadyForPickup && order.PackageStepDue == OrderStatus.Preparing;
        if (toldLater)
            await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.PackageStepTries, 0), CancellationToken.None);

        // A later step cannot wait like that: the platform refuses it for a package it still holds as new, and a recorded
        // call without a usable answer would then block the order. The follow-up tells the platform within moments.
        if (!toldLater && nextStatus != OrderStatus.ReadyForPickup && order.PackageStepDue is not null)
            return new OrderActionResult(false, OrderItemRemovals.NotToldKey);

        // WAS-373: a courier leaves only with a package that is still assigned to them. Taking an assignment back or
        // refusing it needs this claim too, so it cannot happen between here and the write below.
        if (departure is not null
            && !await db.Deliveries.AnyAsync(d => d.Id == departure.DeliveryId && d.OrderId == orderId && d.Status == DeliveryStatus.Assigned, ct))
        {
            return new OrderActionResult(false, "Orders.InvalidStatusForAction");
        }

        var actor = departure?.Actor ?? DeliveryActor.UnnamedRestaurant;

        // WAS-319: a step no platform knows calls no provider, so it needs no connection either: an order whose connection
        // was removed or changed its store can still be completed. An order without a provider (WAS-411) has only such steps.
        if (toldLater || !FoodPlatforms.HasProvider(order.Platform) || endsInWaslaAlone?.Invoke(order) == true)
        {
            if (await CommitTransitionAsync(db, orderId, requiredCurrent, nextStatus, CancellationToken.None, actor: actor, deliveredAtUtc: deliveredAtUtc) is not { } localVersion)
                return new OrderActionResult(false, "Orders.InvalidStatusForAction");

            await PublishChangedAsync(tenantId, orderId, localVersion);
            return new OrderActionResult(true, successKey);
        }

        var connection = await db.PlatformConnections
            .AsNoTracking()
            .Where(c => c.IsActive && c.Platform == order.Platform)
            .OrderBy(c => c.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (connection is null)
            return new OrderActionResult(false, "Orders.OrderActionFailed");

        var client = _clients.FirstOrDefault(c => c.Platform.ToFoodPlatform() == order.Platform);
        if (client is null)
            return new OrderActionResult(false, "Orders.OrderActionFailed");

        if (RefuseUnconfirmedStore(order, connection, nextStatus) is { } storeRefusal)
            return storeRefusal;

        var providerConnection = connection.ToProviderContext(_secretManager, _yemeksepetiPlugin);

        // WAS-320: a recorded step is written as started, on its own, before the call. A step whose earlier call has an
        // unknown result is never sent again: a retry after a lost answer or a failed local save would call the provider
        // a second time. Only a provider status settles that order.
        var recorded = platformCall is not null && recordsCall?.Invoke(order) == true;
        if (recorded)
        {
            if (order.ProviderCallTarget == nextStatus)
            {
                // The process that sent the step may have stopped before it recorded that the courier left.
                if (nextStatus == OrderStatus.OnTheWay)
                    await LeaveWithoutAnswerAsync(tenantId, db, orderId, actor);
                return RefuseUnconfirmedStep(order, nextStatus);
            }

            var startedAtUtc = DateTime.UtcNow;
            var marked = await db.Orders
                .Where(o => o.Id == orderId
                            && o.InternalStatus == requiredCurrent
                            && (o.ProviderCallTarget == null || o.ProviderCallTarget != nextStatus))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.ProviderCallTarget, (OrderStatus?)nextStatus)
                    .SetProperty(o => o.ProviderCallStartedAt, (DateTime?)startedAtUtc), ct);
            if (marked <= 0)
                return new OrderActionResult(false, "Orders.InvalidStatusForAction");
        }

        // The action owns the transition: as in ExecuteAsync, the provider call and its local write ignore the request token.
        try
        {
            if (platformCall is not null)
                await platformCall(client, providerConnection, order, CancellationToken.None);
        }
        catch (Exception ex) when (recorded && !ProviderStepCertainlyNotApplied(ex))
        {
            _logger.LogWarning(
                ex,
                "Lifecycle provider call result is unknown; Wasla does not send the step again for the order. OrderId={OrderId} Platform={Platform} {From}->{To}",
                orderId,
                order.Platform,
                requiredCurrent,
                nextStatus);
            if (nextStatus == OrderStatus.OnTheWay)
                await LeaveWithoutAnswerAsync(tenantId, db, orderId, actor);
            return new OrderActionResult(false, ProviderStepUnconfirmedKey);
        }
        catch (Exception ex)
        {
            if (recorded)
                await ClearProviderCallAsync(db, orderId, nextStatus);
            _logger.LogWarning(
                ex,
                "Lifecycle provider action failed. OrderId={OrderId} Platform={Platform} {From}->{To}",
                orderId,
                order.Platform,
                requiredCurrent,
                nextStatus);
            if (nextStatus == OrderStatus.OnTheWay)
                await RecordRefusedDepartureAsync(tenantId, db, orderId);
            return new OrderActionResult(false, "Orders.OrderActionFailed");
        }

        if (await CommitTransitionAsync(db, orderId, requiredCurrent, nextStatus, CancellationToken.None, actor: actor, deliveredAtUtc: deliveredAtUtc) is not { } version)
            return StatusChangedAfterProviderCall(orderId, order.Platform, requiredCurrent, nextStatus);

        await PublishChangedAsync(tenantId, orderId, version);
        return new OrderActionResult(true, successKey);
    }

    /// <summary>
    /// WAS-373: the departure was sent and its answer is missing. The order stays ready (WAS-320), but its courier goes, so
    /// an assigned delivery becomes on the way. An order without one is left exactly as it is.
    /// </summary>
    private Task LeaveWithoutAnswerAsync(Guid tenantId, TenantDbContext db, Guid orderId, DeliveryActor actor) =>
        WriteAssignedDeliveryAsync(
            tenantId,
            db,
            orderId,
            db.Orders.Where(o => o.Id == orderId && o.InternalStatus == OrderStatus.ReadyForPickup && o.ProviderCallTarget == OrderStatus.OnTheWay),
            (delivery, nowUtc) => DeliveryRecords.DepartAsync(db, delivery, actor, nowUtc, CancellationToken.None));

    /// <summary>WAS-373: the platform certainly refused the departure, so an assigned delivery stays and says so.</summary>
    private Task RecordRefusedDepartureAsync(Guid tenantId, TenantDbContext db, Guid orderId) =>
        WriteAssignedDeliveryAsync(
            tenantId,
            db,
            orderId,
            db.Orders.Where(o => o.Id == orderId && o.InternalStatus == OrderStatus.ReadyForPickup),
            (delivery, nowUtc) => DeliveryRecords.RecordRefusedDepartureAsync(db, delivery, nowUtc, CancellationToken.None));

    /// <summary>
    /// Writes what became of an assigned delivery after the provider call, with the order's new <c>ChangeVersion</c> and
    /// its notification. A failure is logged and never changes the action's answer, which the provider has already
    /// decided: the delivery then stays assigned, and the courier's next try records it without a second call.
    /// </summary>
    private async Task WriteAssignedDeliveryAsync(
        Guid tenantId,
        TenantDbContext db,
        Guid orderId,
        IQueryable<Order> stillWaiting,
        Func<Delivery, DateTime, Task> write)
    {
        try
        {
            if (!await db.Deliveries.AnyAsync(d => d.OrderId == orderId, CancellationToken.None))
                return;

            await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
            if (await stillWaiting.ExecuteUpdateAsync(s => s.SetProperty(o => o.ChangeVersion, o => o.ChangeVersion + 1), CancellationToken.None) <= 0
                || await DeliveryRecords.OpenAsync(db, orderId, CancellationToken.None) is not { Status: DeliveryStatus.Assigned } delivery)
            {
                await tx.RollbackAsync(CancellationToken.None);
                return;
            }

            await write(delivery, DateTime.UtcNow);
            var version = await db.Orders.AsNoTracking().Where(o => o.Id == orderId).Select(o => o.ChangeVersion).SingleAsync(CancellationToken.None);
            await tx.CommitAsync(CancellationToken.None);
            await PublishChangedAsync(tenantId, orderId, version);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The courier delivery of an order was not updated after its provider call. OrderId={OrderId}", orderId);
        }
    }

    /// <summary>
    /// The action result for a lifecycle step whose provider call has an unknown result (WAS-320). Wasla does not send the
    /// step again; the operator checks the order on the provider's panel, and a provider status settles it.
    /// </summary>
    internal const string ProviderStepUnconfirmedKey = "Orders.ProviderStepUnconfirmed";

    /// <summary>
    /// True only when a failed lifecycle call certainly did not change the order on the provider: the client refused it
    /// before sending (as for the automatic approval, <see cref="OrderAutoApprovePolicy.CertainlyNotSent"/>), or the
    /// provider refused the request's authentication (401, 403), so it did not process it. A timeout, a network failure
    /// and every other answer are unknown.
    /// </summary>
    internal static bool ProviderStepCertainlyNotApplied(Exception exception) =>
        OrderAutoApprovePolicy.CertainlyNotSent(exception)
        || exception is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden };

    private OrderActionResult RefuseUnconfirmedStep(Order order, OrderStatus nextStatus)
    {
        _logger.LogInformation(
            "Order action refused: the step's earlier provider call has an unknown result, so the provider was not called again. OrderId={OrderId} Platform={Platform} Target={Target} CallStartedAtUtc={CallStartedAtUtc}",
            order.Id,
            order.Platform,
            nextStatus,
            order.ProviderCallStartedAt);
        return new OrderActionResult(false, ProviderStepUnconfirmedKey);
    }

    /// <summary>Clears a recorded step whose call certainly did not change the order, so the operator may try again.</summary>
    private static Task<int> ClearProviderCallAsync(TenantDbContext db, Guid orderId, OrderStatus target) =>
        db.Orders
            .Where(o => o.Id == orderId && o.ProviderCallTarget == target)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.ProviderCallTarget, (OrderStatus?)null)
                .SetProperty(o => o.ProviderCallStartedAt, (DateTime?)null), CancellationToken.None);

    /// <summary>
    /// Moves the order from <paramref name="requiredCurrent"/> to <paramref name="nextStatus"/> and raises its
    /// <c>ChangeVersion</c> in one short transaction (provider calls happen before it), and returns the new version.
    /// The update only applies while the order is still in <paramref name="requiredCurrent"/>, so of simultaneous
    /// writers exactly one changes it, and a status Worker sync applied meanwhile is never overwritten. Null when the
    /// order was no longer in that status; then nothing is committed. The transition's timestamp is set only if empty,
    /// and <paramref name="milestoneSource"/> is stored only with a time this write sets (WAS-201);
    /// entering Preparing is the acceptance and sets <c>AcceptedAt</c>. <paramref name="cancellation"/> is written by the
    /// same statement as a Cancelled status, so the two cannot differ; without it the origin stays unknown. Every
    /// transition clears a recorded provider call (WAS-320): the step it recorded is now settled. The order's courier
    /// delivery, when it has one, follows in the same transaction (WAS-373); <paramref name="actor"/> took the step.
    /// <paramref name="deliveredAtUtc"/> is when a courier handed the order over, if that is known and earlier than now (WAS-428).
    /// </summary>
    private static Task<long?> CommitTransitionAsync(
        TenantDbContext db,
        Guid orderId,
        OrderStatus requiredCurrent,
        OrderStatus nextStatus,
        CancellationToken ct,
        RecordedCancellation? cancellation = null,
        OrderMilestoneSource milestoneSource = OrderMilestoneSource.OperatorAction,
        string? calledPackage = null,
        DeliveryActor? actor = null,
        DateTime? deliveredAtUtc = null) =>
        CommitTransitionAsync(
            db, orderId, db.Orders.Where(o => o.Id == orderId && o.InternalStatus == requiredCurrent), nextStatus, ct, cancellation, milestoneSource, calledPackage, actor,
            deliveredAtUtc);

    /// <param name="claimed">The order while it may still take the step.</param>
    /// <inheritdoc cref="CommitTransitionAsync(TenantDbContext, Guid, OrderStatus, OrderStatus, CancellationToken, RecordedCancellation?, OrderMilestoneSource, string?, DeliveryActor?, DateTime?)"/>
    private static async Task<long?> CommitTransitionAsync(
        TenantDbContext db,
        Guid orderId,
        IQueryable<Order> claimed,
        OrderStatus nextStatus,
        CancellationToken ct,
        RecordedCancellation? cancellation = null,
        OrderMilestoneSource milestoneSource = OrderMilestoneSource.OperatorAction,
        string? calledPackage = null,
        DeliveryActor? actor = null,
        DateTime? deliveredAtUtc = null)
    {
        var nowUtc = DateTime.UtcNow;
        var deliveredAt = deliveredAtUtc < nowUtc ? deliveredAtUtc : nowUtc;
        OrderCancellationOrigin? origin = cancellation?.Origin;
        FoodPlatform? reasonPlatform = cancellation?.ReasonPlatform;
        int? reasonCode = cancellation?.ReasonCode;
        OrderMilestoneSource? source = milestoneSource;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Leaving New ends any pending automatic approval in the same statement (WAS-178): the state exists only on a New order.
        var rows = nextStatus switch
        {
            OrderStatus.Preparing => await claimed.ExecuteUpdateAsync(s => s
                .SetProperty(o => o.InternalStatus, nextStatus)
                .SetProperty(o => o.AcceptedAt, o => o.AcceptedAt ?? nowUtc)
                .SetProperty(o => o.AcceptedAtSource, o => o.AcceptedAt == null ? source : o.AcceptedAtSource)
                // The automatic receipt is owed from the acceptance on, whoever accepted (WAS-178): one that the caller cannot
                // create, or a stop before it does, leaves it to the Worker's recovery.
                .SetProperty(o => o.FirstReceiptDue, o => o.FirstReceiptDue
                    || db.TenantOperationalSettings.Any(t => t.Id == TenantOperationalModes.SettingsId && t.AutoPrintReceiptOnAutoApprove))
                // WAS-375: the platform replaced the package while it was accepted, so the new one still needs the accept.
                .SetProperty(o => o.PackageStepDue, o => calledPackage != null && o.ExternalOrderId != calledPackage ? nextStatus : o.PackageStepDue)
                .SetProperty(o => o.AutoApproveState, (OrderAutoApproveState?)null)
                .SetProperty(o => o.AutoApproveCallStartedAt, (DateTime?)null)
                .SetProperty(o => o.ProviderCallTarget, (OrderStatus?)null)
                .SetProperty(o => o.ProviderCallStartedAt, (DateTime?)null)
                .SetProperty(o => o.UpdatedAt, nowUtc), ct),
            OrderStatus.Cancelled => await claimed.ExecuteUpdateAsync(s => s
                .SetProperty(o => o.InternalStatus, nextStatus)
                .SetProperty(o => o.CancelledAt, o => o.CancelledAt ?? nowUtc)
                .SetProperty(o => o.CancelledAtSource, o => o.CancelledAt == null ? source : o.CancelledAtSource)
                .SetProperty(o => o.CancellationOrigin, origin)
                .SetProperty(o => o.CancellationReasonPlatform, reasonPlatform)
                .SetProperty(o => o.CancellationReasonCode, reasonCode)
                // WAS-302: the platform is told nothing more about a cancelled order's package.
                .SetProperty(o => o.PackageStepDue, (OrderStatus?)null)
                .SetProperty(o => o.AutoApproveState, (OrderAutoApproveState?)null)
                .SetProperty(o => o.AutoApproveCallStartedAt, (DateTime?)null)
                .SetProperty(o => o.ProviderCallTarget, (OrderStatus?)null)
                .SetProperty(o => o.ProviderCallStartedAt, (DateTime?)null)
                .SetProperty(o => o.UpdatedAt, nowUtc), ct),
            OrderStatus.ReadyForPickup => await claimed.ExecuteUpdateAsync(s => s
                .SetProperty(o => o.InternalStatus, nextStatus)
                .SetProperty(o => o.ReadyAt, o => o.ReadyAt ?? nowUtc)
                .SetProperty(o => o.ReadyAtSource, o => o.ReadyAt == null ? source : o.ReadyAtSource)
                .SetProperty(o => o.AutoApproveState, (OrderAutoApproveState?)null)
                .SetProperty(o => o.AutoApproveCallStartedAt, (DateTime?)null)
                .SetProperty(o => o.ProviderCallTarget, (OrderStatus?)null)
                .SetProperty(o => o.ProviderCallStartedAt, (DateTime?)null)
                .SetProperty(o => o.UpdatedAt, nowUtc), ct),
            OrderStatus.OnTheWay => await claimed.ExecuteUpdateAsync(s => s
                .SetProperty(o => o.InternalStatus, nextStatus)
                .SetProperty(o => o.OnTheWayAt, o => o.OnTheWayAt ?? nowUtc)
                .SetProperty(o => o.OnTheWayAtSource, o => o.OnTheWayAt == null ? source : o.OnTheWayAtSource)
                .SetProperty(o => o.AutoApproveState, (OrderAutoApproveState?)null)
                .SetProperty(o => o.AutoApproveCallStartedAt, (DateTime?)null)
                .SetProperty(o => o.ProviderCallTarget, (OrderStatus?)null)
                .SetProperty(o => o.ProviderCallStartedAt, (DateTime?)null)
                .SetProperty(o => o.UpdatedAt, nowUtc), ct),
            OrderStatus.Delivered => await claimed.ExecuteUpdateAsync(s => s
                .SetProperty(o => o.InternalStatus, nextStatus)
                // A departure the platform reported late may be stored with a later time than the handover.
                .SetProperty(o => o.DeliveredAt, o => o.DeliveredAt ?? (o.OnTheWayAt > deliveredAt ? o.OnTheWayAt : deliveredAt))
                .SetProperty(o => o.DeliveredAtSource, o => o.DeliveredAt == null ? source : o.DeliveredAtSource)
                .SetProperty(o => o.AutoApproveState, (OrderAutoApproveState?)null)
                .SetProperty(o => o.AutoApproveCallStartedAt, (DateTime?)null)
                .SetProperty(o => o.ProviderCallTarget, (OrderStatus?)null)
                .SetProperty(o => o.ProviderCallStartedAt, (DateTime?)null)
                .SetProperty(o => o.UpdatedAt, nowUtc), ct),
            _ => await claimed.ExecuteUpdateAsync(s => s
                .SetProperty(o => o.InternalStatus, nextStatus)
                .SetProperty(o => o.AutoApproveState, (OrderAutoApproveState?)null)
                .SetProperty(o => o.AutoApproveCallStartedAt, (DateTime?)null)
                .SetProperty(o => o.ProviderCallTarget, (OrderStatus?)null)
                .SetProperty(o => o.ProviderCallStartedAt, (DateTime?)null)
                .SetProperty(o => o.UpdatedAt, nowUtc), ct)
        };
        if (rows <= 0)
        {
            await tx.RollbackAsync(ct);
            return null;
        }

        await DeliveryRecords.FollowOrderAsync(db, orderId, nextStatus, actor ?? DeliveryActor.UnnamedRestaurant, nowUtc, ct);
        var version = await OrderChangeVersions.NextAsync(db, orderId, ct);
        await tx.CommitAsync(ct);
        return version;
    }

    /// <summary>
    /// Null when the connection still has the store the order was imported under. Otherwise the action is refused before
    /// the provider is called and before anything is written (WAS-241): another store would get this order's provider
    /// id with its own identity and credentials. An order stored before Wasla recorded its store is refused the same
    /// way, because its store cannot be confirmed.
    /// </summary>
    private OrderActionResult? RefuseUnconfirmedStore(Order order, PlatformConnection connection, OrderStatus target)
    {
        var match = OrderStoreIdentity.Compare(order, connection);
        if (match == OrderStoreMatch.Same)
            return null;

        _logger.LogWarning(
            "Order action refused: the order's store is not confirmed as the connection's current store, so the provider was not called. OrderId={OrderId} Platform={Platform} ConnectionId={ConnectionId} Target={Target} Match={Match} OrderStoreId={OrderStoreId} OrderSupplierId={OrderSupplierId} ConnectionStoreId={ConnectionStoreId} ConnectionSupplierId={ConnectionSupplierId}",
            order.Id,
            order.Platform,
            connection.Id,
            target,
            match,
            order.StoreId,
            order.SupplierId,
            connection.StoreId,
            connection.SupplierId);
        return new OrderActionResult(false, OrderStoreIdentity.NotConfirmedKey);
    }

    // Another action on the same order holds its transition: this one changes nothing and calls no provider.
    private OrderActionResult Contested(Guid orderId, OrderStatus target)
    {
        _logger.LogInformation(
            "Order action refused: another action on the order is in progress. OrderId={OrderId} Target={Target}",
            orderId,
            target);
        return new OrderActionResult(false, OrderActionResult.AnotherStepRunningKey);
    }

    // The provider call succeeded, but the order left the required status meanwhile (Worker sync applied a provider
    // status). The local status the sync wrote stands; this action records and publishes nothing.
    private OrderActionResult StatusChangedAfterProviderCall(Guid orderId, FoodPlatform platform, OrderStatus from, OrderStatus to)
    {
        _logger.LogWarning(
            "Order status changed during the provider call; the local transition was not applied. OrderId={OrderId} Platform={Platform} {From}->{To}",
            orderId,
            platform,
            from,
            to);
        return new OrderActionResult(false, "Orders.InvalidStatusForAction");
    }

    // After the save committed the status change: open Live Screens read their snapshot again. Never fails the action.
    private Task PublishChangedAsync(Guid tenantId, Guid orderId, long version) =>
        TenantChangePublisher.PublishAsync(_notifier, tenantId, new OrderChanged(orderId, version), _logger);
}

