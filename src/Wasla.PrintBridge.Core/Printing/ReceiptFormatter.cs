using System.Globalization;
using System.Text;
using Wasla.Application.Orders;
using Wasla.Application.Printing;

namespace Wasla.PrintBridge.Printing;

public sealed class ReceiptFormatter
{
    private const int LineWidth = ReceiptPreOrderBlock.ReceiptWidth;
    private readonly TimeProvider _time;

    /// <param name="timeProvider">Whose current time decides whether a pre-order's time is today's; the system's when null.</param>
    public ReceiptFormatter(TimeProvider? timeProvider = null) => _time = timeProvider ?? TimeProvider.System;

    public string Format(string payloadJson, bool normalizeTurkishChars = true)
    {
        var payload = ReceiptPayload.Read(payloadJson);
        if (payload is null)
            return Normalize("Wasla Receipt\nInvalid payload.", normalizeTurkishChars);

        var language = payload.ResolveLanguage();
        var culture = ReceiptLabelLocalizer.GetCulture(language);
        string L(string key) => ReceiptLabelLocalizer.GetLabel(language, key);

        var sb = new StringBuilder();

        // WAS-375: first of all, so the kitchen sees that this paper replaces another one. No setting hides it.
        if (payload.Changed is not null)
        {
            foreach (var line in ReceiptPreOrderBlock.Band(L(ReceiptLabelLocalizer.ChangedOrder)))
                sb.AppendLine(line);
        }

        var header = payload.ResolveHeader();
        AppendCentered(sb, header);

        // A pre-order is marked before anything else of the order, and no setting hides it. Its frame is the separator here.
        if (payload.PreOrder is { } preOrder)
        {
            foreach (var line in ReceiptPreOrderBlock.Lines(language, preOrder.RequestedAtUtc, preOrder.KnownKind(), _time.GetUtcNow()))
                sb.AppendLine(line);
        }
        else if (!string.IsNullOrWhiteSpace(header))
            AppendSeparator(sb);

        // WAS-327: the platform's name alone, centred on its own line, with no label (owner decision 2026-12-24).
        if (payload.Shows(t => t.ShowPlatformName))
            AppendCentered(sb, payload.ResolvePlatformName());

        // WAS-358: the restaurant's own number, then the platform's codes. Wrapped, never cut: a courier asks for them.
        // An order without an own number, or a payload from an older server, prints the platform's number as before.
        var codes = OrderCodeDisplay.For(
            payload.WaslaOrderNumber, payload.ExternalOrderCode, payload.ShortOrderCode, payload.ExternalOrderId);
        if (payload.WaslaOrderNumber is not null)
        {
            AppendLine(sb, L(ReceiptLabelLocalizer.Order), codes.Main);
            AppendWrapped(sb, null, $"{L(ReceiptLabelLocalizer.PlatformCodes)}: {string.Join(" / ", codes.PlatformCodes)}");
        }
        else if (!string.IsNullOrWhiteSpace(payload.ExternalOrderCode))
            AppendLine(sb, L(ReceiptLabelLocalizer.Order), payload.ExternalOrderCode);
        else if (!string.IsNullOrWhiteSpace(payload.ExternalOrderId))
            AppendLine(sb, L(ReceiptLabelLocalizer.Order), payload.ExternalOrderId);

        if (payload.Shows(t => t.ShowReceivedTime) && payload.ReceivedAtUtc != default)
            AppendLine(sb, L(ReceiptLabelLocalizer.Received), payload.ReceivedAtUtc.ToLocalTime().ToString("g", culture));

        if (payload.Changed?.ChangedAtUtc is { } changedAt)
            AppendLine(sb, L(ReceiptLabelLocalizer.ChangedAt), changedAt.ToLocalTime().ToString("g", culture));

        // The server sends the address and its directions apart, and in deliveryAddress joined for a Print Bridge that knows
        // only that property. Without the address on its own (no directions, or an older payload) deliveryAddress is it.
        var address = payload.DeliveryAddressWithoutDirections ?? payload.DeliveryAddress;
        var directions = ReceiptPayload.PrintableLines(payload.DeliveryAddressDirections);
        var callCode = string.Join(' ', ReceiptPayload.PrintableLines(payload.CustomerCallCode));
        var doorCode = string.Join(' ', ReceiptPayload.PrintableLines(payload.CustomerDoorCode));

        var hasCustomerBlock = (payload.Shows(t => t.ShowCustomerName) && !string.IsNullOrWhiteSpace(payload.CustomerName))
            || (payload.Shows(t => t.ShowCustomerPhone) && (!string.IsNullOrWhiteSpace(payload.CustomerPhone) || callCode.Length > 0))
            || (payload.Shows(t => t.ShowDeliveryAddress) && (!string.IsNullOrWhiteSpace(address) || doorCode.Length > 0 || directions.Length > 0));

        if (hasCustomerBlock)
            AppendSeparator(sb);

        if (payload.Shows(t => t.ShowCustomerName) && !string.IsNullOrWhiteSpace(payload.CustomerName))
            AppendLine(sb, L(ReceiptLabelLocalizer.Customer), payload.CustomerName);
        if (payload.Shows(t => t.ShowCustomerPhone) && !string.IsNullOrWhiteSpace(payload.CustomerPhone))
            AppendLine(sb, L(ReceiptLabelLocalizer.Phone), payload.CustomerPhone);
        // Trendyol GO's number reaches the customer only with this code, so it is wrapped and never cut. Like on the order
        // screens, it is shown without a phone too.
        if (payload.Shows(t => t.ShowCustomerPhone) && callCode.Length > 0)
            AppendWrapped(sb, null, $"{L(ReceiptLabelLocalizer.CallCode)}: {callCode}");
        if (payload.Shows(t => t.ShowDeliveryAddress) && !string.IsNullOrWhiteSpace(address))
            AppendWrapped(sb, L(ReceiptLabelLocalizer.Address), address);
        if (payload.Shows(t => t.ShowDeliveryAddress) && doorCode.Length > 0)
            AppendWrapped(sb, null, $"{L(ReceiptLabelLocalizer.DoorCode)}: {doorCode}");
        if (payload.Shows(t => t.ShowDeliveryAddress) && directions.Length > 0)
        {
            var label = string.Join(' ', ReceiptPayload.PrintableLines(payload.DeliveryAddressDirectionsLabel));
            AppendWrapped(sb, (label.Length > 0 ? label : L(ReceiptLabelLocalizer.AddressDirections)) + ":", string.Join(' ', directions));
        }

        // The note for the whole order stands in a block of its own right above the products, so it is not taken for one
        // product's note. Never cut: it may name an allergy.
        var orderNote = ReceiptPayload.PrintableLines(payload.CustomerNote);
        if (payload.Shows(t => t.ShowProductNotes) && orderNote.Length > 0)
        {
            AppendSeparator(sb);
            AppendWrapped(sb, null, L(ReceiptLabelLocalizer.OrderNote) + ":");
            foreach (var line in orderNote)
                AppendWrapped(sb, null, line);
        }

        if (payload.Items is { Count: > 0 })
        {
            AppendSeparator(sb);
            foreach (var item in payload.Items)
            {
                var qty = item.Quantity > 0 ? item.Quantity : 1;
                AppendWrapped(sb, null, $"{qty}x {item.ProductName}");

                if (item.LineTotal > 0)
                    AppendLine(sb, "  " + L(ReceiptLabelLocalizer.Line), item.LineTotal.ToString("0.00", CultureInfo.InvariantCulture));

                if (payload.Shows(t => t.ShowProductNotes) && !string.IsNullOrWhiteSpace(item.Notes))
                    AppendWrapped(sb, "  " + L(ReceiptLabelLocalizer.Note), item.Notes);

                if (payload.Shows(t => t.ShowProductOptions) && item.Options is { Count: > 0 })
                {
                    foreach (var opt in item.Options)
                    {
                        // Invariant like every other amount here, whatever the culture of the PC that prints.
                        var price = opt.Price > 0 ? $" ({opt.Price.ToString("0.00", CultureInfo.InvariantCulture)})" : string.Empty;
                        AppendWrapped(sb, "  " + OrderItemOptionText.Sign(opt.Name), $"{opt.Name}{price}");
                    }
                }
            }
        }

        if (payload.Changed?.RemovedItems is { Count: > 0 } removedItems)
        {
            AppendSeparator(sb);
            AppendWrapped(sb, null, L(ReceiptLabelLocalizer.TakenOut) + ":");
            foreach (var item in removedItems)
                AppendWrapped(sb, null, $"{item.Quantity}x {item.ProductName}");
        }

        AppendSeparator(sb);

        if (payload.Shows(t => t.ShowSubtotal) && payload.Subtotal is > 0)
            AppendLine(sb, L(ReceiptLabelLocalizer.Subtotal), payload.Subtotal.Value.ToString("0.00", CultureInfo.InvariantCulture));

        if (payload.Shows(t => t.ShowDeliveryFee) && payload.DeliveryFee is > 0)
            AppendLine(sb, L(ReceiptLabelLocalizer.Delivery), payload.DeliveryFee.Value.ToString("0.00", CultureInfo.InvariantCulture));

        // The discount and the VAT come only when they explain why the lines above do not add up to the total
        // (OrderTotalRows). The discount has a setting of its own; the VAT goes with the subtotal.
        if (payload.Shows(t => t.ShowDiscount) && payload.DiscountAmount is > 0)
            AppendLine(sb, L(ReceiptLabelLocalizer.Discount), (-payload.DiscountAmount.Value).ToString("0.00", CultureInfo.InvariantCulture));

        if (payload.Shows(t => t.ShowSubtotal) && payload.VatAmount is > 0)
            AppendLine(sb, L(ReceiptLabelLocalizer.Vat), payload.VatAmount.Value.ToString("0.00", CultureInfo.InvariantCulture));

        if (payload.TotalAmount > 0)
            AppendLine(sb, L(ReceiptLabelLocalizer.Total), payload.TotalAmount.ToString("0.00", CultureInfo.InvariantCulture));

        // A fee the total does not contain stands below it, so the amounts above still add up (WAS-355).
        if (payload.Shows(t => t.ShowDeliveryFee) && payload.DeliveryFeeOutsideTotal is > 0)
            AppendWrapped(sb, null, $"{L(ReceiptLabelLocalizer.DeliveryOutsideTotal)}: {payload.DeliveryFeeOutsideTotal.Value.ToString("0.00", CultureInfo.InvariantCulture)}");

        // As the server wrote it, wrapped and never cut: a meal card's text names the terminal the courier needs (WAS-354).
        if (payload.Shows(t => t.ShowPaymentMethod) && !string.IsNullOrWhiteSpace(payload.PaymentMethod))
            AppendWrapped(sb, null, $"{L(ReceiptLabelLocalizer.Payment)}: {payload.PaymentMethod}");

        if (payload.Shows(t => t.ShowFooterMessage))
        {
            var footer = payload.ResolveFooter();
            if (!string.IsNullOrWhiteSpace(footer))
            {
                AppendSeparator(sb);
                foreach (var line in footer.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    AppendCentered(sb, line);
            }
        }

        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine();

        return Normalize(sb.ToString(), normalizeTurkishChars);
    }

    private static void AppendCentered(StringBuilder sb, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var line = text.Trim();
        if (line.Length >= LineWidth)
        {
            sb.AppendLine(line);
            return;
        }

        var pad = (LineWidth - line.Length) / 2;
        sb.AppendLine(new string(' ', Math.Max(0, pad)) + line);
    }

    private static void AppendSeparator(StringBuilder sb) => sb.AppendLine(new string('-', LineWidth));

    private static void AppendLine(StringBuilder sb, string? label, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (string.IsNullOrWhiteSpace(label))
        {
            sb.AppendLine(Truncate(value));
            return;
        }

        var prefix = label + ": ";
        var room = LineWidth - prefix.Length;
        if (room < 8)
        {
            sb.AppendLine(prefix);
            AppendWrapped(sb, null, value);
            return;
        }

        sb.AppendLine(prefix + Truncate(value, room));
    }

    private static void AppendWrapped(StringBuilder sb, string? label, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var words = value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var current = string.IsNullOrWhiteSpace(label) ? string.Empty : label + " ";

        foreach (var word in words)
        {
            if (current.Length == 0)
            {
                current = StartLine(sb, string.Empty, word);
                continue;
            }

            if (current.Length + 1 + word.Length <= LineWidth)
                current += " " + word;
            else
            {
                sb.AppendLine(current);
                current = StartLine(sb, label is null ? string.Empty : "  ", word);
                label = null;
            }
        }

        if (current.Length > 0)
            sb.AppendLine(current);
    }

    /// <summary>
    /// Begins a line with <paramref name="word"/> and returns it for the next word. A word wider than the paper line is
    /// broken at its width, so nothing of it is cut or runs over; one that fits only without the indent stands without
    /// it. A line break inside the value ends a line here too.
    /// </summary>
    private static string StartLine(StringBuilder sb, string indent, string word)
    {
        var lines = word.Split('\n');
        if ((indent + word).Split('\n').All(line => line.TrimEnd('\r').Length <= LineWidth))
            return indent + word;

        for (var i = 0; ; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (i == 0 && indent.Length + line.Length <= LineWidth)
                line = indent + line;

            while (line.Length > LineWidth)
            {
                // Never between the two halves of one character (an emoji).
                var width = char.IsHighSurrogate(line[LineWidth - 1]) ? LineWidth - 1 : LineWidth;
                sb.AppendLine(line[..width]);
                line = line[width..];
            }

            if (i == lines.Length - 1)
                return line;
            sb.AppendLine(line);
        }
    }

    private static string Truncate(string value, int max = LineWidth) =>
        value.Length <= max ? value : value[..max];

    private static string Normalize(string text, bool normalizeTurkishChars)
    {
        if (!normalizeTurkishChars) return text;
        return text
            .Replace('ç', 'c').Replace('Ç', 'C')
            .Replace('ğ', 'g').Replace('Ğ', 'G')
            .Replace('ı', 'i').Replace('İ', 'I')
            .Replace('ö', 'o').Replace('Ö', 'O')
            .Replace('ş', 's').Replace('Ş', 'S')
            .Replace('ü', 'u').Replace('Ü', 'U');
    }
}
