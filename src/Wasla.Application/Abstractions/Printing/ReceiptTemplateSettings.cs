namespace Wasla.Application.Abstractions.Printing;

using System.Text.Json.Serialization;
using Wasla.Application.Printing;

public static class ReceiptTemplateLimits
{
    public const int HeaderMaxLength = 60;
    public const int FooterMaxLength = 160;
}

/// <summary>
/// Per-tenant receipt layout/content preferences. Optional fields may be hidden on printed receipts.
/// Required receipt fields (order code, items, totals) are always rendered.
/// </summary>
public sealed class ReceiptTemplateSettings
{
    /// <summary>The small Wasla logo at the top of the receipt (WAS-80), on until the restaurant switches it off.</summary>
    public bool ShowWaslaLogo { get; set; } = true;
    public bool ShowRestaurantName { get; set; } = true;
    public bool ShowPlatformName { get; set; } = true;
    public bool ShowReceivedTime { get; set; } = true;
    public bool ShowCustomerName { get; set; } = true;
    public bool ShowCustomerPhone { get; set; } = true;
    public bool ShowDeliveryAddress { get; set; } = true;
    public bool ShowProductNotes { get; set; } = true;
    public bool ShowProductOptions { get; set; } = true;
    public bool ShowSubtotal { get; set; } = true;

    /// <summary>
    /// Stored under a name of its own: every template saved before the discount row existed holds <c>showDiscount: false</c>
    /// without anyone having chosen it, so that value is not read.
    /// </summary>
    [JsonPropertyName("showDiscountRow")]
    public bool ShowDiscount { get; set; } = true;

    public bool ShowDeliveryFee { get; set; } = true;
    public bool ShowPaymentMethod { get; set; }
    public bool ShowFooterMessage { get; set; } = true;
    public string ReceiptLanguage { get; set; } = ReceiptLanguageCodes.Turkish;

    /// <summary>One of <see cref="ReceiptTextSizes"/>. Like the logo, only on the receipt Print Bridge draws.</summary>
    public string ReceiptTextSize { get; set; } = ReceiptTextSizes.Normal;

    /// <summary>One of <see cref="ReceiptTextWeights"/>.</summary>
    public string ReceiptTextWeight { get; set; } = ReceiptTextWeights.Normal;

    public string? ReceiptHeaderText { get; set; }
    public string? ReceiptFooterText { get; set; }

    public static ReceiptTemplateSettings CreateDefaults(string? tenantDisplayName, string? defaultReceiptLanguage = null)
    {
        var language = ReceiptLanguageCodes.Normalize(defaultReceiptLanguage);
        return new ReceiptTemplateSettings
        {
            ShowRestaurantName = true,
            ReceiptLanguage = language,
            ReceiptHeaderText = null,
            ReceiptFooterText = ReceiptLabelLocalizer.GetDefaultFooter(language)
        };
    }

    public static string? NormalizeSingleLine(string? value, int maxLength = int.MaxValue)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var normalized = string.Join(' ', value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (normalized.Length > maxLength)
            normalized = normalized[..maxLength];
        return normalized;
    }

    public static string? NormalizeFooter(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var lines = value
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var joined = string.Join("\n", lines.Select(l => NormalizeSingleLine(l, ReceiptTemplateLimits.FooterMaxLength) ?? string.Empty).Where(l => l.Length > 0));
        if (joined.Length > ReceiptTemplateLimits.FooterMaxLength)
            joined = joined[..ReceiptTemplateLimits.FooterMaxLength];
        return string.IsNullOrWhiteSpace(joined) ? null : joined;
    }
}

/// <summary>
/// The receipt settings to change. A setting left null stays as it is saved, so a page opened before somebody else changed
/// it cannot put its old value back. An empty header or footer text clears it.
/// </summary>
public sealed record UpdateReceiptTemplateSettingsCommand(
    bool? ShowWaslaLogo = null,
    bool? ShowRestaurantName = null,
    bool? ShowPlatformName = null,
    bool? ShowReceivedTime = null,
    bool? ShowCustomerName = null,
    bool? ShowCustomerPhone = null,
    bool? ShowDeliveryAddress = null,
    bool? ShowProductNotes = null,
    bool? ShowProductOptions = null,
    bool? ShowSubtotal = null,
    bool? ShowDiscount = null,
    bool? ShowDeliveryFee = null,
    bool? ShowPaymentMethod = null,
    bool? ShowFooterMessage = null,
    string? ReceiptLanguage = null,
    string? ReceiptHeaderText = null,
    string? ReceiptFooterText = null,
    string? ReceiptTextSize = null,
    string? ReceiptTextWeight = null)
{
    /// <summary>
    /// The language of the defaults this change starts from when the restaurant has saved no receipt settings yet: the
    /// one the page showed. Set by the server, never by the request.
    /// </summary>
    [JsonIgnore]
    public string? DefaultReceiptLanguage { get; init; }
}

public interface IReceiptTemplateSettingsService
{
    Task<ReceiptTemplateSettings> GetAsync(Guid tenantId, string? tenantDisplayName, string? defaultReceiptLanguage, CancellationToken ct);
    Task<ReceiptTemplateSettings> UpdateAsync(Guid tenantId, string? tenantDisplayName, UpdateReceiptTemplateSettingsCommand command, CancellationToken ct);
}
