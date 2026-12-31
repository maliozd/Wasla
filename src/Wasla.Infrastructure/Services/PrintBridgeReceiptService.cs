using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

public sealed class PrintBridgeReceiptService(ITenantDbContextFactory dbFactory, IReceiptTemplateSettingsService settings)
    : IPrintBridgeReceiptService
{
    public async Task<string?> GetPayloadAsync(Guid tenantId, Guid printJobId, CancellationToken ct)
    {
        // The tenant's own database: a job of another tenant is not in it, so its id finds nothing.
        await using var db = await dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return await db.PrintJobs
            .AsNoTracking()
            .Where(j => j.Id == printJobId && j.Type == PrintJobType.Receipt)
            .Select(j => j.PayloadJson)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<PrintBridgeReceiptSettings> GetSettingsAsync(Guid tenantId, string? tenantDisplayName, CancellationToken ct) =>
        Map(await settings.GetAsync(tenantId, tenantDisplayName, null, ct).ConfigureAwait(false));

    public async Task<PrintBridgeReceiptSettingsUpdate> UpdateSettingsAsync(
        Guid tenantId,
        string? tenantDisplayName,
        PrintBridgeReceiptSettingsChange change,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        var current = Map(await settings.GetAsync(tenantId, tenantDisplayName, null, ct).ConfigureAwait(false));
        if (!string.Equals(change.Version, current.Version, StringComparison.Ordinal))
            return new PrintBridgeReceiptSettingsUpdate(false, current);

        // Only what differs is written (#319): a choice that changes in the panel at this very moment stays as well.
        bool? Shown(string field) =>
            change.Fields is not null && change.Fields.TryGetValue(field, out var shown) && shown != current.Fields[field] ? shown : null;
        static string? Changed(string? sent, string? stored) =>
            sent is null || string.Equals(sent, stored ?? string.Empty, StringComparison.Ordinal) ? null : sent;

        var saved = await settings.UpdateAsync(
            tenantId,
            tenantDisplayName,
            new UpdateReceiptTemplateSettingsCommand(
                ShowWaslaLogo: Shown(ReceiptFieldNames.WaslaLogo),
                ShowRestaurantName: Shown(ReceiptFieldNames.RestaurantName),
                ShowPlatformName: Shown(ReceiptFieldNames.PlatformName),
                ShowReceivedTime: Shown(ReceiptFieldNames.ReceivedTime),
                ShowCustomerName: Shown(ReceiptFieldNames.CustomerName),
                ShowCustomerPhone: Shown(ReceiptFieldNames.CustomerPhone),
                ShowDeliveryAddress: Shown(ReceiptFieldNames.DeliveryAddress),
                ShowProductNotes: Shown(ReceiptFieldNames.ProductNotes),
                ShowProductOptions: Shown(ReceiptFieldNames.ProductOptions),
                ShowSubtotal: Shown(ReceiptFieldNames.Subtotal),
                ShowDiscount: Shown(ReceiptFieldNames.Discount),
                ShowDeliveryFee: Shown(ReceiptFieldNames.DeliveryFee),
                ShowPaymentMethod: Shown(ReceiptFieldNames.PaymentMethod),
                ShowFooterMessage: Shown(ReceiptFieldNames.FooterMessage),
                // An unknown language would become Turkish on the way; it changes nothing instead.
                ReceiptLanguage: ReceiptLanguageCodes.Supported.Contains(change.Language, StringComparer.Ordinal)
                    ? Changed(change.Language, current.Language)
                    : null,
                ReceiptTextSize: ReceiptTextSizes.IsKnown(change.TextSize) ? Changed(change.TextSize, current.TextSize) : null,
                ReceiptTextWeight: ReceiptTextWeights.IsKnown(change.TextWeight) ? Changed(change.TextWeight, current.TextWeight) : null,
                ReceiptHeaderText: Changed(change.HeaderText, current.HeaderText),
                ReceiptFooterText: Changed(change.FooterText, current.FooterText)),
            ct).ConfigureAwait(false);
        return new PrintBridgeReceiptSettingsUpdate(true, Map(saved));
    }

    private static PrintBridgeReceiptSettings Map(ReceiptTemplateSettings s)
    {
        var fields = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            [ReceiptFieldNames.WaslaLogo] = s.ShowWaslaLogo,
            [ReceiptFieldNames.RestaurantName] = s.ShowRestaurantName,
            [ReceiptFieldNames.PlatformName] = s.ShowPlatformName,
            [ReceiptFieldNames.ReceivedTime] = s.ShowReceivedTime,
            [ReceiptFieldNames.PaymentMethod] = s.ShowPaymentMethod,
            [ReceiptFieldNames.CustomerName] = s.ShowCustomerName,
            [ReceiptFieldNames.CustomerPhone] = s.ShowCustomerPhone,
            [ReceiptFieldNames.DeliveryAddress] = s.ShowDeliveryAddress,
            [ReceiptFieldNames.ProductNotes] = s.ShowProductNotes,
            [ReceiptFieldNames.ProductOptions] = s.ShowProductOptions,
            [ReceiptFieldNames.Subtotal] = s.ShowSubtotal,
            [ReceiptFieldNames.Discount] = s.ShowDiscount,
            [ReceiptFieldNames.DeliveryFee] = s.ShowDeliveryFee,
            [ReceiptFieldNames.FooterMessage] = s.ShowFooterMessage
        };
        var content = JsonSerializer.Serialize(new
        {
            shown = ReceiptFieldNames.All.Where(f => fields[f]),
            s.ReceiptLanguage,
            s.ReceiptTextSize,
            s.ReceiptTextWeight,
            s.ReceiptHeaderText,
            s.ReceiptFooterText
        });
        var version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)), 0, 16).ToLowerInvariant();
        return new PrintBridgeReceiptSettings(version, fields, s.ReceiptLanguage, s.ReceiptHeaderText, s.ReceiptFooterText, s.ReceiptTextSize, s.ReceiptTextWeight);
    }
}
