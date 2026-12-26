using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;
using Wasla.Application.Printing;

namespace Wasla.PrintBridge.Printing;

public sealed class ReceiptFormatter
{
    private const int LineWidth = 32;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public string Format(string payloadJson, bool normalizeTurkishChars = true)
    {
        ReceiptPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<ReceiptPayload>(payloadJson, JsonOptions);
        }
        catch (JsonException)
        {
            payload = null;
        }

        if (payload is null)
            return Normalize("Wasla Receipt\nInvalid payload.", normalizeTurkishChars);

        var template = payload.Template;
        var useTemplate = template is not null;
        var language = ResolveLanguage(template, useTemplate);
        var culture = ReceiptLabelLocalizer.GetCulture(language);
        string L(string key) => ReceiptLabelLocalizer.GetLabel(language, key);

        var sb = new StringBuilder();

        var header = ResolveHeader(payload, template, useTemplate);
        AppendCentered(sb, header);

        if (!string.IsNullOrWhiteSpace(header))
            AppendSeparator(sb);

        // WAS-327: the platform's name alone, centred on its own line, with no label (owner decision 2026-12-24).
        if (ShouldShow(template, useTemplate, t => t.ShowPlatformName))
            AppendCentered(sb, ResolvePlatformName(payload));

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

        if (ShouldShow(template, useTemplate, t => t.ShowReceivedTime) && payload.ReceivedAtUtc != default)
            AppendLine(sb, L(ReceiptLabelLocalizer.Received), payload.ReceivedAtUtc.ToLocalTime().ToString("g", culture));

        var hasCustomerBlock = (ShouldShow(template, useTemplate, t => t.ShowCustomerName) && !string.IsNullOrWhiteSpace(payload.CustomerName))
            || (ShouldShow(template, useTemplate, t => t.ShowCustomerPhone) && !string.IsNullOrWhiteSpace(payload.CustomerPhone))
            || (ShouldShow(template, useTemplate, t => t.ShowDeliveryAddress) && !string.IsNullOrWhiteSpace(payload.DeliveryAddress));

        if (hasCustomerBlock)
            AppendSeparator(sb);

        if (ShouldShow(template, useTemplate, t => t.ShowCustomerName) && !string.IsNullOrWhiteSpace(payload.CustomerName))
            AppendLine(sb, L(ReceiptLabelLocalizer.Customer), payload.CustomerName);
        if (ShouldShow(template, useTemplate, t => t.ShowCustomerPhone) && !string.IsNullOrWhiteSpace(payload.CustomerPhone))
            AppendLine(sb, L(ReceiptLabelLocalizer.Phone), payload.CustomerPhone);
        if (ShouldShow(template, useTemplate, t => t.ShowDeliveryAddress) && !string.IsNullOrWhiteSpace(payload.DeliveryAddress))
            AppendWrapped(sb, L(ReceiptLabelLocalizer.Address), payload.DeliveryAddress);

