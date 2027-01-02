using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Orders.Services;
using Wasla.Application.Abstractions.Platform;
using Wasla.Integrations.Platform;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Application.Abstractions.Setup;
using Wasla.Application.Orders;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Platform.TrendyolGo;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Deliveries;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Persistence.Tenant.Configurations;
using Wasla.Infrastructure.Platform;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Infrastructure.Realtime;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.Sync;

/// <summary>
/// The tenant-scoped write path for one provider order observation (WAS-18): normalization, the idempotent order write
/// keyed by <c>Platform</c> + <c>ExternalOrderId</c>, and the guarded lifecycle transition with its side effects
/// (auto-approve, provider-accepted receipt, live notification). <see cref="OrderSyncService"/> is its polling caller and
/// owns fetch windows, checkpoints and connection health; this class owns what happens to one order.
/// </summary>
internal sealed class OrderIngestion
{
    private readonly IOrderStatusMapper _statusMapper;
    private readonly IOrderAutoApproveService _autoApprove;
    private readonly IOrderReceiptCreationService _receiptCreation;
    private readonly ITenantChangeNotifier _notifier;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;

    /// <param name="logger">The caller's logger, so ingestion messages keep the caller's category.</param>
    /// <param name="time">The caller's clock; an order's age for its automation is measured with it (WAS-345).</param>
    public OrderIngestion(
        IOrderStatusMapper statusMapper,
        IOrderAutoApproveService autoApprove,
        IOrderReceiptCreationService receiptCreation,
        ITenantChangeNotifier notifier,
        ILogger logger,
        TimeProvider time)
    {
        _statusMapper = statusMapper;
        _autoApprove = autoApprove;
        _receiptCreation = receiptCreation;
        _notifier = notifier;
        _logger = logger;
        _time = time;
    }

