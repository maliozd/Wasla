using System.Text.Json;
using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Enums;
using Wasla.PrintBridge.Localization;
using Wasla.PrintBridge.Options;
using Wasla.PrintBridge.Printing;
using Wasla.PrintBridge.Printing.Imaging;
using Wasla.PrintBridge.Services;

namespace Wasla.PrintBridge.WebShell;

/// <summary>
/// The sample receipt beside the receipt settings (WAS-396): an invented order, made by what prints. Only the page gets it.
/// It is no print job and reaches no printer, queue, history or server.
/// </summary>
/// <param name="time">Whose day the order came in; the system's when null.</param>
public sealed class ShellReceiptSample(PrintBridgeLocalizer localizer, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <param name="settings">The settings as the page shows them, saved or not.</param>
    /// <param name="form">One of <see cref="ReceiptForms"/>: the paper of the picture, or the text receipt.</param>
    /// <param name="restaurantName">The restaurant's own name; it is the only thing here that is not invented.</param>
    public PrintBridgeReceiptCopy Draw(ShellReceiptSettings settings, string form, string? restaurantName)
    {
        var payload = JsonSerializer.Serialize(Order(settings, restaurantName));
        var image = ReceiptForms.PaperOf(form) is { } paper ? new ReceiptImageRenderer(_time).Render(payload, paper) : null;
        return new PrintBridgeReceiptCopy(
            new ReceiptFormatter(_time).Format(payload),
            image is null ? null : new PrintBridgeReceiptPicture(image.Width, image.Height, image.Rows(0, image.Height).ToArray()));
    }

    /// <summary>
    /// Every part that can be switched off has something to say. The time stands still, so two drawings differ only by what
    /// was changed between them: the page looks for that place.
    /// </summary>
    private ReceiptPayload Order(ShellReceiptSettings settings, string? restaurantName)
    {
        bool Shows(string field) => settings.Shown.Contains(field, StringComparer.Ordinal);
        return new ReceiptPayload
        {
            TenantDisplayName = restaurantName,
            Platform = nameof(FoodPlatform.TrendyolYemek),
            WaslaOrderNumber = 48,
            ExternalOrderCode = "11900000001",
            ShortOrderCode = "1E1",
            ReceivedAtUtc = _time.GetUtcNow().UtcDateTime.Date.AddHours(16).AddMinutes(42),
            FulfillmentMode = nameof(OrderFulfillmentMode.RestaurantCourier),
            CustomerName = localizer["ReceiptSample.CustomerName"],
            CustomerPhone = "0532 000 00 00",
            DeliveryAddress = localizer["ReceiptSample.Address"],
            DeliveryAddressDirections = localizer["ReceiptSample.AddressDirections"],
            CustomerNote = localizer["ReceiptSample.OrderNote"],
            Items =
            [
                new()
                {
                    ProductName = localizer["ReceiptSample.Product"],
                    Quantity = 2,
                    LineTotal = 300,
                    Notes = localizer["ReceiptSample.ProductNote"],
                    Options = [new() { Name = localizer["ReceiptSample.ProductOption"], Price = 15 }]
                },
                new() { ProductName = localizer["ReceiptSample.SecondProduct"], Quantity = 1, LineTotal = 40 }
            ],
            Subtotal = 340,
            DeliveryFee = 29.90m,
            DiscountAmount = 40,
            TotalAmount = 329.90m,
            PaymentMethod = localizer["ReceiptSample.Payment"],
            Template = new ReceiptTemplatePayload
            {
                Language = settings.Language,
                HeaderText = settings.HeaderText,
                FooterText = settings.FooterText,
                TextSize = settings.TextSize,
                ShowWaslaLogo = Shows(ReceiptFieldNames.WaslaLogo),
                ShowRestaurantName = Shows(ReceiptFieldNames.RestaurantName),
                ShowPlatformName = Shows(ReceiptFieldNames.PlatformName),
                ShowReceivedTime = Shows(ReceiptFieldNames.ReceivedTime),
                ShowPaymentMethod = Shows(ReceiptFieldNames.PaymentMethod),
                ShowCustomerName = Shows(ReceiptFieldNames.CustomerName),
                ShowCustomerPhone = Shows(ReceiptFieldNames.CustomerPhone),
                ShowDeliveryAddress = Shows(ReceiptFieldNames.DeliveryAddress),
                ShowProductNotes = Shows(ReceiptFieldNames.ProductNotes),
                ShowProductOptions = Shows(ReceiptFieldNames.ProductOptions),
                ShowSubtotal = Shows(ReceiptFieldNames.Subtotal),
                ShowDiscount = Shows(ReceiptFieldNames.Discount),
                ShowDeliveryFee = Shows(ReceiptFieldNames.DeliveryFee),
                ShowFooterMessage = Shows(ReceiptFieldNames.FooterMessage)
            }
        };
    }
}
