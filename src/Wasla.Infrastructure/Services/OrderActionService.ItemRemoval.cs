using System.Linq.Expressions;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;
using Wasla.Infrastructure.Realtime;
using Wasla.Integrations.Diagnostics;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Yemeksepeti;

namespace Wasla.Infrastructure.Services;

// Taking sold-out products out of an order (WAS-375). It shares the order's claim, the connection and store checks and the
// rule of a recorded provider call with the other order actions, but moves no status.
public sealed partial class OrderActionService : IOrderPackageFollowUp
{
    /// <summary>Reads the platform's latest packages into the database; false when they could not be read.</summary>
    internal delegate Task<bool> ReadPackages(CancellationToken ct);

    /// <param name="choices">Null repeats the products of the last request, when it did not work or got no answer.</param>
    /// <param name="read">Null for a client whose orders cannot be read back (the mock).</param>
    /// <param name="customerAgreed">Somebody has said that they spoke to the customer. A repeated request has it from the first time.</param>
    internal async Task<OrderActionResult> RemoveItemsAsync(
        Guid tenantId,
        Guid orderId,
        IReadOnlyList<OrderItemRemovalChoice>? choices,
        string? itemsToken,
        ReadPackages? read,
        Func<TimeSpan, Task> wait,
        CancellationToken ct,
        bool customerAgreed = false)
    {
        if (await RefusesTenantAsync(tenantId, orderId, ct))
            return new OrderActionResult(false, "Orders.ActionFailed");

        await using var db = await _dbFactory.CreateAsync(tenantId, ct);

        await using var claim = await OrderActionLock.TryAcquireAsync(db, orderId, ct);
        if (claim is null)
        {
            _logger.LogInformation("Taking products out refused: another action on the order is in progress. OrderId={OrderId}", orderId);
            return new OrderActionResult(false, OrderActionResult.AnotherStepRunningKey);
        }

        var order = await db.Orders.AsNoTracking().IncludeItemsInSequence().FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null)
            return new OrderActionResult(false, "Orders.ActionFailed");
        var isRepeated = choices is null;
        if (choices is null)
        {
            choices = LastChoices(order);
            itemsToken = TokenOf(order);
        }

        if ((OrderRefusal(order) ?? OpenRequestRefusal(order, isRepeated) ?? ChoiceRefusal(order, choices, itemsToken, customerAgreed || isRepeated)) is { } refusal)
            return new OrderActionResult(false, refusal);

        var (providerRefusal, connection, client) = await ResolveProviderAsync(db, order, order.InternalStatus, ct);
        if (providerRefusal is not null)
            return providerRefusal;

        var providerConnection = connection!.ToProviderContext(_secretManager, _yemeksepetiPlugin);
        var asked = LinesOf(order, choices);

        // The package and the choice stay these for the whole press: a second request names the same units, never units
        // looked up in a newer package.
        var package = new ProviderOrderReference(order.ExternalOrderId, order.RawPayloadJson);
        var removals = RemovalsOf(asked);
        var hasNotice = OrderItemRemovals.ResultComesAsANotice(order.Platform);

        // After a request without a known result Wasla itself sends nothing more: the person asks again (Checking).
        var asking = hasNotice && OrderItemRemovals.IsOpen(order.ItemRemovalState) ? OrderItemRemovalState.Checking : OrderItemRemovalState.Calling;

        // WAS-320: recorded on its own before the call, so a process that stops leaves a trace the Worker settles. The
        // screens show it from here on, and nobody else can ask.
        var requestedAtUtc = DateTime.UtcNow;
        var startable = db.Orders.Where(o => o.Id == orderId && (o.InternalStatus == OrderStatus.New || o.InternalStatus == OrderStatus.Preparing));
        startable = hasNotice
            // A notice may come at any moment: the choice is for the lines as they were read.
            ? startable.Where(o => o.ItemRemovalState == order.ItemRemovalState && o.ItemsChangedAt == order.ItemsChangedAt)
            : startable.Where(o => o.ItemRemovalState == null || o.ItemRemovalState == OrderItemRemovalState.Refused || o.ItemRemovalState == OrderItemRemovalState.NotDone);
        if (!await WriteRequestAsync(startable, asking, isNew: true))
            return new OrderActionResult(false, "Orders.InvalidStatusForAction");

