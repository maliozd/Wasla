using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;
using Wasla.Web.Ui;

namespace Wasla.Web.Models.Dashboard;

/// <summary>What a new business does next: one step at a time.</summary>
public enum DashboardStartStep
{
    ConnectPlatform = 1,
    ConnectPrinter = 2
}

public sealed class DashboardViewModel
{
    public int TodayOrderCount { get; set; }
    /// <summary>The value of every order placed today, in any status, cancellations included (WAS-182). Not revenue.</summary>
    public decimal TodayOrderValue { get; set; }
    public int ActiveOrderCount { get; set; }
    public int CancelledOrderCount { get; set; }

    public List<RecentOrderRow> RecentOrders { get; set; } = new();
    public List<PlatformSummaryRow> PlatformSummary { get; set; } = new();

    /// <summary>The one step the start card offers this user; null without a card.</summary>
    public DashboardStartStep? StartStep { get; set; }

    /// <summary>Set when there is no order at all and no platform is connected (WAS-291).</summary>
    public NoPlatformNotice? NoPlatform { get; set; }

    /// <summary>Refund requests that wait for the restaurant's answer (WAS-379).</summary>
    public IReadOnlyList<OrderRefundNotice> WaitingRefunds { get; set; } = [];

    public sealed class RecentOrderRow
    {
        public Guid Id { get; set; }
        public FoodPlatform Platform { get; set; }
        public string ExternalOrderCode { get; set; } = string.Empty;

        /// <summary>The restaurant's own number for the order (WAS-358); null for an order stored without one.</summary>
        public int? WaslaOrderNumber { get; set; }

        /// <summary>The platform's short code for the order (WAS-353), when it sent one.</summary>
        public string? ShortOrderCode { get; set; }

        public OrderCodeDisplay Codes => OrderCodeDisplay.For(WaslaOrderNumber, ExternalOrderCode, ShortOrderCode);

        public OrderStatus Status { get; set; }
        public string CustomerName { get; set; } = string.Empty;

        /// <summary>Wasla removed the order's customer data (WAS-369); the cell says so instead of a name.</summary>
        public bool CustomerDataRemoved { get; set; }

        public decimal TotalAmount { get; set; }
        /// <summary>Operational order time (UTC, WAS-125): the provider's creation time, otherwise the import time.</summary>
        public DateTime OrderedAtUtc { get; set; }

        /// <summary>False when <see cref="OrderedAtUtc"/> is Wasla's import time because the provider sent none.</summary>
        public bool OrderedAtIsFromPlatform { get; set; }

        /// <summary>Where the order's refund request stands (WAS-379); null without one.</summary>
        public OrderRefundState? RefundState { get; set; }
    }

    public sealed class PlatformSummaryRow
    {
        public FoodPlatform Platform { get; set; }
        public int Count { get; set; }
        public decimal OrderValue { get; set; }
    }
}

