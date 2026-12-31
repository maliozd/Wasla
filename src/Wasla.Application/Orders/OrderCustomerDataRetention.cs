using System.Linq.Expressions;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>
/// How long Wasla keeps the personal data of the person who ordered (WAS-369, owner's decision of 2026-12-27): until
/// <see cref="Period"/> after the order ended. The order itself stays for history and reports
/// (docs/orders/lifecycle.md, "The customer's data goes 30 days after the order ended"). <see cref="PeriodDays"/> is the
/// only place that holds the number.
/// </summary>
/// <remarks>
/// <para>An order ended when it became Delivered, Cancelled or Failed. Its end is <c>DeliveredAt</c> or
/// <c>CancelledAt</c>; an order without either (nobody knows when it ended) counts from <c>UpdatedAt</c>, its last
/// change, so its data can go late but never early. An order that never ended is never due, however old it is.</para>
/// <para>Times are UTC and the boundary is inclusive: an order that ended at <c>T</c> is due at <c>T + Period</c>.</para>
/// </remarks>
public static class OrderCustomerDataRetention
{
    public const int PeriodDays = 30;

    public static readonly TimeSpan Period = TimeSpan.FromDays(PeriodDays);

    /// <summary>
    /// The orders whose customer data is to be removed at <paramref name="nowUtc"/>. An order that was cleaned is marked
    /// (<see cref="Order.CustomerDataRemovedAt"/>) and never due again. The order time adds nothing to the rule, because
    /// no order ends before it was placed; it lets SQL Server read only the unmarked, old part of the table.
    /// </summary>
    public static Expression<Func<Order, bool>> DueAt(DateTime nowUtc)
    {
        var endedBefore = nowUtc - Period;
        return o => o.CustomerDataRemovedAt == null
            && o.OrderedAt <= endedBefore
            && (o.InternalStatus == OrderStatus.Delivered || o.InternalStatus == OrderStatus.Cancelled || o.InternalStatus == OrderStatus.Failed)
            && (o.DeliveredAt ?? o.CancelledAt ?? o.UpdatedAt) <= endedBefore;
    }

    /// <summary>
    /// Orders placed longer ago than <see cref="Period"/> that never ended: they keep their customer data by the rule, and
    /// the count shows them apart, so that someone can look at them.
    /// </summary>
    public static Expression<Func<Order, bool>> OpenPastPeriodAt(DateTime nowUtc)
    {
        var orderedBefore = nowUtc - Period;
        return o => o.CustomerDataRemovedAt == null
            && o.OrderedAt <= orderedBefore
            && o.InternalStatus != OrderStatus.Delivered
            && o.InternalStatus != OrderStatus.Cancelled
            && o.InternalStatus != OrderStatus.Failed;
    }

    /// <summary>
    /// Stored provider notices (<see cref="ProviderWebhookEvent"/>) whose body is to be emptied at
    /// <paramref name="nowUtc"/>: received at least <see cref="Period"/> ago and no longer waiting to be processed. A
    /// notice need not belong to a stored order, so its own receipt time counts.
    /// </summary>
    public static Expression<Func<ProviderWebhookEvent, bool>> NoticeDueAt(DateTime nowUtc)
    {
        var receivedBefore = nowUtc - Period;
        return e => e.ReceivedAt <= receivedBefore
            && e.Status != ProviderWebhookEventStatus.Pending
            && e.Status != ProviderWebhookEventStatus.Processing
            && e.PayloadJson != string.Empty;
    }
}
