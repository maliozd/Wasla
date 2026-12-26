using System.Text.Json;
using System.Text.Json.Serialization;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;
using Wasla.Application.Printing;
using Wasla.Domain.Entities.TenantDb;

namespace Wasla.Infrastructure.Printing;

internal static class ReceiptPayloadBuilder
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Items and options are written in the order they were loaded; callers load them with
    /// <see cref="Persistence.Tenant.OrderItemOrdering.IncludeItemsInSequence"/> so the receipt matches the screens.
    /// </summary>
    public static string Build(
        Order order,
        string? tenantDisplayName,
        ReceiptTemplateSettings? template = null)
    {
        var subtotal = order.Items.Sum(i => i.TotalPrice);

        var payload = new ReceiptPayloadSnapshot
        {
            TenantDisplayName = string.IsNullOrWhiteSpace(tenantDisplayName) ? null : tenantDisplayName.Trim(),
            Platform = order.Platform.ToString(),
            PlatformDisplayName = ReceiptPlatformNames.Get(order.Platform),
            ExternalOrderId = NullIfEmpty(order.ExternalOrderId),
            ExternalOrderCode = NullIfEmpty(order.ExternalOrderCode),
            ShortOrderCode = ShortOrderCodes.ApartFrom(order.ExternalOrderCode, order.ShortOrderCode),
            WaslaOrderNumber = order.WaslaOrderNumber,
            ReceivedAtUtc = order.ReceivedAt,
            CustomerName = NullIfEmpty(order.CustomerName),
            CustomerPhone = NullIfEmpty(order.CustomerPhone),
            DeliveryAddress = NullIfEmpty(order.CustomerAddress),
            DeliveryAddressDirections = NullIfEmpty(order.CustomerAddressDirections),
            CustomerCallCode = NullIfEmpty(order.CustomerCallCode),
            Subtotal = subtotal > 0 ? subtotal : null,
            DeliveryFee = order.DeliveryFee > 0 ? order.DeliveryFee : null,
            TotalAmount = order.TotalAmount,
            PaymentMethod = order.PaymentMethod == Domain.Enums.PaymentMethod.Unknown
                ? null
                : order.PaymentMethod.ToString(),
            Template = template is null ? null : MapTemplate(template),
            Items = order.Items.Select(item => new ReceiptItemSnapshot
            {
                ProductName = item.ProductName,
                Quantity = item.Quantity,
                UnitPrice = item.UnitPrice,
                LineTotal = item.TotalPrice,
                Notes = NullIfEmpty(item.Notes),
                Options = item.Options.Count == 0
                    ? null
                    : item.Options.Select(o => new ReceiptItemOptionSnapshot
                    {
                        Name = o.Name,
                        Price = o.Price
                    }).ToList()
            }).ToList()
        };

        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    private static ReceiptTemplatePayload MapTemplate(ReceiptTemplateSettings template) =>
        new()
        {
            HeaderText = template.ReceiptHeaderText,
            FooterText = template.ReceiptFooterText,
            ShowRestaurantName = template.ShowRestaurantName,
            ShowPlatformName = template.ShowPlatformName,
            ShowReceivedTime = template.ShowReceivedTime,
            ShowCustomerName = template.ShowCustomerName,
            ShowCustomerPhone = template.ShowCustomerPhone,
            ShowDeliveryAddress = template.ShowDeliveryAddress,
            ShowProductNotes = template.ShowProductNotes,
            ShowProductOptions = template.ShowProductOptions,
            ShowSubtotal = template.ShowSubtotal,
            ShowDiscount = template.ShowDiscount,
            ShowDeliveryFee = template.ShowDeliveryFee,
            ShowPaymentMethod = template.ShowPaymentMethod,
            ShowFooterMessage = template.ShowFooterMessage,
            Language = template.ReceiptLanguage
        };

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class ReceiptPayloadSnapshot
    {
        public string? TenantDisplayName { get; init; }
        /// <summary>
        /// The enum name. Print Bridge's job history looks its own text up by it, and Print Bridge before WAS-327 prints
        /// it on the receipt, so it keeps this value.
        /// </summary>
        public string Platform { get; init; } = string.Empty;

        /// <summary>
        /// WAS-327: the name the receipt prints (<see cref="ReceiptPlatformNames"/>). Print Bridge before WAS-327 ignores
        /// this property (unknown JSON properties are skipped) and prints <see cref="Platform"/> as before.
        /// </summary>
        public string PlatformDisplayName { get; init; } = string.Empty;

        public string? ExternalOrderId { get; init; }
        public string? ExternalOrderCode { get; init; }

        /// <summary>
        /// WAS-353: the platform's short order code, left out when there is none apart from <see cref="ExternalOrderCode"/>,
        /// which stays the order number. A Print Bridge that does not know this property skips it (unknown JSON properties
        /// are skipped) and prints the number as before.
        /// </summary>
        public string? ShortOrderCode { get; init; }

        /// <summary>
        /// WAS-358: the restaurant's own number, left out for an order without one. Print Bridge prints it as the order
        /// line with the platform's codes below. A Print Bridge that does not know this property skips it and prints
        /// <see cref="ExternalOrderCode"/> as before.
        /// </summary>
        public int? WaslaOrderNumber { get; init; }

        public DateTime ReceivedAtUtc { get; init; }
        public string? CustomerName { get; init; }
        public string? CustomerPhone { get; init; }
        public string? DeliveryAddress { get; init; }

        /// <summary>
        /// WAS-330: the address directions. Like the address, a formatter prints them only while the template's
        /// <c>ShowDeliveryAddress</c> is on. Print Bridge does not print them yet (layout D2, WAS-332): it ignores this
        /// property (unknown JSON properties are skipped).
        /// </summary>
        public string? DeliveryAddressDirections { get; init; }

        /// <summary>
        /// WAS-330: the code to enter after dialling <see cref="CustomerPhone"/> (Trendyol GO). Follows
        /// <c>ShowCustomerPhone</c>, like the phone. Print Bridge does not print it yet (WAS-332) and ignores it.
        /// </summary>
        public string? CustomerCallCode { get; init; }

        public decimal? Subtotal { get; init; }
        public decimal? DeliveryFee { get; init; }
        public decimal TotalAmount { get; init; }
        public string? PaymentMethod { get; init; }
        public ReceiptTemplatePayload? Template { get; init; }
        public List<ReceiptItemSnapshot> Items { get; init; } = [];
    }

    private sealed class ReceiptTemplatePayload
    {
        public string? HeaderText { get; init; }
        public string? FooterText { get; init; }
        public bool ShowRestaurantName { get; init; } = true;
        public bool ShowPlatformName { get; init; } = true;
        public bool ShowReceivedTime { get; init; } = true;
        public bool ShowCustomerName { get; init; } = true;
        public bool ShowCustomerPhone { get; init; } = true;
        public bool ShowDeliveryAddress { get; init; } = true;
        public bool ShowProductNotes { get; init; } = true;
        public bool ShowProductOptions { get; init; } = true;
        public bool ShowSubtotal { get; init; } = true;
        public bool ShowDiscount { get; init; }
        public bool ShowDeliveryFee { get; init; } = true;
        public bool ShowPaymentMethod { get; init; }
        public bool ShowFooterMessage { get; init; } = true;
        public string Language { get; init; } = ReceiptLanguageCodes.Turkish;
    }

    private sealed class ReceiptItemSnapshot
    {
        public string ProductName { get; init; } = string.Empty;
        public int Quantity { get; init; }
        public decimal UnitPrice { get; init; }
        public decimal LineTotal { get; init; }
        public string? Notes { get; init; }
        public List<ReceiptItemOptionSnapshot>? Options { get; init; }
    }

    private sealed class ReceiptItemOptionSnapshot
    {
        public string Name { get; init; } = string.Empty;
        public decimal Price { get; init; }
    }
}