    /// <summary>
    /// Applies one full package observation (every order field, items and options) to the tenant database behind
    /// <paramref name="db"/>: inserts it when the order is new, otherwise updates it through the locked re-read and the
    /// status merge. <paramref name="connection"/> is the tenant's connection the observation was fetched for.
    /// With <paramref name="deferNewOrderAutomation"/>, a new order's automatic approval is stored as owed (Due) but not
    /// run: the caller runs it once it has answered the provider (WAS-339), and the Worker's recovery runs it if the
    /// caller stops first.
    /// </summary>
    internal async Task<OrderUpsertResult> IngestPackageAsync(
        Guid tenantId,
        TenantDbContext db,
        PlatformConnection connection,
        ExternalOrderDto external,
        bool milestonesObservedLive,
        CancellationToken ct,
        bool deferNewOrderAutomation = false)
    {
        if (string.IsNullOrWhiteSpace(external.ExternalOrderId))
        {
            _logger.LogWarning(
                "Skipping external order because ExternalOrderId is missing. Platform={Platform}, ExternalOrderCode={ExternalOrderCode}",
                external.Platform,
                external.ExternalOrderCode);
            return new OrderUpsertResult(false, false, true, false, null);
        }

        if (ContradictsConnection(connection, external) is { } field)
        {
            // The provider says this order is not the connection's: storing it would show another location's order to
            // this tenant. Nothing is written; the window still completes, because the order is not this tenant's.
            _logger.LogWarning(
                "Provider order refused: its {Field} does not match the connection it was fetched for, so it was not stored. TenantId={TenantId}, ConnectionId={ConnectionId}, Platform={Platform}, ConnectionStoreId={ConnectionStoreId}, ProviderStoreId={ProviderStoreId}, ConnectionSupplierId={ConnectionSupplierId}, ProviderSupplierId={ProviderSupplierId}, ExternalOrderId={ExternalOrderId}",
                field,
                tenantId,
                connection.Id,
                connection.Platform,
                connection.StoreId,
                external.ProviderStoreId,
                connection.SupplierId,
                external.ProviderSupplierId,
                external.ExternalOrderId);
            return new OrderUpsertResult(false, false, true, false, external.ExternalOrderId);
        }

        var key = IdempotencyKey(external.Platform.ToFoodPlatform(), external.ExternalOrderId);

        var nowUtc = DateTime.UtcNow;
        external = WithPlausibleProviderTimes(external, nowUtc);
        var newStatus = _statusMapper.MapToInternalStatus(
            external.Platform.ToFoodPlatform(),
            external.ExternalStatus);

        var (existing, replacement, isEarlierPackage) = await FindOrderOfAsync(db, connection, external, key, ct).ConfigureAwait(false);
        if (isEarlierPackage)
            return new OrderUpsertResult(false, false, false, true, external.ExternalOrderId);

        if (external.IsReplacedPackage)
        {
            // Closed before Wasla ever saw it: its new package is the order.
            return existing is null
                ? new OrderUpsertResult(false, false, false, true, external.ExternalOrderId)
                : await NoteClosedPackageAsync(db, existing, nowUtc, ct).ConfigureAwait(false);
        }

        if (existing is null)
        {
            var order = MapToOrderEntity(
                external,
                connection,
                key,
                receivedAtUtc: nowUtc,
                internalStatus: newStatus,
                nowUtc: nowUtc,
                milestonesObservedLive: milestonesObservedLive);

            order.ChangeVersion = OrderChangeVersions.Initial;
            var tooOldForAutomation = IsTooOldForAutomation(order.Platform, order.CreatedAtPlatform, order.ReceivedAt);
            await SetNewOrderAutomationAsync(tenantId, db, order, tooOldForAutomation, ct).ConfigureAwait(false);
            if (await TryInsertNewOrderAsync(db, order, _time, ct).ConfigureAwait(false))
            {
                // The new order is committed: open Live Screens read their snapshot again.
                await TenantChangePublisher.PublishAsync(_notifier, tenantId, new OrderChanged(order.Id, order.ChangeVersion), _logger)
                    .ConfigureAwait(false);

                _logger.LogDebug(
                    "Inserted order. OrderId={OrderId}, ExternalOrderId={ExternalOrderId}, Platform={Platform}, Status={Status}, ReceivedAtUtc={ReceivedAtUtc}",
                    order.Id,
                    order.ExternalOrderId,
                    order.Platform,
                    order.InternalStatus,
                    order.ReceivedAt);

                // A pushed order is answered first; its caller runs the approval after the answer (WAS-339).
                if (!deferNewOrderAutomation)
                {
                    // A stop requested now (the Worker is shutting down) ends the pass; what the order still owes stays
                    // stored with it, and the recovery after the restart runs it (WAS-178).
                    try
                    {
                        await _autoApprove.ProcessNewlyInsertedOrderAsync(
                            tenantId,
                            order.Id,
                            order.InternalStatus,
                            ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        _logger.LogWarning(
                            ex,
                            "Auto-approve processing failed but sync continued. TenantId={TenantId}, OrderId={OrderId}",
                            tenantId,
                            order.Id);
                    }
                }

                if (!tooOldForAutomation)
                {
                    await TryCreateReceiptIfProviderAcceptedAsync(
                        tenantId,
                        order.Id,
                        oldStatus: null,
                        newStatus: order.InternalStatus,
                        ct).ConfigureAwait(false);
                }

                return new OrderUpsertResult(true, false, false, false, order.ExternalOrderId);
            }

            // Another caller inserted this order after the read above and committed first (another Worker, or a second
            // observation of the same package). Its insert ran the new-order side effects; this observation is applied
            // to the stored order like any repeated one: unchanged, or through the locked update and the status merge.
            existing = await FindByKeyAsync(db, key, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The order's identity was taken by a concurrent insert, but the order cannot be read.");

            _logger.LogInformation(
                "Order was stored by a concurrent sync; this observation is applied to it. TenantId={TenantId}, OrderId={OrderId}, ExternalOrderId={ExternalOrderId}, Platform={Platform}",
                tenantId,
                existing.Id,
                existing.ExternalOrderId,
                existing.Platform);
        }

        external = WithStoredCustomerData(existing, external);

        // Read child rows before any transaction. An unchanged order must not open the
        // mutation transaction, delete children, or call SaveChanges for the order.
        var persistedItems = await LoadPersistedItemSnapshotsAsync(db, existing.Id, ct).ConfigureAwait(false);
        if (replacement is null && IsSemanticallyUnchanged(existing, persistedItems, external, newStatus))
            return new OrderUpsertResult(false, false, false, true, existing.ExternalOrderId);

        var foundAs = existing.ExternalOrderId;
        await using var tx = await db.Database.BeginTransactionAsync(ct)
            .ConfigureAwait(false);

        // An operator action or another Worker may have committed a status or items since the reads above (WAS-123):
        // the comparison and the merge below start from the row and items read again under the row lock.
        nowUtc = await LockAndRereadOrderAsync(db, existing, nowUtc, ct).ConfigureAwait(false);
        external = WithStoredCustomerData(existing, external);
        persistedItems = await LoadPersistedItemSnapshotsAsync(db, existing.Id, ct).ConfigureAwait(false);

        // Another caller may have moved the order meanwhile, to this package or away from it, or ended it. What this package
        // says must never be written over the one that followed it.
        var decideAgain = existing.ExternalOrderId != foundAs;
        if (replacement is not null)
        {
            replacement = existing.InternalStatus is OrderStatus.Delivered or OrderStatus.Cancelled or OrderStatus.Failed
                ? null
                : TrendyolGoReplacedPackages.Compare(existing.RawPayloadJson, external.RawPayloadJson);
            decideAgain = replacement is null && existing.ExternalOrderId != external.ExternalOrderId;
        }

        if (existing.Platform == FoodPlatform.Yemeksepeti && existing.ItemsChangedAt is not null)
        {
            // The order as it was placed, delivered once more: products that were taken out since would come back (WAS-375).
            // A change of it comes only as a notice of its own (ApplyItemChangeAsync).
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            db.Entry(existing).State = EntityState.Detached;
            _logger.LogInformation("A changed order was delivered again as it was placed; nothing was written. OrderId={OrderId}", existing.Id);
            return new OrderUpsertResult(false, false, false, true, existing.ExternalOrderId);
        }

        if (decideAgain)
        {
            // It ends, because each round needs another committed change.
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            await tx.DisposeAsync().ConfigureAwait(false);
            db.Entry(existing).State = EntityState.Detached;
            return await IngestPackageAsync(tenantId, db, connection, external, milestonesObservedLive, ct, deferNewOrderAutomation).ConfigureAwait(false);
        }

        if (replacement is null && IsSemanticallyUnchanged(existing, persistedItems, external, newStatus))
        {
            // The committed row already holds what the provider reports: write nothing, as for an unchanged order.
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            db.Entry(existing).State = EntityState.Detached;
            return new OrderUpsertResult(false, false, false, true, existing.ExternalOrderId);
        }

        var oldStatus = existing.InternalStatus;
        var oldTotal = existing.TotalAmount;
        var oldPlatformStatus = existing.PlatformStatus;

        // EN: Provider status can lag behind local operator actions; merge instead of blindly overwriting InternalStatus so a stale New never undoes manual progress.
        // TR: Provider statüsü paneldeki manuel aksiyonların gerisinde kalabilir; InternalStatus'u körlemesine ezmemek için merge ediyoruz; eski New manuel ilerlemeyi geri almasın.
        var mergedStatus = MergeInternalStatusForSync(existing, newStatus);

        existing.InternalStatus = mergedStatus;
        existing.PlatformStatus = external.ExternalStatus;
        existing.CustomerName = external.CustomerName;
        if (replacement is not null)
            MoveToNewPackage(db, existing, external, replacement, newStatus, key, nowUtc);
        else
            SettlePackageStep(existing, newStatus);
        existing.TotalAmount = external.Total;
        existing.DeliveryFee = external.DeliveryFee;
        existing.ServiceFee = external.ServiceFee;
        existing.PaymentMethod = external.PaymentMethod.ToPaymentMethod();
        existing.PaymentStatus = external.PaymentStatus.ToPaymentStatus();
        // WAS-354: the card belongs to the payment method, so it is written with it, also when it is gone.
        existing.MealCardBrand = external.MealCard?.Brand.ToMealCardBrand();
        existing.MealCardForm = external.MealCard?.Form?.ToMealCardForm();
        existing.RawPayloadJson = external.RawPayloadJson;
        // ReceivedAt (first import) is never written here. A provider time the payload lacks keeps the stored one.
        // A new package of the order (WAS-375) states its own opening, not when the customer ordered.
        if (existing.PackageReplacedAt is null)
            existing.CreatedAtPlatform = external.OrderedAtUtc ?? existing.CreatedAtPlatform;
        existing.PlatformModifiedAt = external.ModifiedAtUtc ?? existing.PlatformModifiedAt;
        existing.ExternalOrderCode = external.ExternalOrderCode;
        // WAS-353: a payload without the short code keeps the stored one.
        existing.ShortOrderCode = external.ShortOrderCode ?? existing.ShortOrderCode;
        existing.CustomerPhone = external.CustomerPhone;
        existing.CustomerAddress = external.CustomerAddress;
        SetAddressParts(existing, external.AddressParts);
        existing.CustomerNote = NormalizeCustomerNote(external.CustomerNote);
        existing.CustomerAddressDirections = NormalizeOptionalText(external.CustomerAddressDirections, OrderFieldLimits.AddressDirections);
        existing.CustomerCallCode = NormalizeOptionalText(external.CustomerCallCode, OrderFieldLimits.CallCode);
        // WAS-318: a payload that does not state the mode keeps the stored one; a known mode never becomes unknown.
        existing.FulfillmentMode = external.FulfillmentMode?.ToOrderFulfillmentMode() ?? existing.FulfillmentMode;
        SetCourierArrival(existing, external.CourierArrival);
        // WAS-320: the same for the pickup code and time.
        existing.PickupCode = external.PickupCode ?? existing.PickupCode;
        existing.PickupAt = external.PickupAtUtc ?? existing.PickupAt;
        // The same for the pre-order flag, the planned times, the door code, the VAT and the discount: only a stated value is written.
        existing.IsPreOrder = external.IsPreOrder ?? existing.IsPreOrder;
        existing.ExpectedDeliveryAt = external.ExpectedDeliveryAtUtc ?? existing.ExpectedDeliveryAt;
        existing.CourierPickupAt = external.CourierPickupAtUtc ?? existing.CourierPickupAt;
        existing.CustomerDoorCode = external.CustomerDoorCode ?? existing.CustomerDoorCode;
        existing.VatAmount = external.VatAmount ?? existing.VatAmount;
        existing.DiscountAmount = external.DiscountAmount ?? existing.DiscountAmount;
        existing.UpdatedAt = nowUtc;

        ApplyStatusTransitionTimestamps(
            existing,
            oldStatus,
            mergedStatus,
            nowUtc,
            milestonesObservedLive);
        WithdrawAssumedDelivery(existing, oldStatus, mergedStatus);
        ApplyProviderCancellation(existing, oldStatus, mergedStatus, external.ExternalStatus, external.ProviderCancellationReasonCode);
        var lateAcceptance = IsLateAcceptance(existing, milestonesObservedLive);
        await ApplyTransitionAutomationAsync(tenantId, db, existing, oldStatus, mergedStatus, lateAcceptance, ct).ConfigureAwait(false);
        if (replacement is not null)
            existing.ChangedReceiptDue = await OwesChangedReceiptAsync(db, existing, milestonesObservedLive, ct).ConfigureAwait(false);

        await ReplaceItemsAsync(db, existing.Id, external.Items, nowUtc, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (mergedStatus != oldStatus)
            await DeliveryRecords.FollowOrderAsync(db, existing.Id, mergedStatus, DeliveryActor.Platform, nowUtc, ct).ConfigureAwait(false);
        var changeVersion = await OrderChangeVersions.NextAsync(db, existing.Id, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        await TenantChangePublisher.PublishAsync(_notifier, tenantId, new OrderChanged(existing.Id, changeVersion), _logger)
            .ConfigureAwait(false);

        if (!lateAcceptance)
        {
            await TryCreateReceiptIfProviderAcceptedAsync(
                tenantId,
                existing.Id,
                oldStatus,
                mergedStatus,
                ct).ConfigureAwait(false);
        }

        if (existing.ChangedReceiptDue)
            await TryCreateChangedReceiptAsync(tenantId, existing.Id, ct).ConfigureAwait(false);

        _logger.LogDebug(
            "Updated order {ExternalOrderId}. Status {OldStatus} -> {MergedStatus} (external mapped {ExternalMappedStatus}), Total {OldTotal} -> {NewTotal}, PlatformStatus {OldPlatformStatus} -> {NewPlatformStatus}",
            existing.ExternalOrderId,
            oldStatus,
            mergedStatus,
            newStatus,
            oldTotal,
            existing.TotalAmount,
            oldPlatformStatus,
            existing.PlatformStatus);

        return new OrderUpsertResult(false, true, false, false, existing.ExternalOrderId);
    }

    /// <summary>Replaces the order's lines inside the caller's transaction; the new ones are saved with its other changes.</summary>
    private static async Task ReplaceItemsAsync(
        TenantDbContext db, Guid orderId, IEnumerable<ExternalOrderItemDto> items, DateTime nowUtc, CancellationToken ct)
    {
        await db.OrderItemOptions
            .Where(o => db.OrderItems
                .Where(i => i.OrderId == orderId)
                .Select(i => i.Id)
                .Contains(o.OrderItemId))
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);

        await db.OrderItems
            .Where(i => i.OrderId == orderId)
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);

        // Items and options keep the provider's list order (Sequence), as on insert.
        var itemSequence = 0;
        foreach (var itemDto in items)
        {
            var item = new OrderItem
            {
                OrderId = orderId,
                ProductName = itemDto.ProductName,
                Quantity = itemDto.Quantity,
                UnitPrice = itemDto.UnitPrice,
                TotalPrice = itemDto.TotalPrice,
                Notes = itemDto.Notes,
                UnavailabilityHandling = itemDto.UnavailabilityHandling?.ToOrderItemUnavailabilityHandling(),
                Sequence = itemSequence++,
                CreatedAt = nowUtc,
                UpdatedAt = nowUtc
            };

            var optionSequence = 0;
            foreach (var opt in itemDto.Options)
            {
                item.Options.Add(new OrderItemOption
                {
                    Name = opt.Name,
                    Price = opt.Price,
                    Sequence = optionSequence++,
                    CreatedAt = nowUtc,
                    UpdatedAt = nowUtc
                });
            }

            db.OrderItems.Add(item);
        }
    }

    /// <summary>
    /// Applies Yemeksepeti's notice that products were taken out of an order (WAS-375): its lines and amounts become those of
    /// the updated order in the notice, and what is gone is kept. The order's row, number, times and status stay, and so does
    /// everything of it that a change of products does not touch.
    /// <list type="bullet">
    /// <item>Decided under the row lock, so a repeated notice changes nothing. One that would bring back a product that is
    /// already out is older than what Wasla has, and is not applied. Neither is one for a cancelled order.</item>
    /// <item>A notice without an order that can be read still says that the products are out. They are taken out of the lines,
    /// and the order says that its amounts are not known (<see cref="OrderItemRemovalState.AmountsUnknown"/>). Without an open
    /// request nobody knows which products it means, and nothing is written.</item>
    /// <item>An open request ends once the products it asked for are out. A notice about another change leaves it open for the
    /// ones the order still has.</item>
    /// </list>
    /// False when nothing was written.
    /// </summary>
    internal async Task<bool> ApplyItemChangeAsync(Guid tenantId, TenantDbContext db, Guid orderId, string? updatedOrderJson, CancellationToken ct)
    {
        var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == orderId, ct).ConfigureAwait(false);
        if (order is null)
            return false;

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var nowUtc = await LockAndRereadOrderAsync(db, order, DateTime.UtcNow, ct).ConfigureAwait(false);
        var change = ItemChangeOf(order, updatedOrderJson, out var amountsAreKnown, out var ignoredBecause);
        if (change is null)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            db.Entry(order).State = EntityState.Detached;
            _logger.LogInformation("A notice that products were taken out changed nothing: {Reason}. OrderId={OrderId}, Status={Status}", ignoredBecause, orderId, order.InternalStatus);
            return false;
        }

        // The amounts of a change without any were missing until now, so this is news for the kitchen and the courier too.
        var isNews = change.ChangesTheProducts || order.ItemRemovalState == OrderItemRemovalState.AmountsUnknown;
        if (isNews)
            RecordChangedItems(order, change.Replacement, nowUtc, StillAskedFor(order, change));
        order.RawPayloadJson = change.Order.RawPayloadJson;
        if (amountsAreKnown)
        {
            order.TotalAmount = change.Order.Total;
            order.DeliveryFee = change.Order.DeliveryFee;
            order.VatAmount = change.Order.VatAmount;
            order.DiscountAmount = change.Order.DiscountAmount;
        }
        else
        {
            order.ItemRemovalState = OrderItemRemovalState.AmountsUnknown;
        }

        order.UpdatedAt = nowUtc;
        if (isNews)
            order.ChangedReceiptDue = await OwesChangedReceiptAsync(db, order, observedLive: true, ct).ConfigureAwait(false);
        await ReplaceItemsAsync(db, orderId, change.Order.Items, nowUtc, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var changeVersion = await OrderChangeVersions.NextAsync(db, orderId, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        await TenantChangePublisher.PublishAsync(_notifier, tenantId, new OrderChanged(orderId, changeVersion), _logger).ConfigureAwait(false);

        if (order.ChangedReceiptDue)
            await TryCreateChangedReceiptAsync(tenantId, orderId, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// The products of an open request that the changed order still has, at their new places. A request that has ended, a
    /// refused one for example, asks for nothing any more: the change is what the screens show then.
    /// </summary>
    private static List<OrderItemRemovalLine> StillAskedFor(Order order, YemeksepetiChangedOrder change)
    {
        var still = new List<OrderItemRemovalLine>();
        if (!OrderItemRemovals.IsOpen(order.ItemRemovalState))
            return still;

        foreach (var asked in OrderItemRemovals.Read<OrderItemRemovalLine>(order.ItemRemovalRequestJson))
        {
            if (asked.Line < 0 || asked.Line >= change.Replacement.LineMap.Count || change.Replacement.LineMap[asked.Line] is not { IsLeft: true } place)
                continue;
            var now = change.Order.Items.ElementAt(place.Line).Quantity;
            var toRemove = now - (asked.Of - asked.Quantity);
            if (toRemove > 0)
                still.Add(new OrderItemRemovalLine(place.Line, asked.ProductName, toRemove, now));
        }

        return still;
    }

    /// <summary>What the notice makes of the locked order, or null with the reason why nothing.</summary>
    private YemeksepetiChangedOrder? ItemChangeOf(Order order, string? updatedOrderJson, out bool amountsAreKnown, out string? ignoredBecause)
    {
        amountsAreKnown = false;
        ignoredBecause = "the order is cancelled";
        if (order.InternalStatus is OrderStatus.Cancelled or OrderStatus.Failed)
            return null;

        if (YemeksepetiChangedOrder.Read(order.StoreId, order.ExternalOrderId, order.RawPayloadJson, updatedOrderJson, out var problem) is { } change)
        {
            amountsAreKnown = true;
            var gone = OrderItemRemovals.Read<OrderRemovedItem>(order.RemovedItemsJson);
            if (change.Added.Any(added => gone.Any(g => g.ProductName == added.ProductName && g.UnitPrice == added.UnitPrice)))
            {
                ignoredBecause = "it is older than the order";
                return null;
            }

            ignoredBecause = "the order is already like this";
            return change.IsKnown && order.ItemRemovalState != OrderItemRemovalState.AmountsUnknown ? null : change;
        }

        // Only a request without a known result can be what the notice is about. After a refusal it may be about anything.
        var asked = OrderItemRemovals.IsOpen(order.ItemRemovalState)
            ? YemeksepetiChangedOrder.Without(order.StoreId, order.RawPayloadJson, OrderItemRemovals.Read<OrderItemRemovalLine>(order.ItemRemovalRequestJson))
            : null;
        _logger.LogWarning(
            "Yemeksepeti reported that products were taken out, without an order that can be read. OrderId={OrderId}, Problem={Problem}, IsApplied={IsApplied}",
            order.Id,
            problem,
            asked is not null);
        ignoredBecause = "it has no order that can be read, and no request is open";
        return asked;
    }

    /// <summary>
    /// Applies Yemeksepeti's notice that it did not take the products out (WAS-375). After one request that is a refusal: the
    /// order is unchanged. After a repeated one it may be the answer to either, and the other one may have worked, so the
    /// result stays unknown. Without a request that waits for a notice it changes nothing. False when nothing was written.
    /// </summary>
    internal async Task<bool> RefuseItemChangeAsync(Guid tenantId, TenantDbContext db, Guid orderId, CancellationToken ct)
    {
        var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == orderId, ct).ConfigureAwait(false);
        if (order is null)
            return false;

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var nowUtc = await LockAndRereadOrderAsync(db, order, DateTime.UtcNow, ct).ConfigureAwait(false);
        if (order.ItemRemovalState is not (OrderItemRemovalState.Calling or OrderItemRemovalState.Checking))
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            db.Entry(order).State = EntityState.Detached;
            return false;
        }

        order.ItemRemovalState = order.ItemRemovalState == OrderItemRemovalState.Calling ? OrderItemRemovalState.Refused : OrderItemRemovalState.Unconfirmed;
        order.UpdatedAt = nowUtc;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var changeVersion = await OrderChangeVersions.NextAsync(db, orderId, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        await TenantChangePublisher.PublishAsync(_notifier, tenantId, new OrderChanged(orderId, changeVersion), _logger).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Applies a status-only observation: the provider reports that an order it already sent reached a status, without
    /// the order itself. It never creates an order (an unknown order is left to the full observation that polling
    /// fetches), never replaces items and never touches customer, money or time fields. The status goes through the
    /// same row lock, merge (stale and terminal rules), milestones, change version, notification and provider-accepted
    /// receipt as a full observation; the provider status text is stored only when the merge moves the order on.
    /// </summary>
    /// <remarks>
    /// No production caller yet. The adapter that turns a provider event into <paramref name="observation"/> must use
    /// a verified provider contract; this method does not interpret provider event names (WAS-18, WAS-175).
    /// </remarks>
    internal async Task<OrderUpsertResult> ApplyStatusObservationAsync(
        Guid tenantId,
        TenantDbContext db,
        PlatformConnection connection,
        OrderStatusObservation observation,
        bool milestonesObservedLive,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(observation.ExternalOrderId) || observation.Platform != connection.Platform)
        {
            _logger.LogWarning(
                "Status observation refused: it has no order id or another platform than its connection. TenantId={TenantId}, ConnectionId={ConnectionId}, Platform={Platform}, ObservationPlatform={ObservationPlatform}",
                tenantId,
                connection.Id,
                connection.Platform,
                observation.Platform);
            return new OrderUpsertResult(false, false, true, false, null);
        }

        var key = IdempotencyKey(observation.Platform, observation.ExternalOrderId);
        var existing = await FindByKeyAsync(db, key, ct).ConfigureAwait(false);
        if (existing is null)
        {
            _logger.LogInformation(
                "Status observation for an order Wasla has not stored was not applied; polling imports the full order. TenantId={TenantId}, ConnectionId={ConnectionId}, Platform={Platform}, ExternalOrderId={ExternalOrderId}, ObservedStatus={ObservedStatus}",
                tenantId,
                connection.Id,
                observation.Platform,
                observation.ExternalOrderId,
                observation.Status);
            return new OrderUpsertResult(false, false, true, false, observation.ExternalOrderId);
        }

        if (MergeInternalStatusForSync(existing, observation.Status) == existing.InternalStatus)
        {
            db.Entry(existing).State = EntityState.Detached;
            return new OrderUpsertResult(false, false, false, true, existing.ExternalOrderId);
        }

        var foundAs = existing.ExternalOrderId;
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var nowUtc = await LockAndRereadOrderAsync(db, existing, DateTime.UtcNow, ct).ConfigureAwait(false);

        var oldStatus = existing.InternalStatus;
        var mergedStatus = MergeInternalStatusForSync(existing, observation.Status);
        if (mergedStatus == oldStatus || existing.ExternalOrderId != foundAs)
        {
            // A writer committed this status or a later one meanwhile, or moved the order to a new package (WAS-375), of
            // which this observation says nothing: nothing to apply.
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            db.Entry(existing).State = EntityState.Detached;
            return new OrderUpsertResult(false, false, false, true, existing.ExternalOrderId);
        }

        existing.InternalStatus = mergedStatus;
        if (!string.IsNullOrWhiteSpace(observation.PlatformStatus))
            existing.PlatformStatus = observation.PlatformStatus;
        existing.UpdatedAt = nowUtc;
        ApplyStatusTransitionTimestamps(existing, oldStatus, mergedStatus, nowUtc, milestonesObservedLive);
        WithdrawAssumedDelivery(existing, oldStatus, mergedStatus);
        ApplyProviderCancellation(existing, oldStatus, mergedStatus, observation.PlatformStatus, observation.CancellationReasonCode);
        var lateAcceptance = IsLateAcceptance(existing, milestonesObservedLive);
        await ApplyTransitionAutomationAsync(tenantId, db, existing, oldStatus, mergedStatus, lateAcceptance, ct).ConfigureAwait(false);

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (mergedStatus != oldStatus)
            await DeliveryRecords.FollowOrderAsync(db, existing.Id, mergedStatus, DeliveryActor.Platform, nowUtc, ct).ConfigureAwait(false);
        var changeVersion = await OrderChangeVersions.NextAsync(db, existing.Id, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        await TenantChangePublisher.PublishAsync(_notifier, tenantId, new OrderChanged(existing.Id, changeVersion), _logger)
            .ConfigureAwait(false);

        if (!lateAcceptance)
            await TryCreateReceiptIfProviderAcceptedAsync(tenantId, existing.Id, oldStatus, mergedStatus, ct).ConfigureAwait(false);

        _logger.LogDebug(
            "Applied status observation to order {ExternalOrderId}. Status {OldStatus} -> {MergedStatus} (observed {ObservedStatus})",
            existing.ExternalOrderId,
            oldStatus,
            mergedStatus,
            observation.Status);

        return new OrderUpsertResult(false, true, false, false, existing.ExternalOrderId);
    }

    /// <summary>
    /// Applies a platform's notice about its courier at the restaurant (WAS-376): it changes what is said about the courier
    /// and nothing else of the order. Only for an order the platform's courier collects that has not left yet, decided
    /// under the row lock, so a late or repeated notice brings nothing back after the pickup. False when nothing changed.
    /// </summary>
    /// <param name="occurredAtUtc">When the notice happened, when it says so: an older one does not undo a newer one.</param>
    internal async Task<bool> ApplyCourierNoticeAsync(
        Guid tenantId, TenantDbContext db, Guid orderId, CourierNotice notice, DateTime? occurredAtUtc, CancellationToken ct)
    {
        var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == orderId, ct).ConfigureAwait(false);
        if (order is null || !AwaitsPlatformCourier(order))
            return false;

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var nowUtc = await LockAndRereadOrderAsync(db, order, DateTime.UtcNow, ct).ConfigureAwait(false);
        var state = order.CourierArrivalState;
        var noticeAt = order.CourierWaitingNoticeAt;
        if (AwaitsPlatformCourier(order))
            (state, noticeAt) = AfterCourierNotice(state, noticeAt, notice, PlausibleProviderTime(occurredAtUtc, nowUtc));

        var changed = state != order.CourierArrivalState;
        if (!changed && noticeAt == order.CourierWaitingNoticeAt)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            db.Entry(order).State = EntityState.Detached;
            return false;
        }

        order.CourierArrivalState = state;
        order.CourierWaitingNoticeAt = noticeAt;
        if (changed)
            (order.CourierArrivalEarliestAt, order.CourierArrivalLatestAt) = (null, null);
        order.UpdatedAt = nowUtc;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var changeVersion = changed ? await OrderChangeVersions.NextAsync(db, order.Id, ct).ConfigureAwait(false) : 0;
        await tx.CommitAsync(ct).ConfigureAwait(false);
        if (changed)
        {
            await TenantChangePublisher.PublishAsync(_notifier, tenantId, new OrderChanged(order.Id, changeVersion), _logger)
                .ConfigureAwait(false);
        }

        return changed;
    }

    private static bool AwaitsPlatformCourier(Order order) =>
        order.FulfillmentMode == OrderFulfillmentMode.PlatformCourier
        && order.InternalStatus is OrderStatus.New or OrderStatus.Preparing or OrderStatus.ReadyForPickup;

    /// <summary>
    /// What a notice leaves behind. A courier that waits is at the restaurant, and no platform says that it left again: the
    /// end of the waiting leaves it there, and so does a waiting that was already over when its notice came.
    /// </summary>
    internal static (OrderCourierArrivalState? State, DateTime? NoticeAt) AfterCourierNotice(
        OrderCourierArrivalState? state, DateTime? newestAt, CourierNotice notice, DateTime? occurredAtUtc)
    {
        var late = occurredAtUtc < newestAt;
        var noticeAt = late ? newestAt : occurredAtUtc ?? newestAt;
        return notice switch
        {
            CourierNotice.Arrived => (state == OrderCourierArrivalState.Waiting ? state : OrderCourierArrivalState.AtRestaurant, newestAt),
            CourierNotice.WaitingStarted when !late => (OrderCourierArrivalState.Waiting, noticeAt),
            CourierNotice.WaitingStarted => (state == OrderCourierArrivalState.Waiting ? state : OrderCourierArrivalState.AtRestaurant, noticeAt),
            CourierNotice.WaitingEnded when !late && state == OrderCourierArrivalState.Waiting => (OrderCourierArrivalState.AtRestaurant, noticeAt),
            _ => (state, noticeAt)
        };
    }

    /// <summary>SHA-256 of <c>"{Platform}:{ExternalOrderId}"</c>, Base64: the order's idempotency key in its tenant.</summary>
    internal static string IdempotencyKey(FoodPlatform platform, string externalOrderId) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes($"{platform}:{externalOrderId}")));