        // From here the press owns its calls and the writes of their results, as every order action does.
        var answer = await SendAsync();
        if (hasNotice)
            return await AwaitNoticeAsync();
        if (answer == OrderItemRemovalState.Accepted)
        {
            await WriteOpenRequestAsync(OrderItemRemovalState.Accepted);
            // The change usually is there with the first reading; otherwise the Worker's poll brings it.
            await SeeAsync();
            return new OrderActionResult(true, OrderItemRemovals.AcceptedKey);
        }

        if (answer != OrderItemRemovalState.Unconfirmed || read is null)
        {
            return Result(answer, wasOpen: await WriteOpenRequestAsync(answer));
        }

        // No usable answer: look first (owner, 2026-12-27).
        await WriteOpenRequestAsync(OrderItemRemovalState.Checking);
        var seen = await SeeAsync();
        if (seen == Seen.Unchanged && OrderItemRemovals.ResendsWithoutAnAnswer(order.Platform))
        {
            await WriteOpenRequestAsync(OrderItemRemovalState.Checking);
            // Whatever it answers, a refusal too: the first request may have worked, so only the order itself decides.
            await SendAsync();
            seen = await SeeAsync();
        }

        if (seen == Seen.Changed)
            return new OrderActionResult(true, OrderItemRemovals.AcceptedKey);

        var end = seen == Seen.Unchanged ? OrderItemRemovalState.NotDone : OrderItemRemovalState.Unconfirmed;
        return Result(end, wasOpen: await WriteOpenRequestAsync(end));

        // A poll that saw the change meanwhile has ended the request: whatever the answer was, the products are out.
        static OrderActionResult Result(OrderItemRemovalState? state, bool wasOpen) =>
            wasOpen ? new OrderActionResult(false, KeyOf(state)) : new OrderActionResult(true, OrderItemRemovals.AcceptedKey);

        Task<OrderItemRemovalState?> SendAsync() => SendRemovalAsync(client!, providerConnection, order, package, removals);

        // Taken over (202) is no result, and neither is no answer: the platform reports it in a notice, which another process
        // stores (OrderIngestion.ApplyItemChangeAsync). Usually it is there within these seconds. Otherwise the order goes on
        // waiting, and the Worker asks once more (FollowUpMissingNoticeAsync). Only a first request that was not taken over
        // ends here: with an earlier one still open, no answer to this one says anything about the order.
        async Task<OrderActionResult> AwaitNoticeAsync()
        {
            if (answer is null && asking == OrderItemRemovalState.Calling)
                return Result(null, wasOpen: await WriteOpenRequestAsync(null));
            if (answer is null)
                await WriteOpenRequestAsync(OrderItemRemovalState.Unconfirmed);
            else if (answer == OrderItemRemovalState.Refused && asking == OrderItemRemovalState.Calling)
                await WriteOpenRequestAsync(OrderItemRemovalState.Refused);

            var state = await ReadStateAsync();
            foreach (var pause in OrderItemRemovals.ReadsAfter)
            {
                if (state is not (OrderItemRemovalState.Calling or OrderItemRemovalState.Checking))
                    break;
                await wait(pause);
                state = await ReadStateAsync();
            }

            return state switch
            {
                null or OrderItemRemovalState.AmountsUnknown => new OrderActionResult(true, OrderItemRemovals.AcceptedKey),
                OrderItemRemovalState.Calling or OrderItemRemovalState.Checking => new OrderActionResult(true, OrderItemRemovals.WaitingKey),
                _ => new OrderActionResult(false, KeyOf(state))
            };
        }

        Task<OrderItemRemovalState?> ReadStateAsync() =>
            db.Orders.AsNoTracking().Where(o => o.Id == orderId).Select(o => o.ItemRemovalState).SingleOrDefaultAsync(CancellationToken.None);

