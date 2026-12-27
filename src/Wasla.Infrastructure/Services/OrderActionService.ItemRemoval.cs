using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;
using Wasla.Infrastructure.Realtime;
using Wasla.Integrations.Platform;

namespace Wasla.Infrastructure.Services;

// Taking sold-out products out of an order (WAS-375). It shares the order's claim, the connection and store checks and the
// rule of a recorded provider call with the other order actions, but moves no status.
public sealed partial class OrderActionService : IOrderItemRemovalService
{
    public async Task<OrderActionResult> TryRemoveItemsAsync(
        Guid tenantId, Guid orderId, IReadOnlyList<OrderItemRemovalChoice> choices, string? itemsToken, CancellationToken ct)
    {
        if (await RefusesTenantAsync(tenantId, orderId, ct))
            return new OrderActionResult(false, "Orders.ActionFailed");

        await using var db = await _dbFactory.CreateAsync(tenantId, ct);

        await using var claim = await OrderActionLock.TryAcquireAsync(db, orderId, ct);
        if (claim is null)
        {
            _logger.LogInformation("Taking products out refused: another action on the order is in progress. OrderId={OrderId}", orderId);
            return new OrderActionResult(false, "Orders.InvalidStatusForAction");
        }

        var order = await db.Orders.AsNoTracking().IncludeItemsInSequence().FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null)
            return new OrderActionResult(false, "Orders.ActionFailed");
        if (Refusal(order, choices, itemsToken) is { } refusal)
            return new OrderActionResult(false, refusal);

        var (providerRefusal, connection, client) = await ResolveProviderAsync(db, order, order.InternalStatus, ct);
        if (providerRefusal is not null)
            return providerRefusal;

        var providerConnection = connection!.ToProviderContext(_secretManager, _yemeksepetiPlugin);
        var asked = choices
            .OrderBy(choice => choice.Line)
            .Select(choice => new OrderItemRemovalLine(choice.Line, order.Items[choice.Line].ProductName, choice.Quantity, order.Items[choice.Line].Quantity))
            .ToList();

        // WAS-320: the request is recorded on its own before the call, so a stop or a lost answer never leads to a second one.
        // The screens show it from here on.
        var requestedAtUtc = DateTime.UtcNow;
        var requestJson = OrderItemRemovals.Write(asked);
        var recorded = await WriteItemRemovalAsync(
            tenantId,
            db,
            orderId,
            db.Orders.Where(o => o.Id == orderId
                && (o.InternalStatus == OrderStatus.New || o.InternalStatus == OrderStatus.Preparing)
                && (o.ItemRemovalState == null || o.ItemRemovalState == OrderItemRemovalState.Refused)),
            OrderItemRemovalState.Calling,
            requestedAtUtc,
            requestJson);
        if (!recorded)
            return new OrderActionResult(false, "Orders.InvalidStatusForAction");

        // From here the request owns the call and the write of its answer, as every order action does.
        OrderItemRemovalState? answer;
        try
        {
            await client!.RemoveItemsAsync(
                providerConnection,
                new ProviderOrderReference(order.ExternalOrderId, order.RawPayloadJson),
                asked.Select(line => new ProviderItemRemoval(line.Line, line.ProductName, line.Of, line.Quantity)).ToList(),
                CancellationToken.None);
            answer = OrderItemRemovalState.Accepted;
        }
        catch (Exception ex)
        {
            answer = ItemRemovalAnswer(ex);
            _logger.LogWarning(
                ex,
                "Taking products out of the order was not accepted. OrderId={OrderId} Platform={Platform} State={State}",
                orderId,
                order.Platform,
                answer);
        }

        // Synchronization may have seen the change already and ended the request; its write stands.
        await WriteItemRemovalAsync(
            tenantId,
            db,
            orderId,
            db.Orders.Where(o => o.Id == orderId && o.ItemRemovalState == OrderItemRemovalState.Calling),
            answer,
            answer is null ? null : requestedAtUtc,
            answer is null ? null : requestJson);

