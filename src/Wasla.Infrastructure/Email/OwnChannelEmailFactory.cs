using System.Globalization;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;

namespace Wasla.Infrastructure.Email;

/// <summary>
/// The two emails of the own order channel (WAS-410): the notice to the Wasla team that a business asked for it, in Turkish
/// and to the same recipients as a store change request, and the message to the restaurant once the team has given the
/// right, in the recipient's email language.
/// </summary>
public sealed class OwnChannelEmailFactory(
    EmailTemplateRenderer renderer,
    StoreChangeRequestEmailFactory team,
    IOptions<EmailOptions> options)
{
    public IReadOnlyList<EmailMessage> BuildTeamNotices(OwnChannelRequest request, string tenantName, string tenantSlug)
    {
        ArgumentNullException.ThrowIfNull(request);

        var profile = EmailSenderSelection.ProfileFor(EmailPurpose.Support, EmailLanguage.Turkish);
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TenantId"] = request.TenantId.ToString(),
            ["TenantName"] = tenantName,
            ["TenantSlug"] = tenantSlug,
            ["Source"] = request.RequestedByUserId is null ? "Kayıt formu" : "Panel",
            ["RequestedAtUtc"] = request.RequestedAtUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC",
            ["FromName"] = EmailSenders.Resolve(options.Value, profile).FromName
        };
        var html = renderer.Render("OwnChannelRequestReceived.tr.html", tokens, htmlEncodeValues: true);
        var text = renderer.Render("OwnChannelRequestReceived.tr.txt", tokens, htmlEncodeValues: false);

        return team.Recipients()
            .Select(recipient => new EmailMessage
            {
                ToEmail = recipient,
                Subject = $"Wasla: Web Sipariş isteği ({tenantName})",
                HtmlBody = html,
                TextBody = text,
                SenderProfile = profile,
                IsSensitive = true
            })
            .ToList();
    }

    public EmailMessage BuildOpened(string toEmail, string fullName, EmailLanguage? savedLanguage, string tenantName, string primaryDomain)
    {
        var language = EmailLanguages.Resolve(savedLanguage);
        var code = EmailLanguages.Code(language);
        var profile = EmailSenderSelection.ProfileFor(EmailPurpose.Information, language);
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["FullName"] = fullName.Trim(),
            ["BusinessName"] = tenantName.Trim(),
            ["PageUrl"] = $"https://{primaryDomain.Trim()}/own-channel",
            ["MonthlyPrice"] = Price(language),
            ["FromName"] = EmailSenders.Resolve(options.Value, profile).FromName
        };

        return new EmailMessage
        {
            ToEmail = toEmail.Trim(),
            ToName = fullName.Trim(),
            Subject = language switch
            {
                EmailLanguage.English => "Web orders is on, you can prepare your page",
                EmailLanguage.Arabic => "تم تفعيل طلبات الويب، يمكنك إعداد صفحتك",
                _ => "Web Sipariş açıldı, sayfanızı hazırlayabilirsiniz"
            },
            HtmlBody = renderer.Render($"OwnChannelOpened.{code}.html", tokens, htmlEncodeValues: true),
            TextBody = renderer.Render($"OwnChannelOpened.{code}.txt", tokens, htmlEncodeValues: false),
            SenderProfile = profile
        };
    }

    private static string Price(EmailLanguage language)
    {
        var amount = OwnChannelPrice.Monthly.Amount.ToString("0.##", CultureInfo.GetCultureInfo(language == EmailLanguage.Turkish ? "tr-TR" : "en-US"));
        return language == EmailLanguage.Arabic ? $"{amount} ليرة تركية" : $"{amount} TL";
    }
}
