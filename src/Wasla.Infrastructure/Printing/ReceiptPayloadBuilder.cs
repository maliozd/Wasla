using System.Text.Json;
using System.Text.Json.Serialization;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;
using Wasla.Application.Printing;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;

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
    /// <param name="replacesAnother">The order changed after an earlier receipt (<see cref="ChangedReceipts"/>).</param>
    public static string Build(
        Order order,
        string? tenantDisplayName,
        ReceiptTemplateSettings? template = null,
        bool replacesAnother = false)
    {
        var address = NullIfEmpty(order.CustomerAddress);
        var directions = NullIfEmpty(order.CustomerAddressDirections);
        var totalRows = OrderTotalRows.For(order, out var subtotal);
        // WAS-375: the platform took products out without saying what the order costs now. The stored amounts are the earlier
        // ones, so the receipt has none; every Print Bridge leaves the total out when it is 0.
        var amountsAreUnknown = order.ItemRemovalState == OrderItemRemovalState.AmountsUnknown;
        if (amountsAreUnknown)
            (totalRows, subtotal) = (default, null);
        var lineAmounts = OrderTotalRows.LineAmounts(order);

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
            PreOrder = order.IsPreOrder ? PreOrderOf(order) : null,
            Changed = replacesAnother ? ChangeOf(order) : null,
            FulfillmentMode = order.FulfillmentMode?.ToString(),
            CustomerName = NullIfEmpty(order.CustomerName),
            CustomerPhone = NullIfEmpty(order.CustomerPhone),
            DeliveryAddress = AddressWithDirections(address, directions),
            DeliveryAddressWithoutDirections = directions is null ? null : address ?? string.Empty,
            DeliveryAddressDirections = directions,
            DeliveryAddressDirectionsLabel = directions is not null && AddressDirectionsWording.IsCourierNote(order.Platform)
                ? ReceiptLabelLocalizer.GetLabel(ReceiptLanguageCodes.Normalize(template?.ReceiptLanguage), ReceiptLabelLocalizer.CourierNote)
                : null,
            CustomerDoorCode = NullIfEmpty(order.CustomerDoorCode),
            CustomerCallCode = NullIfEmpty(order.CustomerCallCode),
            CustomerNote = NullIfEmpty(order.CustomerNote),
            Subtotal = subtotal > 0 ? subtotal : null,
            DeliveryFee = order.DeliveryFee > 0 && !totalRows.DeliveryFeeOutsideTotal && !amountsAreUnknown ? order.DeliveryFee : null,
            DeliveryFeeOutsideTotal = totalRows.DeliveryFeeOutsideTotal ? order.DeliveryFee : null,
            DiscountAmount = totalRows.Discount,
            VatAmount = totalRows.Vat,
            TotalAmount = amountsAreUnknown ? 0m : order.TotalAmount,
            PaymentMethod = ReceiptPaymentTexts.For(order, template?.ReceiptLanguage),
            Template = template is null ? null : MapTemplate(template, order),
            Items = order.Items.Select((item, line) => new ReceiptItemSnapshot
            {
                ProductName = item.ProductName,
                Quantity = item.Quantity,
                UnitPrice = item.UnitPrice,
                LineTotal = lineAmounts[line].Line,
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

    private static ReceiptTemplatePayload MapTemplate(ReceiptTemplateSettings template, Order order) =>
        new()
        {
            HeaderText = template.ReceiptHeaderText,
            FooterText = template.ReceiptFooterText,
            ShowWaslaLogo = template.ShowWaslaLogo,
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
            // Whoever hands the order over must know what to collect (WAS-394). Decided here and not in Print Bridge, so every
            // installed version prints the line.
            ShowPaymentMethod = template.ShowPaymentMethod || OrderPaymentWordings.IsToCollect(order.PaymentMethod, order.PaymentStatus),
            ShowFooterMessage = template.ShowFooterMessage,
            Language = template.ReceiptLanguage,
            TextSize = template.ReceiptTextSize
        };

    /// <summary>
    /// The address in one text, as Yemeksepeti receipts printed it before the directions became a field of their own
    /// (WAS-330).
    /// </summary>
    private static string? AddressWithDirections(string? address, string? directions) =>
        address is null ? directions : directions is null ? address : $"{address} / {directions}";

    private static PreOrderSnapshot PreOrderOf(Order order)
    {
        var time = OrderRequestedTime.For(order.FulfillmentMode, order.ExpectedDeliveryAt, order.CourierPickupAt, order.PickupAt);
        return new PreOrderSnapshot { RequestedAtUtc = time?.AtUtc, Kind = time?.Kind.ToString() };
    }

    private static ChangeSnapshot ChangeOf(Order order) => new()
    {
        ChangedAtUtc = order.ItemsChangedAt,
        RemovedItems = OrderItemRemovals.Read<OrderRemovedItem>(order.RemovedItemsJson)
            .Select(item => new RemovedItemSnapshot { ProductName = item.ProductName, Quantity = item.Quantity })
            .ToList()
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

        /// <summary>
        /// Only for a pre-order: Print Bridge marks it near the top of the receipt, and no template setting hides that. The
        /// time goes as UTC, because whether it is today is decided when the receipt is printed. A Print Bridge that does
        /// not know this property skips it and prints the order like any other.
        /// </summary>
        public PreOrderSnapshot? PreOrder { get; init; }

        /// <summary>
        /// WAS-375: only for a receipt that replaces one with products that are no longer in the order. Print Bridge marks it
        /// at the top and lists what was taken out; no template setting hides either. A Print Bridge that does not know this
        /// property skips it and prints the order as it is now.
        /// </summary>
        public ChangeSnapshot? Changed { get; init; }

        /// <summary>
        /// WAS-332: who takes the order to the customer, the name of the <see cref="Domain.Enums.OrderFulfillmentMode"/>; left
        /// out when the platform did not say. The receipt Print Bridge draws names the platform's courier or a customer
        /// pickup. A Print Bridge that does not know this property skips it, and the text receipt does not print it.
        /// </summary>
        public string? FulfillmentMode { get; init; }

        public string? CustomerName { get; init; }
        public string? CustomerPhone { get; init; }

        /// <summary>
        /// The address with its directions joined. A Print Bridge that does not know the two properties below skips them
        /// and prints this one, so its receipts keep the directions, under the same <c>ShowDeliveryAddress</c> setting.
        /// </summary>
        public string? DeliveryAddress { get; init; }

        /// <summary>
        /// The address alone, only beside <see cref="DeliveryAddressDirections"/>: Print Bridge prints it instead of
        /// <see cref="DeliveryAddress"/>, so the directions are not printed twice. Empty when the order has directions and
        /// no address.
        /// </summary>
        public string? DeliveryAddressWithoutDirections { get; init; }

        /// <summary>
        /// WAS-330: the address directions, printed under the address with their own label while the template's
        /// <c>ShowDeliveryAddress</c> is on.
        /// </summary>
        public string? DeliveryAddressDirections { get; init; }

        /// <summary>
        /// WAS-394: the label of <see cref="DeliveryAddressDirections"/> in the receipt's language, without a colon, only when
        /// it is not Print Bridge's own "address directions": Yemeksepeti's text is a note for the courier. A Print Bridge
        /// that does not know this property skips it and prints its own label.
        /// </summary>
        public string? DeliveryAddressDirectionsLabel { get; init; }

        /// <summary>
        /// The code to type or the name to ring at the door, printed under the address. Follows <c>ShowDeliveryAddress</c>.
        /// </summary>
        public string? CustomerDoorCode { get; init; }

        /// <summary>
        /// WAS-330: the code to enter after dialling <see cref="CustomerPhone"/> (Trendyol GO), printed under the phone.
        /// Follows <c>ShowCustomerPhone</c>, like the phone. A Print Bridge that does not know this property skips it and
        /// prints no code.
        /// </summary>
        public string? CustomerCallCode { get; init; }

        /// <summary>
        /// The customer's note for the whole order, printed above the products. Follows <c>ShowProductNotes</c>, like the
        /// products' own notes (<see cref="ReceiptItemSnapshot.Notes"/>). A Print Bridge that does not know this property
        /// skips it and prints no order note.
        /// </summary>
        public string? CustomerNote { get; init; }

        /// <summary>
        /// What the products come to with their paid extras, by the rule of the rows (<see cref="OrderTotalRows"/>); left out
        /// when that rule cannot tell it. Print Bridge then prints no subtotal.
        /// </summary>
        public decimal? Subtotal { get; init; }
        public decimal? DeliveryFee { get; init; }

        /// <summary>
        /// WAS-355: the delivery fee of an order whose total does not contain it (<see cref="OrderTotalRows"/>), instead of
        /// <see cref="DeliveryFee"/>: Print Bridge prints it below the total and says so. Follows <c>ShowDeliveryFee</c>. A
        /// Print Bridge that does not know this property skips it, so its lines still add up to the total.
        /// </summary>
        public decimal? DeliveryFeeOutsideTotal { get; init; }

        /// <summary>
        /// The discount row the screens show above the total (<see cref="OrderTotalRows"/>), a positive amount that Print
        /// Bridge prints with a minus; left out when they show none. Follows <c>ShowDiscount</c>. A Print Bridge that does
        /// not know this property skips it and prints no discount.
        /// </summary>
        public decimal? DiscountAmount { get; init; }

        /// <summary>The VAT row by the same rule. Follows <c>ShowSubtotal</c>.</summary>
        public decimal? VatAmount { get; init; }

        public decimal TotalAmount { get; init; }

        /// <summary>What the payment line prints, as it is, in every Print Bridge version (<see cref="ReceiptPaymentTexts"/>).</summary>
        public string? PaymentMethod { get; init; }

        public ReceiptTemplatePayload? Template { get; init; }
        public List<ReceiptItemSnapshot> Items { get; init; } = [];
    }

    private sealed class ChangeSnapshot
    {
        public DateTime? ChangedAtUtc { get; init; }
        public List<RemovedItemSnapshot> RemovedItems { get; init; } = [];
    }

    private sealed class RemovedItemSnapshot
    {
        public string ProductName { get; init; } = string.Empty;
        public int Quantity { get; init; }
    }

    private sealed class PreOrderSnapshot
    {
        /// <summary>The time the order is wanted for (<see cref="OrderRequestedTime"/>); left out when none was stated.</summary>
        public DateTime? RequestedAtUtc { get; init; }

        /// <summary>The name of the <see cref="OrderRequestedTimeKind"/>: what happens at that time.</summary>
        public string? Kind { get; init; }
    }

    private sealed class ReceiptTemplatePayload
    {
        public string? HeaderText { get; init; }
        public string? FooterText { get; init; }
        public bool ShowWaslaLogo { get; init; } = true;
        public bool ShowRestaurantName { get; init; } = true;
        public bool ShowPlatformName { get; init; } = true;
        public bool ShowReceivedTime { get; init; } = true;
        public bool ShowCustomerName { get; init; } = true;
        public bool ShowCustomerPhone { get; init; } = true;
        public bool ShowDeliveryAddress { get; init; } = true;
        public bool ShowProductNotes { get; init; } = true;
        public bool ShowProductOptions { get; init; } = true;
        public bool ShowSubtotal { get; init; } = true;
        public bool ShowDiscount { get; init; } = true;
        public bool ShowDeliveryFee { get; init; } = true;
        public bool ShowPaymentMethod { get; init; }
        public bool ShowFooterMessage { get; init; } = true;
        public string Language { get; init; } = ReceiptLanguageCodes.Turkish;

        /// <summary>One of <see cref="ReceiptTextSizes"/>. A Print Bridge that does not know it skips it and prints Normal.</summary>
        public string TextSize { get; init; } = ReceiptTextSizes.Normal;
    }

    private sealed class ReceiptItemSnapshot
    {
        public string ProductName { get; init; } = string.Empty;
        public int Quantity { get; init; }

        /// <summary>The platform's price of one unit, without paid extras on Yemeksepeti. No Print Bridge prints it.</summary>
        public decimal UnitPrice { get; init; }

        /// <summary>
        /// WAS-408: what the line adds to the total, its paid extras included (<see cref="OrderTotalRows.LineAmounts"/>), so
        /// the printed lines come to <see cref="ReceiptPayloadSnapshot.Subtotal"/>. An extra's own price stands beside its
        /// name for information. Without paid extras beside the line it is the stored amount, unchanged.
        /// </summary>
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