        return answer switch
        {
            OrderItemRemovalState.Accepted => new OrderActionResult(true, OrderItemRemovals.AcceptedKey),
            OrderItemRemovalState.Refused => new OrderActionResult(false, OrderItemRemovals.RefusedKey),
            OrderItemRemovalState.Unconfirmed => new OrderActionResult(false, OrderItemRemovals.UnconfirmedKey),
            _ => new OrderActionResult(false, OrderItemRemovals.NotSentKey)
        };
    }

    /// <summary>Why the request may not be sent for the stored order, as a message key; null when it may.</summary>
    private static string? Refusal(Order order, IReadOnlyList<OrderItemRemovalChoice> choices, string? itemsToken)
    {
        if (!OrderItemRemovals.IsSupported(order.Platform))
            return "Orders.ActionFailed";
        if (!OrderItemRemovals.IsAllowedIn(order.InternalStatus))
            return "Orders.InvalidStatusForAction";
        // WAS-178: Wasla sends nothing more for an order whose automatic accept has no known result.
        if (order.AutoApproveState is OrderAutoApproveState.Unconfirmed or OrderAutoApproveState.Calling)
            return OrderAutoApprovePolicy.UnconfirmedKey;
        if (OrderItemRemovals.IsOpen(order.ItemRemovalState))
            return OrderItemRemovals.UnconfirmedKey;
        if (choices.Count == 0)
            return OrderItemRemovals.NothingChosenKey;

        var token = OrderItemRemovals.TokenFor(order.Items.Select(i => (i.ProductName, i.Quantity, i.Options.Select(o => o.Name))));
        if (!string.Equals(token, itemsToken, StringComparison.Ordinal)
            || choices.GroupBy(choice => choice.Line).Any(line => line.Count() > 1)
            || choices.Any(choice => choice.Line < 0 || choice.Line >= order.Items.Count
                || choice.Quantity < 1 || choice.Quantity > order.Items[choice.Line].Quantity))
            return OrderItemRemovals.ItemsChangedKey;

        return choices.Sum(choice => choice.Quantity) >= order.Items.Sum(item => item.Quantity) ? OrderItemRemovals.LastProductKey : null;
    }

    /// <summary>
    /// What a failed call says. Null: the request certainly reached nothing (<see cref="ProviderStepCertainlyNotApplied"/>),
    /// so no trace of it stays. A 4xx answer is the provider's refusal: its documentation says of 400 that the request has
    /// to be sent again. A timeout, a lost connection, a 5xx and everything else leave the result unknown.
    /// </summary>
    internal static OrderItemRemovalState? ItemRemovalAnswer(Exception exception)
    {
        if (ProviderStepCertainlyNotApplied(exception))
            return null;

        return exception is HttpRequestException { StatusCode: { } status }
            && (int)status is >= 400 and < 500
            && status != HttpStatusCode.RequestTimeout
                ? OrderItemRemovalState.Refused
                : OrderItemRemovalState.Unconfirmed;
    }

    /// <summary>
    /// Writes the request's state on the order while it still matches <paramref name="expected"/>, raises its
    /// <c>ChangeVersion</c> in the same transaction and tells the open screens. False when the order did not match.
    /// </summary>
    private async Task<bool> WriteItemRemovalAsync(
        Guid tenantId,
        TenantDbContext db,
        Guid orderId,
        IQueryable<Order> expected,
        OrderItemRemovalState? state,
        DateTime? requestedAtUtc,
        string? requestJson)
    {
        var nowUtc = DateTime.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
        var rows = await expected.ExecuteUpdateAsync(s => s
            .SetProperty(o => o.ItemRemovalState, state)
            .SetProperty(o => o.ItemRemovalRequestedAt, requestedAtUtc)
            .SetProperty(o => o.ItemRemovalRequestJson, requestJson)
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
}
