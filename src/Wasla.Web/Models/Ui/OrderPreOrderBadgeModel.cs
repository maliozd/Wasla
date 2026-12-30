using Wasla.Application.Orders;

namespace Wasla.Web.Models.Ui;

/// <summary>What <c>_OrderPreOrderBadge</c> marks: nothing for an order that is not a pre-order.</summary>
/// <param name="ShowTime">False where the requested time stands beside the badge under its own label.</param>
public sealed record OrderPreOrderBadgeModel(bool IsPreOrder, OrderRequestedTime? RequestedTime, bool ShowTime = true);
