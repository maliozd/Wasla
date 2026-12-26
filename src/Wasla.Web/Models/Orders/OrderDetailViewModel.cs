using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.Web.Models.Orders;

public sealed class OrderDetailViewModel
{
    public Guid Id { get; set; }
    public FoodPlatform Platform { get; set; }
    public string ExternalOrderId { get; set; } = string.Empty;
    public string ExternalOrderCode { get; set; } = string.Empty;

    /// <summary>The restaurant's own number for the order (WAS-358); null for an order stored without one.</summary>
    public int? WaslaOrderNumber { get; set; }

    /// <summary>The platform's short code for the order (WAS-353), when it sent one.</summary>
    public string? ShortOrderCode { get; set; }

    public OrderCodeDisplay Codes => OrderCodeDisplay.For(WaslaOrderNumber, ExternalOrderCode, ShortOrderCode);

    public OrderStatus Status { get; set; }

    /// <summary>The automatic accept's result is unknown (WAS-178): the operator notice replaces Approve and Reject.</summary>
    public bool AutoApproveUnconfirmed { get; set; }

    /// <summary>Who takes the order to the customer (WAS-318); a customer pickup is marked "Gel Al".</summary>
    public OrderFulfillmentMode? FulfillmentMode { get; set; }

    /// <summary>The code the customer gives to collect a pickup order (WAS-320), when the platform sent one.</summary>
    public string? PickupCode { get; set; }

    /// <summary>When the customer is expected to collect a pickup order (UTC), when the platform stated it.</summary>
    public DateTime? PickupAtUtc { get; set; }

    public string CustomerName { get; set; } = string.Empty;
    public string CustomerPhone { get; set; } = string.Empty;
    public string CustomerAddress { get; set; } = string.Empty;

    /// <summary>Directions to the delivery address; shown under the address when the platform sent them (WAS-330).</summary>
    public string? CustomerAddressDirections { get; set; }

    /// <summary>The code to enter after dialling <see cref="CustomerPhone"/>; null when the platform sent none (WAS-330).</summary>
    public string? CustomerCallCode { get; set; }

    /// <summary>
    /// Trendyol GO never sends the customer's own number: <see cref="CustomerPhone"/> is its call-centre or pool number,
    /// reached with <see cref="CustomerCallCode"/>, so the screens show it as "Call: … · Code: …" (WAS-330).
    /// </summary>
    public bool PhoneIsPlatformCallLine => Platform == FoodPlatform.TrendyolYemek;

    public string? CustomerNote { get; set; }

    public decimal TotalAmount { get; set; }
    public decimal DeliveryFee { get; set; }
    public decimal ServiceFee { get; set; }

    public PaymentMethod PaymentMethod { get; set; }

    /// <summary>The provider's creation time; null when it sent none (WAS-125).</summary>
    public DateTime? CreatedAtPlatformUtc { get; set; }

    /// <summary>The provider's latest modification time, when it sends one.</summary>
    public DateTime? PlatformModifiedAtUtc { get; set; }

    /// <summary>Operational order time: <see cref="CreatedAtPlatformUtc"/>, otherwise <see cref="ReceivedAtUtc"/>.</summary>
    public DateTime OrderedAtUtc { get; set; }

    /// <summary>When Wasla first stored the order.</summary>
    public DateTime ReceivedAtUtc { get; set; }
    public DateTime ReceivedAtLocal { get; set; }

    /// <summary>When Wasla last wrote a change to the order, from synchronization or an operator.</summary>
    public DateTime LastChangedAtUtc { get; set; }

    public bool OrderedAtIsFromPlatform => CreatedAtPlatformUtc.HasValue;
    public DateTime? AcceptedAtUtc { get; set; }
    public DateTime? AcceptedAtLocal { get; set; }

    /// <summary>When the order was delivered or collected, as stored on the order; null otherwise.</summary>
    public DateTime? DeliveredAtUtc { get; set; }

    /// <summary>When the order was cancelled, as stored on the order; null otherwise.</summary>
    public DateTime? CancelledAtUtc { get; set; }

    /// <summary>
    /// The order's newest receipt jobs, newest first, for the details page's history (WAS-348). Empty on the Live Screen
    /// panel and for a user who may not print, who does not see receipt history.
    /// </summary>
    public IReadOnlyList<Wasla.Application.Abstractions.Printing.OrderReceiptJobDto> ReceiptJobs { get; set; } = [];

    public string BackUrl { get; set; } = "/orders";

    /// <summary>A receipt job for this order is Pending or Printing, so manual printing is blocked.</summary>
    public bool ReceiptPrintInProgress { get; set; }

    /// <summary>A previous receipt job finished as Printed or Failed, so the action becomes a reprint.</summary>
    public bool ReceiptCanReprint { get; set; }

    /// <summary>Status of the order's newest receipt job, or null without one.</summary>
    public PrintJobStatus? ReceiptLatestStatus { get; set; }

    /// <summary>Order-scoped receipt version the print state was read at.</summary>
    public long ReceiptPrintVersion { get; set; }

    public List<ItemRow> Items { get; set; } = new();

    public sealed class ItemRow
    {
        public string ProductName { get; set; } = string.Empty;
        public int Quantity { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal TotalPrice { get; set; }
        public string? Notes { get; set; }
        public List<OptionRow> Options { get; set; } = new();
    }

    public sealed class OptionRow
    {
        public string Name { get; set; } = string.Empty;
        public decimal Price { get; set; }
    }
}