    /// <summary>
    /// Inside the caller's transaction: locks the order row with the <c>UpdatedAt</c> write the update makes anyway, then
    /// reads the row again, so the comparison and the merge start from what is committed and nothing changes it before
    /// the commit (WAS-123). The lock write never moves <c>UpdatedAt</c> back past a writer that committed during the
    /// wait. Returns the time to apply the change at: now, after any wait for the lock, and never before the order's
    /// last committed change.
    /// </summary>
    private static async Task<DateTime> LockAndRereadOrderAsync(TenantDbContext db, Order existing, DateTime nowUtc, CancellationToken ct)
    {
        await db.Orders
            .Where(o => o.Id == existing.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.UpdatedAt, o => o.UpdatedAt > nowUtc ? o.UpdatedAt : nowUtc), ct)
            .ConfigureAwait(false);
        await db.Entry(existing).ReloadAsync(ct).ConfigureAwait(false);

        var appliedAt = DateTime.UtcNow;
        return appliedAt < existing.UpdatedAt ? existing.UpdatedAt : appliedAt;
    }

    /// <summary>
    /// Which part of a full observation contradicts the tenant connection it was fetched for: "platform", "store" or
    /// "supplier"; null when nothing does. Only a value the payload actually reports is compared, with the connection's
    /// configured value (trimmed; exact, except that two all-digit values compare as numbers, so "00123" is 123): an
    /// optional identifier the payload leaves out, or one the connection does not
    /// set, is not a mismatch. A Trendyol GO connection without <c>SupplierId</c> polls with its <c>StoreId</c> as the
    /// supplier id; its supplier is then not compared, its store still is.
    /// </summary>
    /// <remarks>
    /// This guards an order that was fetched with the tenant's own credentials and connection. It does not, and cannot,
    /// decide which tenant a previously unseen webhook event belongs to (WAS-175).
    /// </remarks>
    internal static string? ContradictsConnection(PlatformConnection connection, ExternalOrderDto external)
    {
        if (external.Platform.ToFoodPlatform() != connection.Platform)
            return "platform";
        if (Differs(external.ProviderStoreId, connection.StoreId))
            return "store";
        if (Differs(external.ProviderSupplierId, connection.SupplierId))
            return "supplier";
        return null;

        static bool Differs(string? reported, string? configured) =>
            !string.IsNullOrWhiteSpace(reported)
            && !string.IsNullOrWhiteSpace(configured)
            && !ProviderIdentifier.Same(reported, configured);
    }

    /// <summary>
    /// Gives a new order its Wasla number (WAS-358), inserts its graph (order, items, options) and returns true, or
    /// returns false when the database refused it because an order with the same identity (<c>Platform</c> +
    /// <c>ExternalOrderId</c>, see <see cref="IsOrderIdentityConflict"/>) was committed by a concurrent insert. Every
    /// other failure is thrown, a clash of the Wasla number included.
    /// </summary>
    /// <remarks>
    /// The number and the insert share one transaction of their own, never one the caller opened. The second of two
    /// inserts waits for the first one's number lock (<see cref="OrderNumberAssigner"/>) until that transaction ends, and
    /// SQL Server reports the duplicate key only when the first one committed (a rollback lets the second insert
    /// succeed). So a refused insert means the winner's order is committed and readable. The rollback gives the refused
    /// order's number back; EF Core leaves its graph tracked as Added, and detaching that graph returns the context to
    /// the state it had before the insert, with no transaction open, so the caller can read the winner's order and
    /// update it on the same context.
    /// </remarks>
    internal static async Task<bool> TryInsertNewOrderAsync(TenantDbContext db, Order order, TimeProvider time, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("A new order is inserted in its own transaction, not inside the caller's.");

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await OrderNumberAssigner.AssignAsync(db, order, time, ct).ConfigureAwait(false);
        db.Orders.Add(order);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException ex) when (IsOrderIdentityConflict(ex))
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);

            // Snapshot the graph first: detaching an entity fixes up the navigations it is listed in.
            object[] graph = [order, .. order.Items, .. order.Items.SelectMany(i => i.Options)];
            foreach (var entity in graph)
                db.Entry(entity).State = EntityState.Detached;

            if (db.Database.CurrentTransaction is not null)
                throw new InvalidOperationException("The refused order insert left a transaction open.", ex);

            return false;
        }
    }

    /// <summary>The order indexes that make <c>Platform</c> + <c>ExternalOrderId</c> one order per tenant database.</summary>
    private static readonly string[] OrderIdentityIndexes = ["IX_Orders_IdempotencyKey", "IX_Orders_Platform_ExternalOrderId"];

    /// <summary>
    /// True only for a duplicate key on one of the order identity indexes: SQL Server error 2601 or 2627 naming
    /// <c>IX_Orders_IdempotencyKey</c> or <c>IX_Orders_Platform_ExternalOrderId</c>, or SQLite's unique-constraint message
    /// for the same columns. Any other duplicate key, constraint or database error is not a concurrent insert of this
    /// order and must fail the caller.
    /// </summary>
    internal static bool IsOrderIdentityConflict(DbUpdateException exception)
    {
        for (Exception? current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is SqlException sql)
            {
                return sql.Number is 2601 or 2627
                    && OrderIdentityIndexes.Any(index => sql.Errors[0].Message.Contains($"'{index}'", StringComparison.Ordinal));
            }

            // SQLite (unit tests only; Infrastructure does not reference its provider).
            if (current.Message.Contains("UNIQUE constraint failed: Orders.IdempotencyKey", StringComparison.Ordinal)
                || current.Message.Contains("UNIQUE constraint failed: Orders.Platform, Orders.ExternalOrderId", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    /// SQL Server errors that refuse the values of one order: NULL (515), a constraint (547), a duplicate key (2601, 2627),
    /// a text too long for its column (2628, 8152), and a number or date outside its column's range or not convertible to
    /// its type (220, 241, 242, 245, 8114, 8115).
    /// </summary>
    private static readonly int[] RefusedValueErrors = [220, 241, 242, 245, 515, 547, 2601, 2627, 2628, 8114, 8115, 8152];

    /// <summary>
    /// Why the database refuses this order whenever it is saved, as a text without any of its values: the SQL Server error
    /// number, or the exception type when the driver already rejected a value (an amount too large for its column). Null
    /// for every failure that is not about the order's values (a timeout, a deadlock, a lost connection, a row that
    /// another writer removed, an unknown error): the next order would meet it too.
    /// </summary>
    internal static string? RefusedValueReason(DbUpdateException exception) => exception switch
    {
        DbUpdateConcurrencyException => null,
        { InnerException: SqlException sql } => RefusedValueErrors.Contains(sql.Number) ? $"SQL error {sql.Number}" : null,
        { InnerException: ArgumentException or OverflowException } => exception.InnerException.GetType().Name,
        _ => null
    };

    private async Task TryCreateReceiptIfProviderAcceptedAsync(
        Guid tenantId,
        Guid orderId,
        OrderStatus? oldStatus,
        OrderStatus newStatus,
        CancellationToken ct)
    {
        if (!ShouldCreateReceiptForAcceptedProviderStatus(oldStatus, newStatus))
            return;

        try
        {
            await _receiptCreation.TryCreateOnOrderAcceptedAsync(tenantId, orderId, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Receipt creation after provider-accepted order failed but sync continued. TenantId={TenantId}, OrderId={OrderId}",
                tenantId,
                orderId);
        }
    }

    private async Task TryCreateChangedReceiptAsync(Guid tenantId, Guid orderId, CancellationToken ct)
    {
        try
        {
            await _receiptCreation.TryCreateOnItemsChangedAsync(tenantId, orderId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Receipt creation after products were taken out failed but sync continued. TenantId={TenantId}, OrderId={OrderId}",
                tenantId,
                orderId);
        }
    }

    /// <summary>
    /// The stored order with this platform id. In two reads, the id from the key's index and then the row, because an order's
    /// key can change (<see cref="MoveToNewPackage"/>): one read holds the index entry while it waits for the row, the move
    /// holds the row while it waits for the index entry, and SQL Server then ends one of them or of those that wait behind.
    /// </summary>
    /// <remarks>
    /// SQL Server decides both times whether the key fits, by its own rules (it ignores case); C# would disagree with it. The
    /// second read goes by the primary key and checks the key on the row.
    /// </remarks>
    private static async Task<Order?> FindByKeyAsync(TenantDbContext db, string key, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= MaxLookupAttempts; attempt++)
        {
            var id = await db.Orders.Where(o => o.IdempotencyKey == key).Select(o => (Guid?)o.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (id is null)
                return null;

            var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == id && o.IdempotencyKey == key, ct).ConfigureAwait(false);
            if (order is not null)
            {
                // A copy this context already had keeps its old values, from before the order moved.
                if (order.IdempotencyKey != key)
                    await db.Entry(order).ReloadAsync(ct).ConfigureAwait(false);
                return order;
            }

            // It moved to another package between the two reads: the key belongs to nobody now, or to another order.
        }

        return await db.Orders.FirstOrDefaultAsync(o => o.IdempotencyKey == key, ct).ConfigureAwait(false);
    }

    /// <summary>How often the order of a package is looked up again after SQL Server chose the lookup as a deadlock victim.</summary>
    private const int MaxLookupAttempts = 3;

    /// <summary>
    /// The stored order of a package: the one with its id, or the one whose package it replaces (WAS-375: the platform takes
    /// products out of an order by closing its package and opening a new one for the rest). <c>IsEarlierPackage</c>: an order
    /// had this package before, so it says nothing any more and never becomes an order again. An order's id can change, and
    /// a lookup by it that meets that write can be a deadlock victim (1205); nothing is written yet, so it is read again.
    /// </summary>
    private async Task<(Order? Existing, PackageReplacement? Replacement, bool IsEarlierPackage)> FindOrderOfAsync(
        TenantDbContext db, PlatformConnection connection, ExternalOrderDto external, string key, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var existing = await FindByKeyAsync(db, key, ct).ConfigureAwait(false);
                if (existing is not null || external.IsReplacedPackage || external.ProviderOrderNumber is null)
                    return (existing, null, false);
                if (await db.OrderPreviousPackages.AnyAsync(p => p.Platform == connection.Platform && p.ExternalOrderId == external.ExternalOrderId, ct).ConfigureAwait(false))
                    return (null, null, true);
                return await FindReplacedAsync(db, connection, external, ct).ConfigureAwait(false) is { } replaced
                    ? (replaced.Order, replaced.Replacement, false)
                    : (null, null, false);
            }
            catch (Exception ex) when (attempt < MaxLookupAttempts && (ex as SqlException ?? ex.InnerException as SqlException)?.Number == 1205)
            {
                _logger.LogInformation("The order of a package is looked up again after a deadlock. ExternalOrderId={ExternalOrderId}, Attempt={Attempt}", external.ExternalOrderId, attempt);
            }
        }
    }

    /// <summary>
    /// WAS-375: the order whose package the platform replaced with this one, or null when it is an order of its own. Asked
    /// only for a package Wasla does not know. The order number finds the candidates; what decides is that every unit of the
    /// new package is one of the order's own (<see cref="TrendyolGoReplacedPackages"/>), because no unit is in two open
    /// packages. An order that ended never takes a new package. One that has left the kitchen takes it only when its old
    /// package is known to be closed.
    /// </summary>
    private async Task<(Order Order, PackageReplacement Replacement)?> FindReplacedAsync(
        TenantDbContext db, PlatformConnection connection, ExternalOrderDto external, CancellationToken ct)
    {
        if (external.ProviderOrderNumber is not { } number)
            return null;

        var platform = external.Platform.ToFoodPlatform();
        var candidates = await db.Orders
            .Where(o => o.Platform == platform
                && o.ExternalOrderCode == number
                && o.StoreId == connection.StoreId
                && (o.InternalStatus == OrderStatus.New || o.InternalStatus == OrderStatus.Preparing || o.InternalStatus == OrderStatus.ReadyForPickup
                    || o.InternalStatus == OrderStatus.OnTheWay && o.PackageClosedAt != null))
            .OrderByDescending(o => o.ReceivedAt)
            .Take(5)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        (Order, PackageReplacement)? found = null;
        foreach (var candidate in candidates)
        {
            if (found is null && TrendyolGoReplacedPackages.Compare(candidate.RawPayloadJson, external.RawPayloadJson) is { } replacement)
                found = (candidate, replacement);
            else
                db.Entry(candidate).State = EntityState.Detached;
        }

        if (found is null && candidates.Count > 0)
        {
            _logger.LogWarning(
                "A package has the order number of an open order, but not a part of its products; it is stored as an order of its own. Platform={Platform}, ExternalOrderId={ExternalOrderId}, OrderId={OrderId}",
                platform,
                external.ExternalOrderId,
                candidates[0].Id);
        }

        return found;
    }

    /// <summary>
    /// The platform closed the order's package because products were taken out. That is no cancellation: the order stays as it
    /// is and waits for the package that goes on with the rest.
    /// </summary>
    private async Task<OrderUpsertResult> NoteClosedPackageAsync(TenantDbContext db, Order order, DateTime nowUtc, CancellationToken ct)
    {
        db.Entry(order).State = EntityState.Detached;
        await db.Orders
            .Where(o => o.Id == order.Id
                && o.ExternalOrderId == order.ExternalOrderId
                && o.PackageClosedAt == null
                && o.InternalStatus != OrderStatus.Delivered && o.InternalStatus != OrderStatus.Cancelled && o.InternalStatus != OrderStatus.Failed)
            .ExecuteUpdateAsync(set => set.SetProperty(o => o.PackageClosedAt, (DateTime?)nowUtc), ct)
            .ConfigureAwait(false);
        return new OrderUpsertResult(false, false, false, true, order.ExternalOrderId);
    }

    /// <summary>
    /// Moves the order to its new package, inside the update transaction and before the update itself: the old id is kept in
    /// <see cref="OrderPreviousPackage"/>, what is gone is added to the order's list, and the platform is owed what the
    /// restaurant had already done, because the new package starts as a new order there. A request for it ends, whatever its
    /// answer was. The order's own identity, number, time and status stay.
    /// </summary>
    private void MoveToNewPackage(
        TenantDbContext db, Order order, ExternalOrderDto external, PackageReplacement replacement, OrderStatus newStatus, string key, DateTime nowUtc)
    {
        db.OrderPreviousPackages.Add(new OrderPreviousPackage
        {
            Platform = order.Platform,
            ExternalOrderId = order.ExternalOrderId,
            OrderId = order.Id,
            PreparationMinutes = TrendyolGoReplacedPackages.PreparationMinutes(order.RawPayloadJson),
            ReplacedAt = nowUtc
        });
        _logger.LogInformation(
            "Order moved to its new package: products were taken out. OrderId={OrderId}, Platform={Platform}, PreviousExternalOrderId={PreviousExternalOrderId}, ExternalOrderId={ExternalOrderId}, Status={Status}",
            order.Id,
            order.Platform,
            order.ExternalOrderId,
            external.ExternalOrderId,
            order.InternalStatus);

        order.ExternalOrderId = external.ExternalOrderId;
        order.IdempotencyKey = key;
        order.PackageReplacedAt = nowUtc;
        order.PackageClosedAt = null;
        RecordChangedItems(order, replacement, nowUtc);

        // Calls whose result was unknown were about the old package.
        order.ProviderCallTarget = null;
        order.ProviderCallStartedAt = null;
        if (order.AutoApproveState is OrderAutoApproveState.Calling or OrderAutoApproveState.Unconfirmed)
        {
            order.AutoApproveState = null;
            order.AutoApproveCallStartedAt = null;
        }

        order.PackageStepTries = 0;
        order.PackageStepTriedAt = null;
        order.PackageStepDue = order.InternalStatus is OrderStatus.Preparing or OrderStatus.ReadyForPickup ? OwedStep(order.InternalStatus, newStatus) : null;
    }

    /// <summary>
    /// Adds what is gone to the order's list, before its new lines and total are written, and ends an open request: whatever
    /// its answer was, the platform has shown the result. With <paramref name="stillAskedFor"/> the request stays as it is
    /// for those products.
    /// </summary>
    private static void RecordChangedItems(Order order, PackageReplacement replacement, DateTime nowUtc, IReadOnlyCollection<OrderItemRemovalLine>? stillAskedFor = null)
    {
        order.RemovedItemsJson = OrderItemRemovals.Write(WithEarlierRemovals(OrderItemRemovals.Read<OrderRemovedItem>(order.RemovedItemsJson), replacement));
        order.ItemsChangedAt = nowUtc;
        order.TotalBeforeItemsChanged ??= order.TotalAmount;

        if (stillAskedFor is { Count: > 0 })
        {
            order.ItemRemovalRequestJson = OrderItemRemovals.Write(stillAskedFor);
            return;
        }

        order.ItemRemovalState = null;
        order.ItemRemovalRequestedAt = null;
        order.ItemRemovalSentAt = null;
        order.ItemRemovalRequestJson = null;
    }

    /// <summary>What the platform has not been told yet of an order that is at <paramref name="status"/> in Wasla.</summary>
    private static OrderStatus? OwedStep(OrderStatus status, OrderStatus onThePlatform) => (status, onThePlatform) switch
    {
        (OrderStatus.Preparing or OrderStatus.ReadyForPickup, OrderStatus.New) => OrderStatus.Preparing,
        (OrderStatus.ReadyForPickup, OrderStatus.Preparing) => OrderStatus.ReadyForPickup,
        _ => null
    };

    /// <summary>A step that the platform's own status shows as done is owed no longer; the one after it may be.</summary>
    private static void SettlePackageStep(Order order, OrderStatus onThePlatform)
    {
        if (order.PackageStepDue is not { } due)
            return;

        var owed = OwedStep(order.InternalStatus, onThePlatform);
        // An accept that was reported a moment ago is not owed again because of an older reading.
        if (owed == due || due == OrderStatus.ReadyForPickup && owed == OrderStatus.Preparing)
            return;

        order.PackageStepDue = owed;
        order.PackageStepTries = 0;
        order.PackageStepTriedAt = null;
    }

    /// <summary>The units gone with this package after those that went before it, whose places are moved to the new lines.</summary>
    internal static IReadOnlyList<OrderRemovedItem> WithEarlierRemovals(IReadOnlyList<OrderRemovedItem> earlier, PackageReplacement replacement)
    {
        var removed = new List<OrderRemovedItem>();
        foreach (var item in earlier)
        {
            // A product that stood after the last line stays there.
            var (line, isLeft) = item.Line < replacement.LineMap.Count
                ? replacement.LineMap[item.Line]
                : (replacement.LineMap.Count(l => l.IsLeft), false);
            removed.Add(item with { Line = line, IsWholeLine = item.IsWholeLine || !isLeft });
        }

        foreach (var item in replacement.Removed)
        {
            // More units of a product that had already lost some are one entry.
            var known = removed.FindIndex(r => r.Line == item.Line && r.IsWholeLine == item.IsWholeLine && r.ProductName == item.ProductName && r.UnitPrice == item.UnitPrice);
            if (known >= 0)
                removed[known] = removed[known] with
                {
                    Quantity = removed[known].Quantity + item.Quantity,
                    Amount = removed[known].Amount is null && item.Amount is null ? null : removed[known].Total + (item.Amount ?? item.UnitPrice * item.Quantity)
                };
            else
                removed.Add(new OrderRemovedItem(item.ProductName, item.Quantity, item.UnitPrice, item.Line, item.IsWholeLine, item.Amount));
        }

        return removed;
    }

    /// <summary>
    /// Whether the change owes a new receipt (owner, 2026-12-27): automatic receipts are on, the kitchen still has the order,
    /// and it already has a receipt, which now shows products that are gone. A change found after a gap prints nothing late
    /// (WAS-345). An order without a receipt gets its first one with the new content.
    /// </summary>
    private async Task<bool> OwesChangedReceiptAsync(TenantDbContext db, Order order, bool observedLive, CancellationToken ct) =>
        order.InternalStatus is OrderStatus.New or OrderStatus.Preparing or OrderStatus.ReadyForPickup
        && !IsLateAcceptance(order, observedLive)
        && (await TenantOperationalModes.ReadAutomationStatusAsync(db, ct).ConfigureAwait(false)).AutoReceipt == AutomationState.Active
        && await db.PrintJobs
            .AnyAsync(j => j.OrderId == order.Id && j.Type == PrintJobType.Receipt && j.Status != PrintJobStatus.Cancelled, ct)
            .ConfigureAwait(false);

    /// <summary>Most orders one recovery pass handles for each kind of pending work; the rest wait for the next pass.</summary>
    internal const int RecoveryBatchSize = 50;

    /// <summary>
    /// The oldest an order may be for Wasla to approve it or print its first receipt without a person (WAS-345, owner's
    /// decision of 2026-12-25). After a gap in the synchronization, an older order is stored and shown like any other,
    /// and the operator decides. At most the length of a current fetch window
    /// (<see cref="OrderFetchWindowPlanner"/>): an approval that was pending when a longer gap began is then always past
    /// this limit, so the recovery never sends it before backfill has read what happened to the order meanwhile.
    /// </summary>
    internal static readonly TimeSpan AutomationAgeLimit = TimeSpan.FromHours(1);

    /// <summary>
    /// Whether an order is older than <see cref="AutomationAgeLimit"/>. A polled order's age counts from the provider's
    /// order time, or from its import when the provider sent none. A Yemeksepeti order is pushed when the restaurant has
    /// to act on it and may have been placed long before (an advance order), so its age counts from its arrival.
    /// </summary>
    private bool IsTooOldForAutomation(FoodPlatform platform, DateTime? createdAtPlatform, DateTime receivedAt) =>
        IsPastAutomationAgeLimit(platform == FoodPlatform.Yemeksepeti ? receivedAt : createdAtPlatform ?? receivedAt);

    private bool IsPastAutomationAgeLimit(DateTime sinceUtc) =>
        _time.GetUtcNow().UtcDateTime - sinceUtc > AutomationAgeLimit;

    /// <summary>
    /// Whether an acceptance a provider status shows is too late for the automatic receipt: the order is past the age
    /// limit and the acceptance was not seen live, so it may be as old as the order. One seen live has just happened,
    /// for example on the platform's own panel, and the kitchen needs its receipt whatever the order's age.
    /// </summary>
    private bool IsLateAcceptance(Order order, bool milestonesObservedLive) =>
        !milestonesObservedLive && IsTooOldForAutomation(order.Platform, order.CreatedAtPlatform, order.ReceivedAt);

    /// <summary>
    /// WAS-178: decides what a new order still owes, from the settings at its arrival, and stores it on the order before
    /// the insert, so it commits with the order or not at all. An automatic approval is owed only by a New order of a
    /// Live tenant with Auto Approve on; the first automatic receipt only when the tenant is Live with automatic receipts
    /// on and the order is accepted already or will be by that approval. An order that arrives during Setup owes
    /// nothing, so going live later never replays it; nor does one past <see cref="AutomationAgeLimit"/> (WAS-345).
    /// </summary>
    private async Task SetNewOrderAutomationAsync(Guid tenantId, TenantDbContext db, Order order, bool tooOldForAutomation, CancellationToken ct)
    {
        var automation = await TenantOperationalModes.ReadAutomationStatusAsync(db, ct).ConfigureAwait(false);
        var approvalDue = automation.AutoApprove == AutomationState.Active && order.InternalStatus == OrderStatus.New;
        var receiptDue = automation.AutoReceipt == AutomationState.Active
            && (approvalDue || ShouldCreateReceiptForAcceptedProviderStatus(null, order.InternalStatus));

        if (tooOldForAutomation && (approvalDue || receiptDue))
        {
            _logger.LogInformation(
                "New order is too old for automation: no automatic approval or receipt. TenantId={TenantId}, OrderId={OrderId}, ExternalOrderId={ExternalOrderId}, Platform={Platform}, Status={Status}, CreatedAtPlatformUtc={CreatedAtPlatformUtc:O}",
                tenantId,
                order.Id,
                order.ExternalOrderId,
                order.Platform,
                order.InternalStatus,
                order.CreatedAtPlatform);
        }

        order.AutoApproveState = approvalDue && !tooOldForAutomation ? OrderAutoApproveState.Due : null;
        order.FirstReceiptDue = receiptDue && !tooOldForAutomation;
    }

    /// <summary>
    /// WAS-178, inside the transaction that writes a merged status. Leaving New ends any pending automatic approval: a
    /// provider status that shows the order accepted or ended settles an unconfirmed one without another call. An
    /// acceptance owes the first automatic receipt when the tenant is Live with automatic receipts on, written with the
    /// status so a stop after the commit does not lose it. A <paramref name="lateAcceptance"/> owes none, and ends one
    /// the order was stored with (WAS-345).
    /// </summary>
    private async Task ApplyTransitionAutomationAsync(
        Guid tenantId,
        TenantDbContext db,
        Order order,
        OrderStatus oldStatus,
        OrderStatus mergedStatus,
        bool lateAcceptance,
        CancellationToken ct)
    {
        if (oldStatus == OrderStatus.New && mergedStatus != OrderStatus.New && order.AutoApproveState is { } pending)
        {
            if (pending == OrderAutoApproveState.Unconfirmed)
            {
                _logger.LogInformation(
                    "Unconfirmed automatic approval settled by the provider's status; no further accept was sent. OrderId={OrderId}, Platform={Platform}, Status={Status}",
                    order.Id,
                    order.Platform,
                    mergedStatus);
            }

            order.AutoApproveState = null;
            order.AutoApproveCallStartedAt = null;
        }

        if (ShouldCreateReceiptForAcceptedProviderStatus(oldStatus, mergedStatus)
            && (await TenantOperationalModes.ReadAutomationStatusAsync(db, ct).ConfigureAwait(false)).AutoReceipt == AutomationState.Active)
        {
            order.FirstReceiptDue = !lateAcceptance;
            if (lateAcceptance)
            {
                _logger.LogInformation(
                    "Order was accepted on the platform during a gap and is too old for an automatic receipt. TenantId={TenantId}, OrderId={OrderId}, Platform={Platform}, CreatedAtPlatformUtc={CreatedAtPlatformUtc:O}",
                    tenantId,
                    order.Id,
                    order.Platform,
                    order.CreatedAtPlatform);
            }
        }
    }

    /// <summary>
    /// WAS-178: runs the new-order automation that a stopped process left stored on its orders, through the same services
    /// the normal flow calls right after the insert or the acceptance, with the same rules. Called after the tenant's
    /// connection passes, so a provider status fetched in this pass has already settled what it could. Unconfirmed
    /// approvals are not read: only a provider status settles them. A failure is logged and left for the next pass;
    /// a stop requested by the host ends the recovery. Work past <see cref="AutomationAgeLimit"/> is ended without a
    /// provider call or a receipt (WAS-345): a Due approval by the order's age, a pending receipt by the time since the
    /// acceptance, or by the order's age when that time is unknown. A Calling approval is still resolved.
    /// </summary>
    /// <param name="ownChannelOnly">
    /// A pass that reads no connection recovers only the restaurant's own channel (WAS-413), whose orders wait for no
    /// provider status; platform orders keep waiting for a pass that reads their connection.
    /// </param>
    internal async Task RecoverPendingAutomationAsync(Guid tenantId, TenantDbContext db, CancellationToken ct, bool ownChannelOnly = false)
    {
        try
        {
            var orders = db.Orders.AsNoTracking();
            if (ownChannelOnly)
                orders = orders.Where(o => o.Platform == FoodPlatform.OwnChannel);

            var approvals = await orders
                .Where(o => o.AutoApproveState == OrderAutoApproveState.Due || o.AutoApproveState == OrderAutoApproveState.Calling)
                .OrderBy(o => o.ReceivedAt)
                .ThenBy(o => o.Id)
                .Select(o => new { o.Id, o.InternalStatus, o.AutoApproveState, o.Platform, o.CreatedAtPlatform, o.ReceivedAt })
                .Take(RecoveryBatchSize)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            foreach (var order in approvals)
            {
                await RecoverOrderAsync(tenantId, order.Id, async () =>
                {
                    if (order.InternalStatus == OrderStatus.New
                        && order.AutoApproveState == OrderAutoApproveState.Due
                        && IsTooOldForAutomation(order.Platform, order.CreatedAtPlatform, order.ReceivedAt))
                        await EndLateApprovalAsync(db, tenantId, order.Id, order.Platform, ct).ConfigureAwait(false);
                    else if (order.InternalStatus == OrderStatus.New)
                        await _autoApprove.ProcessNewlyInsertedOrderAsync(tenantId, order.Id, OrderStatus.New, ct).ConfigureAwait(false);
                    else
                        await EndApprovalOfOrderPastNewAsync(db, order.Id, ct).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
            }

            // A New order's receipt waits for its acceptance, so only accepted or ended orders are read.
            var receipts = await orders
                .Where(o => o.FirstReceiptDue && o.InternalStatus != OrderStatus.New)
                .OrderBy(o => o.ReceivedAt)
                .ThenBy(o => o.Id)
                .Select(o => new { o.Id, o.InternalStatus, o.AcceptedAt, o.Platform, o.CreatedAtPlatform, o.ReceivedAt })
                .Take(RecoveryBatchSize)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            foreach (var order in receipts)
            {
                await RecoverOrderAsync(tenantId, order.Id, async () =>
                {
                    // The receipt the acceptance owed, as the acceptance would have created it. An order that ended or
                    // moved past preparation meanwhile gets no late receipt.
                    var late = order.AcceptedAt is { } acceptedAt
                        ? IsPastAutomationAgeLimit(acceptedAt)
                        : IsTooOldForAutomation(order.Platform, order.CreatedAtPlatform, order.ReceivedAt);
                    if (order.InternalStatus == OrderStatus.Preparing && late)
                        await EndLateReceiptAsync(db, tenantId, order.Id, order.Platform, ct).ConfigureAwait(false);
                    else if (order.InternalStatus == OrderStatus.Preparing)
                        await _receiptCreation.TryCreateOnOrderAcceptedAsync(tenantId, order.Id, ct).ConfigureAwait(false);
                    else
                        await SettleReceiptOfOrderPastPreparationAsync(db, tenantId, order.Id, order.InternalStatus, ct).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
            }

            // WAS-375: the new receipt of a changed order, left by a stop or by an old receipt that was being printed.
            var changed = await orders
                .Where(o => o.ChangedReceiptDue)
                .OrderBy(o => o.ReceivedAt)
                .ThenBy(o => o.Id)
                .Select(o => new { o.Id, o.ItemsChangedAt })
                .Take(RecoveryBatchSize)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            foreach (var order in changed)
            {
                await RecoverOrderAsync(tenantId, order.Id, async () =>
                {
                    if (order.ItemsChangedAt is { } changedAt && !IsPastAutomationAgeLimit(changedAt))
                        await _receiptCreation.TryCreateOnItemsChangedAsync(tenantId, order.Id, ct).ConfigureAwait(false);
                    else
                        await db.Orders
                            .Where(o => o.Id == order.Id && o.ChangedReceiptDue)
                            .ExecuteUpdateAsync(s => s.SetProperty(o => o.ChangedReceiptDue, false), ct)
                            .ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Order automation recovery failed; the next pass tries again. TenantId={TenantId}",
                tenantId);
        }
    }

    private async Task RecoverOrderAsync(Guid tenantId, Guid orderId, Func<Task> recover, CancellationToken ct)
    {
        try
        {
            await recover().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Order automation recovery failed for an order; the next pass tries again. TenantId={TenantId}, OrderId={OrderId}",
                tenantId,
                orderId);
        }
    }

    /// <summary>An order that left New always had its approval state cleared by that write; this repairs one that did not.</summary>
    private static Task<int> EndApprovalOfOrderPastNewAsync(TenantDbContext db, Guid orderId, CancellationToken ct) =>
        db.Orders
            .Where(o => o.Id == orderId && o.InternalStatus != OrderStatus.New && o.AutoApproveState != null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.AutoApproveState, (OrderAutoApproveState?)null)
                .SetProperty(o => o.AutoApproveCallStartedAt, (DateTime?)null), ct);

    /// <summary>
    /// Ends a Due approval past the age limit (WAS-345). The order stays New for the operator. Its pending receipt stays
    /// too, as when the operator decides first: it follows a later acceptance, which applies its own age rule.
    /// </summary>
    private async Task EndLateApprovalAsync(TenantDbContext db, Guid tenantId, Guid orderId, FoodPlatform platform, CancellationToken ct)
    {
        var ended = await db.Orders
            .Where(o => o.Id == orderId && o.AutoApproveState == OrderAutoApproveState.Due)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.AutoApproveState, (OrderAutoApproveState?)null)
                .SetProperty(o => o.AutoApproveCallStartedAt, (DateTime?)null), ct)
            .ConfigureAwait(false);
        if (ended > 0)
        {
            _logger.LogInformation(
                "Pending automatic approval dropped: the order is too old for automation and stays New. TenantId={TenantId}, OrderId={OrderId}, Platform={Platform}",
                tenantId,
                orderId,
                platform);
        }
    }

    /// <summary>Ends the pending first receipt of an acceptance past the age limit (WAS-345); the operator can print it.</summary>
    private async Task EndLateReceiptAsync(TenantDbContext db, Guid tenantId, Guid orderId, FoodPlatform platform, CancellationToken ct)
    {
        var ended = await db.Orders
            .Where(o => o.Id == orderId && o.FirstReceiptDue && o.InternalStatus != OrderStatus.New)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.FirstReceiptDue, false), ct)
            .ConfigureAwait(false);
        if (ended > 0)
        {
            _logger.LogInformation(
                "Pending automatic receipt dropped: the acceptance is too old for automation. TenantId={TenantId}, OrderId={OrderId}, Platform={Platform}",
                tenantId,
                orderId,
                platform);
        }
    }

    private async Task SettleReceiptOfOrderPastPreparationAsync(
        TenantDbContext db,
        Guid tenantId,
        Guid orderId,
        OrderStatus status,
        CancellationToken ct)
    {
        var settled = await db.Orders
            .Where(o => o.Id == orderId && o.FirstReceiptDue && o.InternalStatus != OrderStatus.New && o.InternalStatus != OrderStatus.Preparing)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.FirstReceiptDue, false), ct)
            .ConfigureAwait(false);
        if (settled > 0)
        {
            _logger.LogInformation(
                "Pending automatic receipt dropped: the order is no longer in preparation. TenantId={TenantId}, OrderId={OrderId}, Status={Status}",
                tenantId,
                orderId,
                status);
        }
    }

    private static string? NormalizeCustomerNote(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        const int maxLength = 2000;
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    /// <summary>Trimmed, null when blank, and cut to the column's length.</summary>
    private static string? NormalizeOptionalText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    // Accepting an order starts its preparation (WAS-185): the provider accepted it when a new or inserted order reaches
    // preparation.
    private static bool ShouldCreateReceiptForAcceptedProviderStatus(OrderStatus? oldStatus, OrderStatus newStatus) =>
        IsAcceptance(oldStatus ?? OrderStatus.New, newStatus);

    private static bool IsAcceptance(OrderStatus oldStatus, OrderStatus newStatus) =>
        oldStatus == OrderStatus.New && newStatus == OrderStatus.Preparing;

    /// <summary>Earliest provider time accepted as real; anything before it is a missing value read as zero.</summary>
    internal static readonly DateTime EarliestProviderTimeUtc = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>How far a provider time may lie after Wasla's clock (clock skew) and still be accepted.</summary>
    internal static readonly TimeSpan ProviderClockTolerance = TimeSpan.FromMinutes(5);

    /// <summary>
    /// A provider order time as UTC when it is plausible, otherwise null (WAS-125): before
    /// <see cref="EarliestProviderTimeUtc"/>, or more than <see cref="ProviderClockTolerance"/> after
    /// <paramref name="nowUtc"/>. An unspecified kind is taken as UTC, which is what every client produces.
    /// </summary>
    internal static DateTime? PlausibleProviderTime(DateTime? value, DateTime nowUtc)
    {
        if (value is not { } time)
            return null;

        var utc = time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : DateTime.SpecifyKind(time, DateTimeKind.Utc);
        return utc < EarliestProviderTimeUtc || utc > nowUtc + ProviderClockTolerance ? null : utc;
    }

    /// <summary>
    /// One fetch's orders in the order in which they are stored, and so numbered (WAS-358): oldest first by the
    /// platform's order time, because a provider may list them newest first. Equal times keep the provider's order. An
    /// order without a plausible time comes last, as its order time becomes the moment Wasla stores it.
    /// </summary>
    internal static IEnumerable<ExternalOrderDto> OldestFirst(IEnumerable<ExternalOrderDto> orders, DateTime nowUtc) =>
        orders.OrderBy(o => PlausibleProviderTime(o.OrderedAtUtc, nowUtc) ?? DateTime.MaxValue);

    private ExternalOrderDto WithPlausibleProviderTimes(ExternalOrderDto external, DateTime nowUtc)
    {
        var orderedAt = PlausibleProviderTime(external.OrderedAtUtc, nowUtc);
        var modifiedAt = PlausibleProviderTime(external.ModifiedAtUtc, nowUtc);
        if (orderedAt is null && external.OrderedAtUtc is not null || modifiedAt is null && external.ModifiedAtUtc is not null)
        {
            _logger.LogWarning(
                "Provider order time ignored as implausible. Platform={Platform}, ExternalOrderId={ExternalOrderId}, CreationTimeIgnored={CreationTimeIgnored}, ModificationTimeIgnored={ModificationTimeIgnored}",
                external.Platform,
                external.ExternalOrderId,
                orderedAt is null && external.OrderedAtUtc is not null,
                modifiedAt is null && external.ModifiedAtUtc is not null);
        }

        return external with { OrderedAtUtc = orderedAt, ModifiedAtUtc = modifiedAt };
    }

    /// <param name="connection">
    /// The connection the order was fetched for, as this operation loaded it. Its store identity is recorded on the new
    /// order once (WAS-241); an update of an existing order never writes it.
    /// </param>
    private Order MapToOrderEntity(
        ExternalOrderDto external,
        PlatformConnection connection,
        string idempotencyKey,
        DateTime receivedAtUtc,
        OrderStatus internalStatus,
        DateTime nowUtc,
        bool milestonesObservedLive)
    {
        var order = new Order
        {
            Platform = external.Platform.ToFoodPlatform(),
            ExternalOrderId = external.ExternalOrderId,
            IdempotencyKey = idempotencyKey,
            StoreId = connection.StoreId,
            SupplierId = connection.SupplierId,
            InternalStatus = internalStatus,
            FulfillmentMode = external.FulfillmentMode?.ToOrderFulfillmentMode(),
            PickupCode = external.PickupCode,
            PickupAt = external.PickupAtUtc,
            IsPreOrder = external.IsPreOrder ?? false,
            ExpectedDeliveryAt = external.ExpectedDeliveryAtUtc,
            CourierPickupAt = external.CourierPickupAtUtc,
            PlatformStatus = external.ExternalStatus,
            CustomerName = external.CustomerName,
            TotalAmount = external.Total,
            DeliveryFee = external.DeliveryFee,
            ServiceFee = external.ServiceFee,
            VatAmount = external.VatAmount,
            DiscountAmount = external.DiscountAmount,
            PaymentMethod = external.PaymentMethod.ToPaymentMethod(),
            PaymentStatus = external.PaymentStatus.ToPaymentStatus(),
            MealCardBrand = external.MealCard?.Brand.ToMealCardBrand(),
            MealCardForm = external.MealCard?.Form?.ToMealCardForm(),
            CreatedAtPlatform = external.OrderedAtUtc,
            PlatformModifiedAt = external.ModifiedAtUtc,
            ReceivedAt = receivedAtUtc,
            RawPayloadJson = external.RawPayloadJson,
            ExternalOrderCode = external.ExternalOrderCode,
            ShortOrderCode = external.ShortOrderCode,
            CustomerPhone = external.CustomerPhone,
            CustomerAddress = external.CustomerAddress,
            CustomerNote = NormalizeCustomerNote(external.CustomerNote),
            CustomerAddressDirections = NormalizeOptionalText(external.CustomerAddressDirections, OrderFieldLimits.AddressDirections),
            CustomerCallCode = NormalizeOptionalText(external.CustomerCallCode, OrderFieldLimits.CallCode),
            CustomerDoorCode = external.CustomerDoorCode
        };
        SetAddressParts(order, external.AddressParts);
        SetCourierArrival(order, external.CourierArrival);

        // An order first seen already accepted (Preparing), Delivered or Cancelled gets those times only from a live window.
        ApplyStatusTransitionTimestamps(order, OrderStatus.New, internalStatus, nowUtc, milestonesObservedLive);
        ApplyProviderCancellation(order, OrderStatus.New, internalStatus, external.ExternalStatus, external.ProviderCancellationReasonCode);

        // Sequence keeps the order in which the provider listed the lines and their options; the mapped
        // ExternalOrderDto lists them in that order. Readers order by it (OrderItemOrdering).
        var itemSequence = 0;
        foreach (var itemDto in external.Items)
        {
            var item = new OrderItem
            {
                ProductName = itemDto.ProductName,
                Quantity = itemDto.Quantity,
                UnitPrice = itemDto.UnitPrice,
                TotalPrice = itemDto.TotalPrice,
                Notes = itemDto.Notes,
                UnavailabilityHandling = itemDto.UnavailabilityHandling?.ToOrderItemUnavailabilityHandling(),
                Sequence = itemSequence++,
            };

            var optionSequence = 0;
            foreach (var opt in itemDto.Options)
            {
                item.Options.Add(new OrderItemOption
                {
                    Name = opt.Name,
                    Price = opt.Price,
                    Sequence = optionSequence++
                });
            }

            order.Items.Add(item);
        }

        return order;
    }

    /// <summary>
    /// The observation as it applies to the stored order: without the customer data Wasla removed, or with the Yemeksepeti
    /// note, directions and address stored before WAS-394 changed how they are read.
    /// </summary>
    private static ExternalOrderDto WithStoredCustomerData(Order existing, ExternalOrderDto external)
    {
        if (existing.CustomerDataRemovedAt is not null)
            return WithoutRemovedCustomerData(existing, external);

        external = YemeksepetiDispatchMapper.KeepStoredTexts(external, existing.CustomerNote, existing.CustomerAddressDirections, existing.CustomerAddress);
        return !SameAddressParts(existing, external.AddressParts)
            && YemeksepetiDispatchMapper.AddressPartsBefore(external) is { } before && SameAddressParts(existing, before)
                ? external with { AddressParts = before }
                : external;
    }

    /// <summary>
    /// An order whose customer data Wasla removed (WAS-369) never gets it back from a later payload. The observation is
    /// compared and stored as if the platform had sent the order without its customer, so its status, amounts and times
    /// still apply and a payload that only repeats the customer changes nothing.
    /// </summary>
    private static ExternalOrderDto WithoutRemovedCustomerData(Order existing, ExternalOrderDto external) =>
        existing.CustomerDataRemovedAt is null
            ? external
            : external with
            {
                CustomerName = string.Empty,
                CustomerPhone = string.Empty,
                CustomerCallCode = null,
                CustomerAddress = string.Empty,
                CustomerAddressDirections = null,
                AddressParts = null,
                CustomerDoorCode = null,
                CustomerNote = null,
                PickupCode = null,
                RawPayloadJson = string.Empty,
                Items = [.. external.Items.Select(item => item with { Notes = null })]
            };

    /// <summary>
    /// Writes every address part as the payload has it, together with the address text (WAS-365): a part the payload lacks
    /// is cleared, so a stored order never mixes the parts of two addresses.
    /// </summary>
    private static void SetAddressParts(Order order, ExternalAddressParts? parts)
    {
        order.CustomerAddressStreet = parts?.Street;
        order.CustomerAddressHouseNumber = parts?.HouseNumber;
        order.CustomerAddressBuilding = parts?.Building;
        order.CustomerAddressEntrance = parts?.Entrance;
        order.CustomerAddressFloor = parts?.Floor;
        order.CustomerAddressFlat = parts?.Flat;
        order.CustomerAddressArea = parts?.Area;
        order.CustomerAddressMainArea = parts?.MainArea;
        order.CustomerAddressCity = parts?.City;
        order.CustomerAddressPostcode = parts?.Postcode;
        order.CustomerAddressLatitude = parts?.Latitude;
        order.CustomerAddressLongitude = parts?.Longitude;
        order.CustomerAddressMapUrl = parts?.MapUrl;
    }

    /// <summary>
    /// The smallest move of an estimated arrival that is written (WAS-357): the screens show whole minutes, and the
    /// platform may move an estimate by seconds on every poll.
    /// </summary>
    internal static readonly TimeSpan CourierArrivalTolerance = TimeSpan.FromMinutes(1);

    /// <summary>
    /// That the courier has arrived or waits comes from notices of its own (<see cref="ApplyCourierNoticeAsync"/>), never
    /// from an order's payload: one that says nothing about a courier leaves it (WAS-376).
    /// </summary>
    private static bool KeepsCourierNotice(Order order, ProviderCourierArrival? arrival) =>
        arrival is null && order.CourierArrivalState is OrderCourierArrivalState.AtRestaurant or OrderCourierArrivalState.Waiting;

    /// <summary>Writes the courier's expected arrival as the payload has it now; one without it clears the stored one.</summary>
    private static void SetCourierArrival(Order order, ProviderCourierArrival? arrival)
    {
        if (KeepsCourierNotice(order, arrival))
            return;

        order.CourierArrivalState = arrival?.State.ToOrderCourierArrivalState();
        order.CourierArrivalEarliestAt = arrival?.EarliestAtUtc;
        order.CourierArrivalLatestAt = arrival?.LatestAtUtc;
    }

    /// <summary>
    /// Another state, or a time at least <see cref="CourierArrivalTolerance"/> from the stored one. Small shifts are
    /// measured against what is stored, so several of them in one direction are written once they add up.
    /// </summary>
    private static bool CourierArrivalChanged(Order order, ProviderCourierArrival? arrival) =>
        !KeepsCourierNotice(order, arrival)
        && (order.CourierArrivalState != arrival?.State.ToOrderCourierArrivalState()
            || Moved(order.CourierArrivalEarliestAt, arrival?.EarliestAtUtc)
            || Moved(order.CourierArrivalLatestAt, arrival?.LatestAtUtc));

    private static bool Moved(DateTime? stored, DateTime? stated) =>
        stored is { } from && stated is { } to ? (to - from).Duration() >= CourierArrivalTolerance : stored is null != stated is null;

    /// <summary>The estimate moved, by too little to be written.</summary>
    private static bool CourierArrivalShifted(Order order, ProviderCourierArrival? arrival) =>
        !CourierArrivalChanged(order, arrival)
        && (order.CourierArrivalEarliestAt != arrival?.EarliestAtUtc || order.CourierArrivalLatestAt != arrival?.LatestAtUtc);

    private static bool SameAddressParts(Order order, ExternalAddressParts? parts) =>
        order.CustomerAddressStreet == parts?.Street
        && order.CustomerAddressHouseNumber == parts?.HouseNumber
        && order.CustomerAddressBuilding == parts?.Building
        && order.CustomerAddressEntrance == parts?.Entrance
        && order.CustomerAddressFloor == parts?.Floor
        && order.CustomerAddressFlat == parts?.Flat
        && order.CustomerAddressArea == parts?.Area
        && order.CustomerAddressMainArea == parts?.MainArea
        && order.CustomerAddressCity == parts?.City
        && order.CustomerAddressPostcode == parts?.Postcode
        && order.CustomerAddressLatitude == parts?.Latitude
        && order.CustomerAddressLongitude == parts?.Longitude
        && order.CustomerAddressMapUrl == parts?.MapUrl;

    // EN: Merge prevents downgrades when external/mock payloads lag behind Wasla; terminals (Delivered/Cancelled/Failed) stay locked except allowed cancel/fail propagation.
    // TR: Dış/mock payload Wasla'nın gerisinde kaldığında düşürme olmasın diye merge; terminal durumlar (Delivered/Cancelled/Failed) kilitlenir, iptal/hata ise kurallara göre geçer.
    // EN: A Delivered that only Wasla recorded (WAS-319: a Yemeksepeti delivery) is an assumption, so the platform's cancellation wins over it.
    // TR: Yalnızca Wasla'nın yazdığı Delivered (WAS-319: Yemeksepeti teslimatı) bir varsayımdır; platformun iptali ona üstün gelir.
    // EN: Failed is Wasla's own end of an order whose package came back undelivered (WAS-373); no platform is told, so how the platform ends the order wins over it.
    // TR: Failed, paketi teslim edilemeyen siparişin Wasla'daki kapanışıdır (WAS-373); platforma bildirilmez, bu yüzden platformun verdiği son ona üstün gelir.
    private static OrderStatus MergeInternalStatusForSync(Order order, OrderStatus incomingFromExternal)
    {
        var existing = order.InternalStatus;
        if (existing == OrderStatus.Failed && incomingFromExternal is OrderStatus.Cancelled or OrderStatus.Delivered)
            return incomingFromExternal;

        if (existing == OrderStatus.Delivered)
        {
            return incomingFromExternal == OrderStatus.Cancelled
                   && OrderDeliveryPolicy.DeliveryIsKnownOnlyToWasla(order.Platform, order.FulfillmentMode)
                ? incomingFromExternal
                : existing;
        }

        if (existing == OrderStatus.Cancelled || existing == OrderStatus.Failed)
            return existing;

        if (incomingFromExternal == OrderStatus.Cancelled || incomingFromExternal == OrderStatus.Failed)
            return incomingFromExternal;

        var existingRank = OperationalProgressRank(existing);
        var incomingRank = OperationalProgressRank(incomingFromExternal);

        if (incomingRank < existingRank)
            return existing;

        return incomingFromExternal;
    }

    private static int OperationalProgressRank(OrderStatus status) => status switch
    {
        OrderStatus.New => 0,
        OrderStatus.Preparing => 2,
        OrderStatus.ReadyForPickup => 3,
        OrderStatus.OnTheWay => 4,
        OrderStatus.Delivered => 5,
        OrderStatus.Cancelled => -1,
        OrderStatus.Failed => -1,
        _ => 0
    };

    /// <summary>
    /// Sets the milestone a sync-observed status change reaches, once and with its source (WAS-201), to
    /// <paramref name="nowUtc"/> when the change was observed live (<see cref="OrderSyncService.MilestoneObservationLimit"/>);
    /// otherwise leaves both null: the time is unknown.
    /// </summary>
    private static void ApplyStatusTransitionTimestamps(
        Order order,
        OrderStatus oldStatus,
        OrderStatus newStatus,
        DateTime nowUtc,
        bool milestonesObservedLive)
    {
        if (oldStatus == newStatus || !milestonesObservedLive) return;

        switch (newStatus)
        {
            case OrderStatus.Preparing when order.AcceptedAt is null && IsAcceptance(oldStatus, newStatus):
                order.AcceptedAt = nowUtc;
                order.AcceptedAtSource = OrderMilestoneSource.ObservedBySync;
                break;
            case OrderStatus.ReadyForPickup when order.ReadyAt is null:
                order.ReadyAt = nowUtc;
                order.ReadyAtSource = OrderMilestoneSource.ObservedBySync;
                break;
            case OrderStatus.OnTheWay when order.OnTheWayAt is null:
                order.OnTheWayAt = nowUtc;
                order.OnTheWayAtSource = OrderMilestoneSource.ObservedBySync;
                break;
            case OrderStatus.Delivered when order.DeliveredAt is null:
                order.DeliveredAt = nowUtc;
                order.DeliveredAtSource = OrderMilestoneSource.ObservedBySync;
                break;
            case OrderStatus.Cancelled when order.CancelledAt is null:
                order.CancelledAt = nowUtc;
                order.CancelledAtSource = OrderMilestoneSource.ObservedBySync;
                break;
        }
    }

    /// <summary>
    /// A cancellation that won over a Delivered only Wasla recorded (WAS-319) withdraws that delivery's time too: the
    /// order was not delivered. This holds whenever the cancellation arrived, live or not.
    /// </summary>
    private static void WithdrawAssumedDelivery(Order order, OrderStatus oldStatus, OrderStatus newStatus)
    {
        if (oldStatus == OrderStatus.Delivered && newStatus == OrderStatus.Cancelled)
        {
            order.DeliveredAt = null;
            order.DeliveredAtSource = null;
        }
    }

    /// <summary>
    /// Records what a provider report proves about how the order ended, only on the write that makes it Cancelled
    /// (WAS-200): the origin its status documents and, with a known origin, a reason code the provider documents. An order
    /// already Cancelled keeps what it has: an operator's rejection and reason survive any echo, the first observation
    /// stands, and an order that ended unknown is never filled in later. A code Wasla cannot place stores no reason.
    /// </summary>
    private void ApplyProviderCancellation(Order order, OrderStatus oldStatus, OrderStatus newStatus, string? providerStatus, int? providerReasonCode)
    {
        if (newStatus != OrderStatus.Cancelled || oldStatus == OrderStatus.Cancelled)
            return;

        order.CancellationOrigin = OrderCancellationOrigins.FromProviderStatus(order.Platform, providerStatus);
        if (order.CancellationOrigin is null || providerReasonCode is not { } code)
            return;

        if (!ProviderCancellationReasons.IsDocumented(order.Platform, code))
        {
            _logger.LogWarning(
                "Provider cancellation reason ignored: the provider does not document this code. Platform={Platform}, ExternalOrderId={ExternalOrderId}, ReasonCode={ReasonCode}",
                order.Platform,
                order.ExternalOrderId,
                code);
            return;
        }

        order.CancellationReasonPlatform = order.Platform;
        order.CancellationReasonCode = code;
    }

    /// <summary>
    /// Compares the persisted order with the provider payload using the values Wasla
    /// actually stores. Equality is decided before any mutation.
    /// </summary>
    /// <remarks>
    /// RawPayloadJson is a copy of the last provider body. After save only the Trendyol GO
    /// reject reads it, for the package's item ids; an item's cancellation changes the
    /// stored quantity, so the payload is rewritten then. Provider JSON is not canonical: property
    /// order and non-domain metadata change between overlapping polls. A raw-payload-only
    /// difference does not rewrite the order. When any synchronized field changes, the
    /// existing update path still stores the latest payload.
    /// Subtotal and ExternalItemId are not persisted, so they are not compared.
    /// Money columns are decimal(18,2); values are compared at that scale.
    /// Item and modifier order is not stored, so collections are compared as multisets.
    /// ShortOrderCode, FulfillmentMode, PickupCode, PickupAt, IsPreOrder, ExpectedDeliveryAt, CourierPickupAt,
    /// CustomerDoorCode, VatAmount, DiscountAmount and an item's UnavailabilityHandling are compared only when the payload states them
    /// (WAS-353, WAS-318, WAS-320).
    /// The courier's expected arrival is a change from <see cref="CourierArrivalTolerance"/> on (WAS-357).
    /// InternalStatus is compared after <see cref="MergeInternalStatusForSync"/>, so a
    /// stale provider status cannot look like a change when the merge keeps operator state.
    /// </remarks>
    private static bool IsSemanticallyUnchanged(
        Order existing,
        IReadOnlyList<PersistedOrderItemSnapshot> persistedItems,
        ExternalOrderDto external,
        OrderStatus mappedStatus)
    {
        var mergedStatus = MergeInternalStatusForSync(existing, mappedStatus);
        if (existing.InternalStatus != mergedStatus)
            return false;

        if (!SameStoredText(existing.PlatformStatus, external.ExternalStatus))
            return false;

        if (!SameStoredText(existing.ExternalOrderCode, external.ExternalOrderCode))
            return false;

        // WAS-353: only a stated short code can differ. An order stored without one gets it from the first observation
        // that states it, once; the unchanged status then starts no approval and no receipt.
        if (external.ShortOrderCode is { } shortOrderCode && !string.Equals(existing.ShortOrderCode, shortOrderCode, StringComparison.Ordinal))
            return false;

        if (!SameStoredText(existing.CustomerName, external.CustomerName))
            return false;

        if (!SameStoredText(existing.CustomerPhone, external.CustomerPhone))
            return false;

        if (!SameStoredText(existing.CustomerAddress, external.CustomerAddress))
            return false;

        // WAS-365: the parts belong to the address, so a payload that changes, adds or drops one is a change even when
        // the text stays the same.
        if (!SameAddressParts(existing, external.AddressParts))
            return false;

        if (!string.Equals(
                NormalizeCustomerNote(existing.CustomerNote),
                NormalizeCustomerNote(external.CustomerNote),
                StringComparison.Ordinal))
            return false;

        // WAS-330: a payload that now sends directions or a call code (or drops them) is a change; orders stored
        // before these fields existed get them on their next change, never from a backfill.
        if (!string.Equals(
                NormalizeOptionalText(existing.CustomerAddressDirections, OrderFieldLimits.AddressDirections),
                NormalizeOptionalText(external.CustomerAddressDirections, OrderFieldLimits.AddressDirections),
                StringComparison.Ordinal))
            return false;

        if (!string.Equals(
                NormalizeOptionalText(existing.CustomerCallCode, OrderFieldLimits.CallCode),
                NormalizeOptionalText(external.CustomerCallCode, OrderFieldLimits.CallCode),
                StringComparison.Ordinal))
            return false;

        if (!MoneyEquals(existing.TotalAmount, external.Total))
            return false;

        if (!MoneyEquals(existing.DeliveryFee, external.DeliveryFee))
            return false;

        if (!MoneyEquals(existing.ServiceFee, external.ServiceFee))
            return false;

        if (existing.PaymentMethod != external.PaymentMethod.ToPaymentMethod())
            return false;

        if (existing.PaymentStatus != external.PaymentStatus.ToPaymentStatus())
            return false;

        // WAS-354: an order stored before the card was recorded gets it once, from the next observation.
        if (existing.MealCardBrand != external.MealCard?.Brand.ToMealCardBrand() || existing.MealCardForm != external.MealCard?.Form?.ToMealCardForm())
            return false;

        // A provider time the payload lacks keeps the stored one (see UpdateExisting), so only a sent value can differ.
        if (external.OrderedAtUtc is { } orderedAt && existing.PackageReplacedAt is null && existing.CreatedAtPlatform != orderedAt)
            return false;

        // WAS-357: a small shift of the courier's estimate may bring a new modification time with it. That time alone is
        // then no change either, otherwise every such shift would be written.
        if (external.ModifiedAtUtc is { } modifiedAt && existing.PlatformModifiedAt != modifiedAt && !CourierArrivalShifted(existing, external.CourierArrival))
            return false;

        if (CourierArrivalChanged(existing, external.CourierArrival))
            return false;

        // Like the provider times: only a stated mode can differ, so an order stored without one gets it from the next
        // observation that states it (WAS-318).
        if (external.FulfillmentMode is { } fulfillmentMode && existing.FulfillmentMode != fulfillmentMode.ToOrderFulfillmentMode())
            return false;

        if (external.PickupCode is { } pickupCode && !string.Equals(existing.PickupCode, pickupCode, StringComparison.Ordinal))
            return false;

        if (external.PickupAtUtc is { } pickupAt && existing.PickupAt != pickupAt)
            return false;

        if (external.IsPreOrder is { } isPreOrder && existing.IsPreOrder != isPreOrder)
            return false;

        if (external.ExpectedDeliveryAtUtc is { } expectedDeliveryAt && existing.ExpectedDeliveryAt != expectedDeliveryAt)
            return false;

        if (external.CourierPickupAtUtc is { } courierPickupAt && existing.CourierPickupAt != courierPickupAt)
            return false;

        if (external.CustomerDoorCode is { } doorCode && !string.Equals(existing.CustomerDoorCode, doorCode, StringComparison.Ordinal))
            return false;

        if (external.VatAmount is { } vatAmount && (existing.VatAmount is not { } storedVat || !MoneyEquals(storedVat, vatAmount)))
            return false;

        if (external.DiscountAmount is { } discount && (existing.DiscountAmount is not { } storedDiscount || !MoneyEquals(storedDiscount, discount)))
            return false;

        return ItemsSemanticallyEqual(persistedItems, external.Items);
    }

    private static async Task<IReadOnlyList<PersistedOrderItemSnapshot>> LoadPersistedItemSnapshotsAsync(
        TenantDbContext db,
        Guid orderId,
        CancellationToken ct)
    {
        // In the order the screens show (OrderItemOrdering), so the comparison below sees the provider's order.
        var rows = await db.OrderItems
            .AsNoTracking()
            .Where(i => i.OrderId == orderId)
            .OrderBy(i => i.Sequence).ThenBy(i => i.CreatedAt).ThenBy(i => i.Id)
            .Select(i => new
            {
                i.Id,
                i.ProductName,
                i.Quantity,
                i.UnitPrice,
                i.TotalPrice,
                i.Notes,
                i.UnavailabilityHandling
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (rows.Count == 0)
            return [];

        var itemIds = rows.Select(r => r.Id).ToArray();
        var optionRows = await db.OrderItemOptions
            .AsNoTracking()
            .Where(o => itemIds.Contains(o.OrderItemId))
            .OrderBy(o => o.Sequence).ThenBy(o => o.CreatedAt).ThenBy(o => o.Id)
            .Select(o => new
            {
                o.OrderItemId,
                o.Name,
                o.Price
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var optionsByItem = optionRows.ToLookup(o => o.OrderItemId);
        return rows
            .Select(r => new PersistedOrderItemSnapshot(
                r.ProductName,
                r.Quantity,
                r.UnitPrice,
                r.TotalPrice,
                r.Notes,
                optionsByItem[r.Id]
                    .Select(o => new PersistedOptionSnapshot(o.Name, o.Price))
                    .ToArray(),
                r.UnavailabilityHandling))
            .ToList();
    }

    /// <summary>
    /// Item by item in order: the provider's order of the lines, and of each line's options, is part of the order
    /// (WAS-44, <c>Sequence</c>), so the same lines in a different order are a change that rewrites the positions.
    /// </summary>
    private static bool ItemsSemanticallyEqual(
        IReadOnlyList<PersistedOrderItemSnapshot> persistedItems,
        IReadOnlyCollection<ExternalOrderItemDto>? incomingItems)
    {
        var incoming = (incomingItems ?? []).ToList();
        if (persistedItems.Count != incoming.Count)
            return false;

        var left = persistedItems.Select(ToComparableItem).ToList();
        var right = incoming.Select(ToComparableItem).ToList();

        for (var i = 0; i < left.Count; i++)
        {
            if (CompareItems(left[i], right[i]) != 0)
                return false;

            // Only a stated wish can differ, as for the order's own optional fields.
            if (incoming[i].UnavailabilityHandling is { } handling
                && persistedItems[i].UnavailabilityHandling != handling.ToOrderItemUnavailabilityHandling())
            {
                return false;
            }
        }

        return true;
    }

    private static ComparableItem ToComparableItem(PersistedOrderItemSnapshot item) =>
        new(
            item.ProductName ?? string.Empty,
            item.Quantity,
            NormalizeMoney(item.UnitPrice),
            NormalizeMoney(item.TotalPrice),
            NormalizeItemNote(item.Notes),
            NormalizeOptions(item.Options.Select(o => (o.Name, o.Price))));

    private static ComparableItem ToComparableItem(ExternalOrderItemDto item) =>
        new(
            item.ProductName ?? string.Empty,
            item.Quantity,
            NormalizeMoney(item.UnitPrice),
            NormalizeMoney(item.TotalPrice),
            NormalizeItemNote(item.Notes),
            NormalizeOptions((item.Options ?? []).Select(o => (o.Name, o.Price))));

    // Kept in the given order: the options' order is compared too.
    private static ComparableOption[] NormalizeOptions(IEnumerable<(string Name, decimal Price)> options) =>
        options
            .Select(o => new ComparableOption(o.Name ?? string.Empty, NormalizeMoney(o.Price)))
            .ToArray();

    private static int CompareItems(ComparableItem left, ComparableItem right)
    {
        var comparison = string.CompareOrdinal(left.ProductName, right.ProductName);
        if (comparison != 0)
            return comparison;

        comparison = left.Quantity.CompareTo(right.Quantity);
        if (comparison != 0)
            return comparison;

        comparison = left.UnitPrice.CompareTo(right.UnitPrice);
        if (comparison != 0)
            return comparison;

        comparison = left.TotalPrice.CompareTo(right.TotalPrice);
        if (comparison != 0)
            return comparison;

        comparison = string.CompareOrdinal(left.Notes, right.Notes);
        if (comparison != 0)
            return comparison;

        comparison = left.Options.Length.CompareTo(right.Options.Length);
        if (comparison != 0)
            return comparison;

        for (var i = 0; i < left.Options.Length; i++)
        {
            comparison = string.CompareOrdinal(left.Options[i].Name, right.Options[i].Name);
            if (comparison != 0)
                return comparison;

            comparison = left.Options[i].Price.CompareTo(right.Options[i].Price);
            if (comparison != 0)
                return comparison;
        }

        return 0;
    }

    private static bool SameStoredText(string? left, string? right) =>
        string.Equals(left ?? string.Empty, right ?? string.Empty, StringComparison.Ordinal);

    private static bool MoneyEquals(decimal left, decimal right) =>
        NormalizeMoney(left) == NormalizeMoney(right);

    private static decimal NormalizeMoney(decimal value) =>
        decimal.Round(value, MoneyScale, MidpointRounding.AwayFromZero);

    private static string? NormalizeItemNote(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return value.Trim();
    }

    private const int MoneyScale = 2;

    private sealed record PersistedOrderItemSnapshot(
        string ProductName,
        int Quantity,
        decimal UnitPrice,
        decimal TotalPrice,
        string? Notes,
        PersistedOptionSnapshot[] Options,
        OrderItemUnavailabilityHandling? UnavailabilityHandling);

    private readonly record struct PersistedOptionSnapshot(string Name, decimal Price);

    private readonly record struct ComparableOption(string Name, decimal Price);

    private sealed record ComparableItem(
        string ProductName,
        int Quantity,
        decimal UnitPrice,
        decimal TotalPrice,
        string? Notes,
        ComparableOption[] Options);
}

/// <summary>What a platform reports about its courier at the restaurant (WAS-376).</summary>
internal enum CourierNotice
{
    Arrived,
    WaitingStarted,
    WaitingEnded
}

/// <summary>
/// A status-only provider observation (WAS-18): the provider reports that an order it already sent reached
/// <paramref name="Status"/>, without the order's contents. Applied by
/// <see cref="OrderIngestion.ApplyStatusObservationAsync"/>; it can never create an order or change its items or customer
/// fields. <paramref name="Status"/> is the Wasla status the provider adapter derived from a verified provider contract.
/// </summary>
/// <param name="PlatformStatus">The provider's status text to show, or null to keep the stored one.</param>
/// <param name="CancellationReasonCode">The numeric reason the provider reported with a cancellation, or null: a status-only report needs none.</param>
internal sealed record OrderStatusObservation(
    FoodPlatform Platform,
    string ExternalOrderId,
    OrderStatus Status,
    string? PlatformStatus,
    int? CancellationReasonCode = null);