        // The order moved to the new package, or ended meanwhile: the request is over either way.
        Task<Seen> SeeAsync() => LookAsync(
            db, orderId, db.Orders.Where(o => o.Id == orderId && (o.ExternalOrderId != package.ExternalOrderId || o.ItemRemovalState == null)), read, wait);

        Task<bool> WriteOpenRequestAsync(OrderItemRemovalState? state) => WriteRequestAsync(
            db.Orders.Where(o => o.Id == orderId && (o.ItemRemovalState == OrderItemRemovalState.Calling || o.ItemRemovalState == OrderItemRemovalState.Checking)),
            state,
            isNew: false);

        // Only a new request writes its products: a notice about another change may have moved them while the answer was on
        // its way (OrderIngestion.ApplyItemChangeAsync).
        Task<bool> WriteRequestAsync(IQueryable<Order> expected, OrderItemRemovalState? state, bool isNew)
        {
            var keepsTheProducts = state is not null && !isNew;
            DateTime? startedAtUtc = state is null ? null : requestedAtUtc;
            DateTime? sentAtUtc = state is null ? null : DateTime.UtcNow;
            var json = state is null ? null : OrderItemRemovals.Write(asked);
            return UpdateAndPublishAsync(tenantId, db, orderId, expected, changes => changes
                .SetProperty(o => o.ItemRemovalState, state)
                .SetProperty(o => o.ItemRemovalRequestedAt, startedAtUtc)
                .SetProperty(o => o.ItemRemovalSentAt, sentAtUtc)
                .SetProperty(o => o.ItemRemovalRequestJson, o => keepsTheProducts ? o.ItemRemovalRequestJson : json));
        }
    }

    private enum Seen
    {
        Changed,
        Unchanged,

        /// <summary>The order could not be read, or its new package is still missing.</summary>
        Unknown
    }

    /// <summary>
    /// Reads the order twice within <see cref="OrderItemRemovals.BelievedAfter"/>, and stops at the first reading after which
    /// it matches <paramref name="changed"/>.
    /// </summary>
    private static async Task<Seen> LookAsync(TenantDbContext db, Guid orderId, IQueryable<Order> changed, ReadPackages? read, Func<TimeSpan, Task> wait)
    {
        var wasRead = false;
        foreach (var pause in read is null ? [] : OrderItemRemovals.ReadsAfter)
        {
            await wait(pause);
            wasRead = await read!(CancellationToken.None);
            if (await changed.AnyAsync(CancellationToken.None))
                return Seen.Changed;
        }

        // A closed package whose successor is still to come is a change too, only not a finished one.
        return wasRead && !await db.Orders.AnyAsync(o => o.Id == orderId && o.PackageClosedAt != null, CancellationToken.None)
            ? Seen.Unchanged
            : Seen.Unknown;
    }

    private static string KeyOf(OrderItemRemovalState? state) => state switch
    {
        OrderItemRemovalState.Refused => OrderItemRemovals.RefusedKey,
        OrderItemRemovalState.NotDone => OrderItemRemovals.NotDoneKey,
        OrderItemRemovalState.Unconfirmed => OrderItemRemovals.UnconfirmedKey,
        _ => OrderItemRemovals.NotSentKey
    };

    private static List<OrderItemRemovalLine> LinesOf(Order order, IReadOnlyList<OrderItemRemovalChoice> choices) => choices
        .OrderBy(choice => choice.Line)
        .Select(choice => new OrderItemRemovalLine(choice.Line, order.Items[choice.Line].ProductName, choice.Quantity, order.Items[choice.Line].Quantity))
        .ToList();

    private static List<ProviderItemRemoval> RemovalsOf(IReadOnlyList<OrderItemRemovalLine> asked) =>
        asked.Select(line => new ProviderItemRemoval(line.Line, line.ProductName, line.Of, line.Quantity)).ToList();

    /// <summary>Sends one request and says what its answer means (<see cref="ItemRemovalAnswer"/>); it never fails.</summary>
    private async Task<OrderItemRemovalState?> SendRemovalAsync(
        IFoodPlatformClient client, ProviderConnectionContext connection, Order order, ProviderOrderReference package, IReadOnlyList<ProviderItemRemoval> removals)
    {
        try
        {
            await client.RemoveItemsAsync(connection, package, removals, CancellationToken.None);
            return OrderItemRemovalState.Accepted;
        }
        catch (Exception ex)
        {
            var state = ItemRemovalAnswer(ex);
            _logger.LogWarning(
                ex,
                "Taking products out of the order was not accepted. OrderId={OrderId} Platform={Platform} State={State}",
                order.Id,
                order.Platform,
                state);
            return state;
        }
    }

    private static string TokenOf(Order order) =>
        OrderItemRemovals.TokenFor(order.Items.Select(i => (i.ProductName, i.Quantity, i.Options.Select(o => o.Name))));

    /// <summary>The last request's products while the order still has them as they were; otherwise nothing.</summary>
    private static List<OrderItemRemovalChoice> LastChoices(Order order)
    {
        var asked = OrderItemRemovals.Read<OrderItemRemovalLine>(order.ItemRemovalRequestJson);
        return asked.All(a => a.Line >= 0 && a.Line < order.Items.Count && order.Items[a.Line].ProductName == a.ProductName && order.Items[a.Line].Quantity == a.Of)
            ? asked.Select(a => new OrderItemRemovalChoice(a.Line, a.Quantity)).ToList()
            : [];
    }

    // Why a request may not be sent for the stored order, as a message key, or null: the order itself, an earlier request,
    // and what was chosen.
    private static string? OrderRefusal(Order order)
    {
        if (!OrderItemRemovals.IsSupported(order.Platform))
            return "Orders.ActionFailed";
        if (OrderItemRemovals.HasToBeAcceptedFirst(order.Platform, order.InternalStatus))
            return OrderItemRemovals.AcceptFirstKey;
        // After a change without amounts the order Wasla has is not the platform's any more.
        if (!OrderItemRemovals.IsAllowedIn(order.Platform, order.InternalStatus) || order.ItemRemovalState == OrderItemRemovalState.AmountsUnknown)
            return "Orders.InvalidStatusForAction";
        // WAS-178: Wasla sends nothing more for an order whose automatic accept has no known result.
        return order.AutoApproveState is OrderAutoApproveState.Unconfirmed or OrderAutoApproveState.Calling ? OrderAutoApprovePolicy.UnconfirmedKey : null;
    }

    /// <param name="isRepeated">The person asks for the products of the last request again.</param>
    private static string? OpenRequestRefusal(Order order, bool isRepeated)
    {
        if (OrderItemRemovals.IsOpen(order.ItemRemovalState)
            && isRepeated && OrderItemRemovals.CanBeSentAgain(order.Platform, order.InternalStatus, order.ItemRemovalState, order.ItemRemovalRequestedAt, DateTime.UtcNow))
            return null;
        if (OrderItemRemovals.ResultComesAsANotice(order.Platform)
            && order.ItemRemovalState is OrderItemRemovalState.Calling or OrderItemRemovalState.Checking)
            return OrderItemRemovals.WaitingKey;
        return OrderItemRemovals.IsOpen(order.ItemRemovalState) || order.PackageClosedAt is not null ? OrderItemRemovals.UnconfirmedKey : null;
    }

    private string? ChoiceRefusal(Order order, IReadOnlyList<OrderItemRemovalChoice> choices, string? itemsToken, bool customerAgreed)
    {
        if (choices.Count == 0)
            return OrderItemRemovals.NothingChosenKey;

        if (!string.Equals(TokenOf(order), itemsToken, StringComparison.Ordinal)
            || choices.GroupBy(choice => choice.Line).Any(line => line.Count() > 1)
            || choices.Any(choice => choice.Line < 0 || choice.Line >= order.Items.Count
                || choice.Quantity < 1 || choice.Quantity > order.Items[choice.Line].Quantity))
            return OrderItemRemovals.ItemsChangedKey;

        var removable = OrderItemRemovalLines.For(order, _reducesYemeksepetiQuantity);
        if (choices.Any(choice => !removable[choice.Line].Allows(choice.Quantity)))
            return OrderItemRemovals.NotAllowedKey;
        if (!customerAgreed && choices.Any(choice => removable[choice.Line].NeedsACall))
            return OrderItemRemovals.CallFirstKey;

        return choices.Sum(choice => choice.Quantity) >= order.Items.Sum(item => item.Quantity) ? OrderItemRemovals.LastProductKey : null;
    }

    /// <summary>
    /// What a failed call says. Null: the request certainly reached nothing (<see cref="ProviderStepCertainlyNotApplied"/>, or
    /// the login before it was answered with an error), so no trace of it stays. A 4xx answer is the provider's refusal. A
    /// timeout, a lost connection, a 5xx and everything else are no answer.
    /// </summary>
    internal static OrderItemRemovalState? ItemRemovalAnswer(Exception exception)
    {
        if (ProviderStepCertainlyNotApplied(exception) || exception is ProviderRequestException { Operation: YemeksepetiFoodPlatformClient.LoginOperation })
            return null;

        return exception is HttpRequestException { StatusCode: { } status }
            && (int)status is >= 400 and < 500
            && status != HttpStatusCode.RequestTimeout
                ? OrderItemRemovalState.Refused
                : OrderItemRemovalState.Unconfirmed;
    }

    public async Task SettleUnchangedRemovalAsync(Guid tenantId, Guid orderId, DateTime readUpToUtc, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateAsync(tenantId, ct);

        var lastSentUtc = readUpToUtc - OrderItemRemovals.BelievedAfter;
        // The platform said yes, so its change gets longer to show before the order itself is believed.
        var lastAcceptedUtc = readUpToUtc - OrderItemRemovals.WaitsFor;
        var settleable = db.Orders.Where(o => o.Id == orderId
            && o.PackageClosedAt == null
            && (o.ItemRemovalSentAt <= lastSentUtc
                    && (o.ItemRemovalState == OrderItemRemovalState.Calling || o.ItemRemovalState == OrderItemRemovalState.Checking || o.ItemRemovalState == OrderItemRemovalState.Unconfirmed)
                || o.ItemRemovalSentAt <= lastAcceptedUtc && o.ItemRemovalState == OrderItemRemovalState.Accepted));

        // Before the claim, for the same reason as in SendOwedStepAsync.
        if (!await settleable.AnyAsync(ct))
            return;

        // Held while a press is still sending or looking: that press writes its own result.
        await using var claim = await OrderActionLock.TryAcquireAsync(db, orderId, ct);
        if (claim is null)
            return;

        var settled = await UpdateAndPublishAsync(
            tenantId,
            db,
            orderId,
            settleable,
            changes => changes.SetProperty(o => o.ItemRemovalState, (OrderItemRemovalState?)OrderItemRemovalState.NotDone));
        if (settled)
            _logger.LogInformation("Taking products out did not work: a complete poll shows the order unchanged. OrderId={OrderId}", orderId);
    }

    public async Task FollowUpMissingNoticeAsync(Guid tenantId, Guid orderId, DateTime nowUtc, CancellationToken ct)
    {
        if (await RefusesTenantAsync(tenantId, orderId, ct))
            return;

        await using var db = await _dbFactory.CreateAsync(tenantId, ct);
        var sentBefore = nowUtc - OrderItemRemovals.NoticeWaitsFor;
        var unanswered = db.Orders.Where(o => o.Id == orderId
            && o.ItemRemovalSentAt <= sentBefore
            && (o.ItemRemovalState == OrderItemRemovalState.Calling || o.ItemRemovalState == OrderItemRemovalState.Checking));

        // Before the claim, for the same reason as in SendOwedStepAsync.
        if (!await unanswered.AnyAsync(ct))
            return;

        // Held while a press still waits for the notice: the next pass looks again.
        await using var claim = await OrderActionLock.TryAcquireAsync(db, orderId, ct);
        if (claim is null)
            return;

        var order = await unanswered.AsNoTracking().IncludeItemsInSequence().FirstOrDefaultAsync(ct);
        if (order is null || !OrderItemRemovals.ResultComesAsANotice(order.Platform))
            return;

        // Whatever happened to the order meanwhile, the notice and a cancellation included, ends this.
        var stillThis = db.Orders.Where(o => o.Id == orderId
            && o.InternalStatus == order.InternalStatus
            && o.ItemRemovalState == order.ItemRemovalState && o.ItemRemovalSentAt == order.ItemRemovalSentAt && o.ItemsChangedAt == order.ItemsChangedAt);

        // Once by itself, and only while the answer is still of use: after a long stop nobody waits for it any more.
        var choices = LastChoices(order);
        if (order.ItemRemovalState == OrderItemRemovalState.Calling
            && nowUtc - order.ItemRemovalSentAt <= OrderItemRemovals.WaitsFor
            && (OrderRefusal(order) ?? ChoiceRefusal(order, choices, TokenOf(order), customerAgreed: true)) is null)
        {
            var (refusal, connection, client) = await ResolveProviderAsync(db, order, order.InternalStatus, ct);
            if (refusal is null)
            {
                // Recorded before it is sent (WAS-320), so a stop here leaves a request that is never sent a third time.
                DateTime? sentAtUtc = DateTime.UtcNow;
                if (!await UpdateAndPublishAsync(tenantId, db, orderId, stillThis, changes => changes
                        .SetProperty(o => o.ItemRemovalState, (OrderItemRemovalState?)OrderItemRemovalState.Checking)
                        .SetProperty(o => o.ItemRemovalSentAt, sentAtUtc)))
                    return;

                _logger.LogInformation("No notice came for taking products out; the platform is asked once more. OrderId={OrderId} Platform={Platform}", orderId, order.Platform);
                // Whatever it answers: the first request may have worked, so only the notice decides.
                await SendRemovalAsync(
                    client!, connection!.ToProviderContext(_secretManager, _yemeksepetiPlugin), order,
                    new ProviderOrderReference(order.ExternalOrderId, order.RawPayloadJson), RemovalsOf(LinesOf(order, choices)));
                return;
            }
        }

        if (await UpdateAndPublishAsync(tenantId, db, orderId, stillThis, changes => changes
                .SetProperty(o => o.ItemRemovalState, (OrderItemRemovalState?)OrderItemRemovalState.Unconfirmed)))
            _logger.LogWarning("No notice came for taking products out; whether they are out is not known. OrderId={OrderId} Platform={Platform}", orderId, order.Platform);
    }

    public async Task<OrderActionResult> SendOwedStepAsync(Guid tenantId, Guid orderId, bool askedByAPerson, CancellationToken ct)
    {
        if (await RefusesTenantAsync(tenantId, orderId, ct))
            return new OrderActionResult(false, OrderItemRemovals.NotToldKey);

        await using var db = await _dbFactory.CreateAsync(tenantId, ct);
        // Looked at without the claim first, and again under it: a claim taken for nothing refuses a restaurant's press on the
        // same order.
        if (!await db.Orders.AnyAsync(
                o => o.Id == orderId && o.PackageStepDue != null
                    && (o.InternalStatus == OrderStatus.Preparing || o.InternalStatus == OrderStatus.ReadyForPickup), ct))
            return new OrderActionResult(true, OrderItemRemovals.ToldKey);

        await using var claim = await OrderActionLock.TryAcquireAsync(db, orderId, ct);
        if (claim is null)
            return new OrderActionResult(false, OrderActionResult.AnotherStepRunningKey);

        // Accepted, then ready when the kitchen has finished it already.
        while (true)
        {
            var order = await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orderId, ct);
            if (order?.PackageStepDue is not { } due || order.InternalStatus is not (OrderStatus.Preparing or OrderStatus.ReadyForPickup))
                return new OrderActionResult(true, OrderItemRemovals.ToldKey);
            if (order.PackageStepTries >= OrderItemRemovals.MaxPackageStepTries && !askedByAPerson)
                return new OrderActionResult(false, OrderItemRemovals.NotToldKey);

            var tries = Math.Min(order.PackageStepTries + 1, OrderItemRemovals.MaxPackageStepTries);
            var triedAtUtc = DateTime.UtcNow;
            var counted = await db.Orders
                .Where(o => o.Id == orderId && o.PackageStepDue == due && o.ExternalOrderId == order.ExternalOrderId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.PackageStepTries, tries)
                    .SetProperty(o => o.PackageStepTriedAt, (DateTime?)triedAtUtc), ct);
            if (counted <= 0)
                return new OrderActionResult(false, OrderItemRemovals.NotToldKey);

            if (!await SendStepAsync(db, order, due, ct))
            {
                // From the last try on the screens say so.
                if (tries >= OrderItemRemovals.MaxPackageStepTries)
                    await UpdateAndPublishAsync(tenantId, db, orderId, db.Orders.Where(o => o.Id == orderId && o.PackageStepDue == due),
                        changes => changes.SetProperty(o => o.PackageStepTries, tries));
                return new OrderActionResult(false, OrderItemRemovals.NotToldKey);
            }

            await UpdateAndPublishAsync(tenantId, db, orderId, db.Orders.Where(o => o.Id == orderId && o.PackageStepDue == due), changes => changes
                .SetProperty(o => o.PackageStepDue, o => due == OrderStatus.Preparing && o.InternalStatus == OrderStatus.ReadyForPickup ? OrderStatus.ReadyForPickup : (OrderStatus?)null)
                .SetProperty(o => o.PackageStepTries, 0)
                .SetProperty(o => o.PackageStepTriedAt, (DateTime?)null));
            askedByAPerson = false;
        }
    }

    private async Task<bool> SendStepAsync(TenantDbContext db, Order order, OrderStatus due, CancellationToken ct)
    {
        try
        {
            var (refusal, connection, client) = await ResolveProviderAsync(db, order, due, ct);
            if (refusal is not null)
                return false;

            var providerConnection = connection!.ToProviderContext(_secretManager, _yemeksepetiPlugin);
            var package = new ProviderOrderReference(order.ExternalOrderId, order.RawPayloadJson);
            if (due == OrderStatus.Preparing)
                await client!.AcceptOrderAsync(providerConnection, package, await RepeatedPreparationMinutesAsync(db, order, ct), CancellationToken.None);
            else
                await client!.MarkInvoicedAsync(providerConnection, package, CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "The platform could not be told about the order's new package. OrderId={OrderId} Platform={Platform} Step={Step} Try={Try}",
                order.Id,
                order.Platform,
                due,
                order.PackageStepTries + 1);
            return false;
        }
    }

    /// <summary>The preparation time the restaurant accepted the order with; without one, that of every accept now.</summary>
    private static async Task<int> RepeatedPreparationMinutesAsync(TenantDbContext db, Order order, CancellationToken ct) =>
        await db.OrderPreviousPackages.AsNoTracking()
            .Where(p => p.OrderId == order.Id && p.PreparationMinutes != null)
            .OrderByDescending(p => p.ReplacedAt)
            .Select(p => p.PreparationMinutes)
            .FirstOrDefaultAsync(ct) ?? await PreparationMinutesAsync(db, order.Platform, ct);

    /// <summary>
    /// Writes <paramref name="changes"/> on the order while it still matches <paramref name="expected"/>, raises its
    /// <c>ChangeVersion</c> in the same transaction and tells the open screens. False when the order did not match.
    /// </summary>
    private async Task<bool> UpdateAndPublishAsync(
        Guid tenantId,
        TenantDbContext db,
        Guid orderId,
        IQueryable<Order> expected,
        Expression<Func<SetPropertyCalls<Order>, SetPropertyCalls<Order>>> changes)
    {
        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
        var rows = await expected.ExecuteUpdateAsync(changes, CancellationToken.None);
        if (rows <= 0)
        {
            await tx.RollbackAsync(CancellationToken.None);
            return false;
        }

        var nowUtc = DateTime.UtcNow;
        await db.Orders.Where(o => o.Id == orderId)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.UpdatedAt, o => o.UpdatedAt > nowUtc ? o.UpdatedAt : nowUtc), CancellationToken.None);
        var version = await OrderChangeVersions.NextAsync(db, orderId, CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);
        await PublishChangedAsync(tenantId, orderId, version);
        return true;
    }
}