        if (payload.Items is { Count: > 0 })
        {
            AppendSeparator(sb);
            foreach (var item in payload.Items)
            {
                var qty = item.Quantity > 0 ? item.Quantity : 1;
                AppendWrapped(sb, null, $"{qty}x {item.ProductName}");

                if (item.LineTotal > 0)
                    AppendLine(sb, "  " + L(ReceiptLabelLocalizer.Line), item.LineTotal.ToString("0.00", CultureInfo.InvariantCulture));

                if (ShouldShow(template, useTemplate, t => t.ShowProductNotes) && !string.IsNullOrWhiteSpace(item.Notes))
                    AppendWrapped(sb, "  " + L(ReceiptLabelLocalizer.Note), item.Notes);

                if (ShouldShow(template, useTemplate, t => t.ShowProductOptions) && item.Options is { Count: > 0 })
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

        AppendSeparator(sb);

        if (ShouldShow(template, useTemplate, t => t.ShowSubtotal) && payload.Subtotal is > 0)
            AppendLine(sb, L(ReceiptLabelLocalizer.Subtotal), payload.Subtotal.Value.ToString("0.00", CultureInfo.InvariantCulture));

        if (ShouldShow(template, useTemplate, t => t.ShowDeliveryFee) && payload.DeliveryFee is > 0)
            AppendLine(sb, L(ReceiptLabelLocalizer.Delivery), payload.DeliveryFee.Value.ToString("0.00", CultureInfo.InvariantCulture));

        if (payload.TotalAmount > 0)
            AppendLine(sb, L(ReceiptLabelLocalizer.Total), payload.TotalAmount.ToString("0.00", CultureInfo.InvariantCulture));

        if (ShouldShow(template, useTemplate, t => t.ShowPaymentMethod) && !string.IsNullOrWhiteSpace(payload.PaymentMethod))
            AppendLine(sb, L(ReceiptLabelLocalizer.Payment), payload.PaymentMethod);

        if (ShouldShow(template, useTemplate, t => t.ShowFooterMessage))
        {
            var footer = ResolveFooter(payload, template, useTemplate);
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

    private static string ResolveLanguage(ReceiptTemplatePayload? template, bool useTemplate)
    {
        if (useTemplate && template is not null && !string.IsNullOrWhiteSpace(template.Language))
            return ReceiptLanguageCodes.Normalize(template.Language);
        return ReceiptLanguageCodes.Turkish;
    }

    private static string? ResolveHeader(ReceiptPayload payload, ReceiptTemplatePayload? template, bool useTemplate)
    {
        if (useTemplate && template is not null)
        {
            if (!string.IsNullOrWhiteSpace(template.HeaderText))
                return template.HeaderText.Trim();
            if (template.ShowRestaurantName && !string.IsNullOrWhiteSpace(payload.TenantDisplayName))
                return payload.TenantDisplayName.Trim();
            return null;
        }

        return string.IsNullOrWhiteSpace(payload.TenantDisplayName) ? null : payload.TenantDisplayName.Trim();
    }

    /// <summary>
    /// The server's name for the platform (<c>platformDisplayName</c>, WAS-327). A payload from a server before WAS-327
    /// has only the enum name: it prints the name <see cref="ReceiptPlatformNames"/> gives it, or the value as it is.
    /// </summary>
    private static string? ResolvePlatformName(ReceiptPayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.PlatformDisplayName))
            return payload.PlatformDisplayName.Trim();
        if (string.IsNullOrWhiteSpace(payload.Platform))
            return null;
        return ReceiptPlatformNames.Find(payload.Platform) ?? payload.Platform.Trim();
    }

    private static string? ResolveFooter(ReceiptPayload payload, ReceiptTemplatePayload? template, bool useTemplate)
    {
        if (useTemplate && template is not null && !string.IsNullOrWhiteSpace(template.FooterText))
            return template.FooterText.Trim();
        return null;
    }

    private static bool ShouldShow(
        ReceiptTemplatePayload? template,
        bool useTemplate,
        Func<ReceiptTemplatePayload, bool> selector) =>
        !useTemplate || template is null || selector(template);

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

    private sealed class ReceiptPayload
    {
        public string? TenantDisplayName { get; set; }
        public string? Platform { get; set; }
        public string? PlatformDisplayName { get; set; }
        public string? ExternalOrderId { get; set; }
        public string? ExternalOrderCode { get; set; }
        public string? ShortOrderCode { get; set; }
        public int? WaslaOrderNumber { get; set; }
        public DateTime ReceivedAtUtc { get; set; }
        public string? CustomerName { get; set; }
        public string? CustomerPhone { get; set; }
        public string? DeliveryAddress { get; set; }
        public decimal? Subtotal { get; set; }
        public decimal? DeliveryFee { get; set; }
        public decimal TotalAmount { get; set; }
        public string? PaymentMethod { get; set; }
        public ReceiptTemplatePayload? Template { get; set; }
        public List<ReceiptItem>? Items { get; set; }
    }

    private sealed class ReceiptTemplatePayload
    {
        public string? HeaderText { get; set; }
        public string? FooterText { get; set; }
        public string? Language { get; set; }
        public bool ShowRestaurantName { get; set; } = true;
        public bool ShowPlatformName { get; set; } = true;
        public bool ShowReceivedTime { get; set; } = true;
        public bool ShowCustomerName { get; set; } = true;
        public bool ShowCustomerPhone { get; set; } = true;
        public bool ShowDeliveryAddress { get; set; } = true;
        public bool ShowProductNotes { get; set; } = true;
        public bool ShowProductOptions { get; set; } = true;
        public bool ShowSubtotal { get; set; } = true;
        public bool ShowDiscount { get; set; }
        public bool ShowDeliveryFee { get; set; } = true;
        public bool ShowPaymentMethod { get; set; }
        public bool ShowFooterMessage { get; set; } = true;
    }

    private sealed class ReceiptItem
    {
        public string ProductName { get; set; } = string.Empty;
        public int Quantity { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal LineTotal { get; set; }
        public string? Notes { get; set; }
        public List<ReceiptItemOption>? Options { get; set; }
    }

    private sealed class ReceiptItemOption
    {
        public string Name { get; set; } = string.Empty;
        public decimal Price { get; set; }
    }
}
