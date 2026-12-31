using System.Text.Json;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;
using Wasla.Application.Printing;

namespace Wasla.PrintBridge.Printing;

/// <summary>
/// A receipt job's payload as this version reads it, for the text receipt (<see cref="ReceiptFormatter"/>) and the image
/// receipt (<see cref="Imaging.ReceiptImageRenderer"/>) alike. The server writes it (<c>ReceiptPayloadBuilder</c>) and only
/// ever adds properties: one this class does not know is skipped, and one an older server did not send keeps its default.
/// </summary>
internal sealed class ReceiptPayload
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public string? TenantDisplayName { get; set; }
    public string? Platform { get; set; }
    public string? PlatformDisplayName { get; set; }
    public string? ExternalOrderId { get; set; }
    public string? ExternalOrderCode { get; set; }
    public string? ShortOrderCode { get; set; }
    public int? WaslaOrderNumber { get; set; }
    public DateTime ReceivedAtUtc { get; set; }
    public PreOrderPayload? PreOrder { get; set; }
    public ChangedPayload? Changed { get; set; }

    /// <summary>
    /// Who takes the order to the customer, the name of an <c>OrderFulfillmentMode</c> (WAS-332). Null from an older server
    /// and when the platform did not say. Only the image receipt prints it.
    /// </summary>
    public string? FulfillmentMode { get; set; }

    public string? CustomerName { get; set; }
    public string? CustomerPhone { get; set; }
    public string? CustomerCallCode { get; set; }
    public string? DeliveryAddress { get; set; }
    public string? DeliveryAddressWithoutDirections { get; set; }
    public string? DeliveryAddressDirections { get; set; }

    /// <summary>
    /// The label of <see cref="DeliveryAddressDirections"/> in the receipt's language, without a colon, only when it is not
    /// "address directions": a Yemeksepeti order's text is a note for the courier (WAS-394). Only the text receipt has a
    /// label there; the image receipt prints the text under the address without one.
    /// </summary>
    public string? DeliveryAddressDirectionsLabel { get; set; }
    public string? CustomerDoorCode { get; set; }
    public string? CustomerNote { get; set; }
    public decimal? Subtotal { get; set; }
    public decimal? DeliveryFee { get; set; }
    public decimal? DeliveryFeeOutsideTotal { get; set; }
    public decimal? DiscountAmount { get; set; }
    public decimal? VatAmount { get; set; }
    public decimal TotalAmount { get; set; }
    public string? PaymentMethod { get; set; }
    public ReceiptTemplatePayload? Template { get; set; }
    public List<ReceiptItem>? Items { get; set; }

    /// <summary>Null for a payload that is not a receipt's JSON.</summary>
    public static ReceiptPayload? Read(string payloadJson)
    {
        try
        {
            return JsonSerializer.Deserialize<ReceiptPayload>(payloadJson, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether an optional part is printed. Every part is, in a payload without a template.</summary>
    public bool Shows(Func<ReceiptTemplatePayload, bool> part) => Template is null || part(Template);

    public string ResolveLanguage() =>
        string.IsNullOrWhiteSpace(Template?.Language) ? ReceiptLanguageCodes.Turkish : ReceiptLanguageCodes.Normalize(Template.Language);

    /// <summary>The restaurant's own header text, otherwise its name while the template shows it.</summary>
    public string? ResolveHeader()
    {
        if (!string.IsNullOrWhiteSpace(Template?.HeaderText))
            return Template.HeaderText.Trim();
        return Shows(t => t.ShowRestaurantName) && !string.IsNullOrWhiteSpace(TenantDisplayName) ? TenantDisplayName.Trim() : null;
    }

    public string? ResolveFooter() =>
        string.IsNullOrWhiteSpace(Template?.FooterText) ? null : Template.FooterText.Trim();

    /// <summary>
    /// The server's name for the platform (<c>platformDisplayName</c>, WAS-327). A payload from a server before WAS-327
    /// has only the enum name: it prints the name <see cref="ReceiptPlatformNames"/> gives it, or the value as it is.
    /// </summary>
    public string? ResolvePlatformName()
    {
        if (!string.IsNullOrWhiteSpace(PlatformDisplayName))
            return PlatformDisplayName.Trim();
        if (string.IsNullOrWhiteSpace(Platform))
            return null;
        return ReceiptPlatformNames.Find(Platform) ?? Platform.Trim();
    }

    /// <summary>
    /// The lines of a customer's own text, without empty ones. The text receipt goes to the printer as RAW data, so every
    /// other control character becomes a space: it could be read as a printer command.
    /// </summary>
    public static string[] PrintableLines(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.ReplaceLineEndings("\n")
                .Split('\n')
                .Select(line => string.Concat(line.Select(c => char.IsControl(c) ? ' ' : c)).Trim())
                .Where(line => line.Length > 0)
                .ToArray();
}

internal sealed class ChangedPayload
{
    public DateTime? ChangedAtUtc { get; set; }
    public List<ReceiptItem>? RemovedItems { get; set; }
}

internal sealed class PreOrderPayload
{
    public DateTimeOffset? RequestedAtUtc { get; set; }
    public string? Kind { get; set; }

    /// <summary>Null for a kind this version does not know, so the receipt still prints the time.</summary>
    public OrderRequestedTimeKind? KnownKind() =>
        Enum.TryParse<OrderRequestedTimeKind>(Kind, out var known) && Enum.IsDefined(known) ? known : null;
}

internal sealed class ReceiptTemplatePayload
{
    public string? HeaderText { get; set; }
    public string? FooterText { get; set; }
    public string? Language { get; set; }

    /// <summary>
    /// WAS-80: the small Wasla logo at the top of the image receipt. On until somebody switches it off, so also for a
    /// payload from a server that does not know it.
    /// </summary>
    public bool ShowWaslaLogo { get; set; } = true;

    /// <summary>
    /// One of <see cref="ReceiptTextSizes"/>, only for the image receipt. Text, so a value this version does not know is
    /// Normal and the receipt is still read.
    /// </summary>
    public string? TextSize { get; set; }

    /// <summary>One of <see cref="ReceiptTextWeights"/>, likewise.</summary>
    public string? TextWeight { get; set; }

    public bool ShowRestaurantName { get; set; } = true;
    public bool ShowPlatformName { get; set; } = true;
    public bool ShowReceivedTime { get; set; } = true;
    public bool ShowCustomerName { get; set; } = true;
    public bool ShowCustomerPhone { get; set; } = true;
    public bool ShowDeliveryAddress { get; set; } = true;
    public bool ShowProductNotes { get; set; } = true;
    public bool ShowProductOptions { get; set; } = true;
    public bool ShowSubtotal { get; set; } = true;
    public bool ShowDiscount { get; set; } = true;
    public bool ShowDeliveryFee { get; set; } = true;
    public bool ShowPaymentMethod { get; set; }
    public bool ShowFooterMessage { get; set; } = true;
}

internal sealed class ReceiptItem
{
    public string ProductName { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal LineTotal { get; set; }
    public string? Notes { get; set; }
    public List<ReceiptItemOption>? Options { get; set; }
}

internal sealed class ReceiptItemOption
{
    public string Name { get; set; } = string.Empty;
    public decimal Price { get; set; }
}
