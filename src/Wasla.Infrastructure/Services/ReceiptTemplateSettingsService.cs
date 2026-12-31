using System.Text.Json;
using System.Text.Json.Serialization;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Printing;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

public sealed class ReceiptTemplateSettingsService : IReceiptTemplateSettingsService
{
    private static readonly Guid SingletonId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    /// <summary>How many times one save starts again because another save of the same row came in between.</summary>
    internal const int MaxSaveAttempts = 5;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly ITenantDbContextFactory _dbFactory;
    private readonly IValidator<UpdateReceiptTemplateSettingsCommand> _validator;
    private readonly ILogger<ReceiptTemplateSettingsService> _logger;

    public ReceiptTemplateSettingsService(
        ITenantDbContextFactory dbFactory,
        IValidator<UpdateReceiptTemplateSettingsCommand> validator,
        ILogger<ReceiptTemplateSettingsService> logger)
    {
        _dbFactory = dbFactory;
        _validator = validator;
        _logger = logger;
    }

    public async Task<ReceiptTemplateSettings> GetAsync(
        Guid tenantId,
        string? tenantDisplayName,
        string? defaultReceiptLanguage,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        var row = await db.TenantOperationalSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == SingletonId, ct)
            .ConfigureAwait(false);

        return Deserialize(row?.ReceiptTemplateSettingsJson, tenantDisplayName, defaultReceiptLanguage);
    }

    public async Task<ReceiptTemplateSettings> UpdateAsync(
        Guid tenantId,
        string? tenantDisplayName,
        UpdateReceiptTemplateSettingsCommand command,
        CancellationToken ct)
    {
        await _validator.ValidateAndThrowAsync(command, ct).ConfigureAwait(false);

        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        // All receipt settings are one JSON column, so a change is applied to what is saved now and written only while the
        // row is still the one that was read. Another save in between is read again, and both changes stay.
        for (var attempt = 1; attempt <= MaxSaveAttempts; attempt++)
        {
            var row = await db.TenantOperationalSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == SingletonId, ct)
                .ConfigureAwait(false);

            var settings = Deserialize(row?.ReceiptTemplateSettingsJson, tenantDisplayName, command.DefaultReceiptLanguage);
            Apply(command, settings);
            var json = Serialize(settings);
            var now = DateTime.UtcNow;

            if (row is null)
            {
                db.TenantOperationalSettings.Add(new TenantOperationalSettings
                {
                    Id = SingletonId,
                    CreatedAt = now,
                    UpdatedAt = now,
                    ReceiptTemplateSettingsJson = json
                });
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            else if (await db.TenantOperationalSettings
                .Where(x => x.Id == SingletonId && x.UpdatedAt == row.UpdatedAt)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(x => x.ReceiptTemplateSettingsJson, json)
                        .SetProperty(x => x.UpdatedAt, now),
                    ct)
                .ConfigureAwait(false) == 0)
            {
                continue;
            }

            _logger.LogInformation("Receipt template settings updated. TenantId={TenantId}", tenantId);
            return settings;
        }

        throw new InvalidOperationException(
            $"The receipt settings were changed by other saves {MaxSaveAttempts} times in a row; nothing was written.");
    }

    private static ReceiptTemplateSettings Deserialize(string? json, string? tenantDisplayName, string? defaultReceiptLanguage)
    {
        var fallbackLanguage = ReceiptLanguageCodes.Normalize(defaultReceiptLanguage);

        if (string.IsNullOrWhiteSpace(json))
            return ReceiptTemplateSettings.CreateDefaults(tenantDisplayName, fallbackLanguage);

        try
        {
            var settings = JsonSerializer.Deserialize<ReceiptTemplateSettings>(json, JsonOptions);
            if (settings is null)
                return ReceiptTemplateSettings.CreateDefaults(tenantDisplayName, fallbackLanguage);

            NormalizeLegacyHeaderText(settings, tenantDisplayName);
            settings.ReceiptLanguage = ReceiptLanguageCodes.Normalize(settings.ReceiptLanguage, fallbackLanguage);
            settings.ReceiptTextSize = ReceiptTextSizes.Normalize(settings.ReceiptTextSize);
            settings.ReceiptTextWeight = ReceiptTextWeights.Normalize(settings.ReceiptTextWeight);
            return settings;
        }
        catch (JsonException)
        {
            return ReceiptTemplateSettings.CreateDefaults(tenantDisplayName, fallbackLanguage);
        }
    }

    private static void NormalizeLegacyHeaderText(ReceiptTemplateSettings settings, string? tenantDisplayName)
    {
        // Older defaults stored tenant display name in ReceiptHeaderText, which bypassed ShowRestaurantName.
        if (string.IsNullOrWhiteSpace(tenantDisplayName) || string.IsNullOrWhiteSpace(settings.ReceiptHeaderText))
            return;

        if (string.Equals(
                settings.ReceiptHeaderText.Trim(),
                tenantDisplayName.Trim(),
                StringComparison.OrdinalIgnoreCase))
        {
            settings.ReceiptHeaderText = null;
        }
    }

    private static string Serialize(ReceiptTemplateSettings settings) =>
        JsonSerializer.Serialize(settings, JsonOptions);

    /// <summary>Puts the settings the command carries over the saved ones.</summary>
    private static void Apply(UpdateReceiptTemplateSettingsCommand command, ReceiptTemplateSettings settings)
    {
        settings.ShowWaslaLogo = command.ShowWaslaLogo ?? settings.ShowWaslaLogo;
        settings.ShowRestaurantName = command.ShowRestaurantName ?? settings.ShowRestaurantName;
        settings.ShowPlatformName = command.ShowPlatformName ?? settings.ShowPlatformName;
        settings.ShowReceivedTime = command.ShowReceivedTime ?? settings.ShowReceivedTime;
        settings.ShowCustomerName = command.ShowCustomerName ?? settings.ShowCustomerName;
        settings.ShowCustomerPhone = command.ShowCustomerPhone ?? settings.ShowCustomerPhone;
        settings.ShowDeliveryAddress = command.ShowDeliveryAddress ?? settings.ShowDeliveryAddress;
        settings.ShowProductNotes = command.ShowProductNotes ?? settings.ShowProductNotes;
        settings.ShowProductOptions = command.ShowProductOptions ?? settings.ShowProductOptions;
        settings.ShowSubtotal = command.ShowSubtotal ?? settings.ShowSubtotal;
        settings.ShowDiscount = command.ShowDiscount ?? settings.ShowDiscount;
        settings.ShowDeliveryFee = command.ShowDeliveryFee ?? settings.ShowDeliveryFee;
        settings.ShowPaymentMethod = command.ShowPaymentMethod ?? settings.ShowPaymentMethod;
        settings.ShowFooterMessage = command.ShowFooterMessage ?? settings.ShowFooterMessage;
        if (!string.IsNullOrWhiteSpace(command.ReceiptLanguage))
            settings.ReceiptLanguage = ReceiptLanguageCodes.Normalize(command.ReceiptLanguage);
        settings.ReceiptTextSize = command.ReceiptTextSize ?? settings.ReceiptTextSize;
        settings.ReceiptTextWeight = command.ReceiptTextWeight ?? settings.ReceiptTextWeight;
        if (command.ReceiptHeaderText is not null)
            settings.ReceiptHeaderText = ReceiptTemplateSettings.NormalizeSingleLine(command.ReceiptHeaderText, ReceiptTemplateLimits.HeaderMaxLength);
        if (command.ReceiptFooterText is not null)
            settings.ReceiptFooterText = ReceiptTemplateSettings.NormalizeFooter(command.ReceiptFooterText);
    }
}
