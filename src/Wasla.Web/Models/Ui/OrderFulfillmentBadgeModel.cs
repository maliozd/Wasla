using Wasla.Domain.Enums;

namespace Wasla.Web.Models.Ui;

/// <summary>The order's fulfillment mode for <c>_OrderFulfillmentBadge</c> (WAS-318); only a customer pickup is marked.</summary>
public sealed record OrderFulfillmentBadgeModel(OrderFulfillmentMode? Mode);
