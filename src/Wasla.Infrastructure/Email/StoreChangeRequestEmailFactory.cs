using System.Globalization;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Email;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;

namespace Wasla.Infrastructure.Email;

/// <summary>
/// The notice to the Wasla team that a restaurant asked for a store change (WAS-347), in Turkish, as the
/// <see cref="EmailSenderProfile.Support"/> sender. The owner decided on 2026-12-24 that it goes to Wasla Destek, the
/// Support sender's own address, and to <see cref="OwnerRecipient"/>, with no setting of its own. Each recipient gets
/// its own message. The body names the restaurant, the platform, the current and the requested store and the
/// restaurant's reason, never a credential or a Remote ID, and the message is sensitive so no log carries its content.
/// The team decides in Central Admin.
/// </summary>
public sealed class StoreChangeRequestEmailFactory
{
    /// <summary>The second recipient the owner named (2026-12-24).</summary>
    public const string OwnerRecipient = "mehmetaliozdemir@wasla.tr";

    private static readonly EmailSenderProfile NotificationProfile =
        EmailSenderSelection.ProfileFor(EmailPurpose.Support, EmailLanguage.Turkish);

    private readonly EmailTemplateRenderer _renderer;
    private readonly EmailOptions _emailOptions;

    public StoreChangeRequestEmailFactory(EmailTemplateRenderer renderer, IOptions<EmailOptions> emailOptions)
    {
        _renderer = renderer;
        _emailOptions = emailOptions.Value;
    }

    /// <summary>The addresses the notice goes to: the Support sender's address, when one is configured, and the owner's.</summary>
    public IReadOnlyList<string> Recipients()
    {
        var support = EmailSenders.Resolve(_emailOptions, NotificationProfile).FromEmail;
        return new[] { support, OwnerRecipient }
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .Select(address => address.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<EmailMessage> BuildNotifications(StoreChangeRequest request, string tenantName, string tenantSlug)
    {
        ArgumentNullException.ThrowIfNull(request);

        var yemeksepeti = request.Platform == FoodPlatform.Yemeksepeti;
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TenantName"] = tenantName,
            ["TenantSlug"] = tenantSlug,
            ["Platform"] = PlatformLabel(request.Platform),
            ["CurrentStore"] = yemeksepeti
                ? request.CurrentReference ?? "-"
                : Store(request.CurrentStoreId, request.CurrentSupplierId),
            ["RequestedStore"] = yemeksepeti
                ? request.RequestedReference ?? request.RequestedStoreId
                : Store(request.RequestedStoreId, request.RequestedSupplierId ?? request.CurrentSupplierId),
            ["Reason"] = request.Reason,
            ["RequestedAtUtc"] = request.RequestedAtUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC",
            ["RequestId"] = request.Id.ToString(),
            ["FromName"] = EmailSenders.Resolve(_emailOptions, NotificationProfile).FromName
        };

        var subject = $"Wasla: mağaza değişikliği talebi ({tenantName}, {PlatformLabel(request.Platform)})";
        var html = _renderer.Render("StoreChangeRequestReceived.tr.html", tokens, htmlEncodeValues: true);
        var text = _renderer.Render("StoreChangeRequestReceived.tr.txt", tokens, htmlEncodeValues: false);

        return Recipients()
            .Select(recipient => new EmailMessage
            {
                ToEmail = recipient,
                Subject = subject,
                HtmlBody = html,
                TextBody = text,
                SenderProfile = NotificationProfile,
                IsSensitive = true
            })
            .ToList();
    }

    /// <summary>The platform's user-facing Turkish name.</summary>
    public static string PlatformLabel(FoodPlatform platform) => platform switch
    {
        FoodPlatform.TrendyolYemek => "Trendyol Go by Uber Eats",
        FoodPlatform.Yemeksepeti => "Yemeksepeti",
        _ => platform.ToString()
    };

    private static string Store(string storeId, string? supplierId) =>
        string.IsNullOrWhiteSpace(supplierId) ? $"Mağaza kodu {storeId}" : $"Mağaza kodu {storeId}, cari numarası {supplierId}";
}
