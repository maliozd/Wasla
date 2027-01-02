using System.Globalization;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;

namespace Wasla.Infrastructure.Email;

/// <summary>
/// The two emails of the own order channel: the notice to the Wasla team that a business wants to publish its order page
/// (WAS-410) or wants a domain of its own for it (WAS-424), in Turkish and to the same recipients as a store change request, and
/// the message to the restaurant once the page is public, in the recipient's email language.
/// </summary>
public sealed class OwnChannelEmailFactory(
    EmailTemplateRenderer renderer,
    StoreChangeRequestEmailFactory team,
    IOptions<EmailOptions> options,
    IOptions<TenantOnboardingOptions> onboarding)
{
    public IReadOnlyList<EmailMessage> BuildTeamNotices(OwnChannelRequest request, string tenantName, string tenantSlug)
    {
        ArgumentNullException.ThrowIfNull(request);

        var profile = EmailSenderSelection.ProfileFor(EmailPurpose.Support, EmailLanguage.Turkish);
        var (title, text, label, value, advice) = request.Kind == OwnChannelRequestKind.Domain
            ? ("Alan adı talebi",
                "Bir işletme sipariş sayfası için kendi alan adını istiyor. İşletmeye siz ulaşın; alan adı satın alınmadı ve bağlanmadı.",
                "Alan adı",
                Domain(request),
                "İşletmeyle görüşünce talebi Central Admin’de kapatın ya da gerekçesiyle geri çevirin")
            : ("Yayın talebi",
                "Bir işletme sipariş sayfasını yayına almak istiyor. Siz onaylayana kadar sayfa kapalı kalır.",
                "Ödeme",
                "Henüz Wasla üzerinden alınmıyor",
                "Onaylayınca sayfa yayına girer ve işletmeye e-posta gider. Talebi Central Admin’de onaylayın ya da gerekçesiyle geri çevirin");
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Title"] = title,
            ["Text"] = text,
            ["Label"] = label,
            ["Value"] = value,
            ["Advice"] = advice,
            ["RequestId"] = request.Id.ToString(),
            ["TenantName"] = tenantName,
            ["TenantSlug"] = tenantSlug,
            ["RequestedAtUtc"] = request.RequestedAtUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC",
            ["FromName"] = EmailSenders.Resolve(options.Value, profile).FromName
        };
        var html = renderer.Render("OwnChannelRequestReceived.tr.html", tokens, htmlEncodeValues: true);
        var plain = renderer.Render("OwnChannelRequestReceived.tr.txt", tokens, htmlEncodeValues: false);

        return team.Recipients()
            .Select(recipient => new EmailMessage
            {
                ToEmail = recipient,
                Subject = $"Wasla: Web Sipariş {title.ToLower(CultureInfo.GetCultureInfo("tr-TR"))} ({tenantName})",
                HtmlBody = html,
                TextBody = plain,
                SenderProfile = profile,
                IsSensitive = true
            })
            .ToList();
    }

    /// <summary>The name as people read it, and where that differs also as it is registered.</summary>
    private static string Domain(OwnChannelRequest request)
    {
        var (ascii, name) = (request.DomainName ?? "", OwnDomainName.TextOf(request.DomainName ?? ""));
        var registered = name == ascii ? "" : $", kayıtta {ascii}";
        return $"{name}{registered} ({(request.OwnsDomain ? "işletme bu adın kendisinde olduğunu yazdı" : "işletme bu adı seçti")})";
    }

    public EmailMessage BuildPublished(
        string toEmail, string fullName, EmailLanguage? savedLanguage, string tenantName, string primaryDomain, bool paysYearly)
    {
        var language = EmailLanguages.Resolve(savedLanguage);
        var code = EmailLanguages.Code(language);
        var profile = EmailSenderSelection.ProfileFor(EmailPurpose.Information, language);
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["FullName"] = fullName.Trim(),
            ["BusinessName"] = tenantName.Trim(),
            ["OrderPageUrl"] = $"https://{onboarding.Value.OrderPageOf(primaryDomain).Text}",
            ["PageUrl"] = $"https://{primaryDomain.Trim()}/own-channel",
            ["Charge"] = Charge(language, paysYearly),
            ["FromName"] = EmailSenders.Resolve(options.Value, profile).FromName
        };

        return new EmailMessage
        {
            ToEmail = toEmail.Trim(),
            ToName = fullName.Trim(),
            Subject = language switch
            {
                EmailLanguage.English => "Your order page is live",
                EmailLanguage.Arabic => "صفحة طلباتك منشورة",
                _ => "Sipariş sayfanız yayında"
            },
            HtmlBody = renderer.Render($"OwnChannelPublished.{code}.html", tokens, htmlEncodeValues: true),
            TextBody = renderer.Render($"OwnChannelPublished.{code}.txt", tokens, htmlEncodeValues: false),
            SenderProfile = profile
        };
    }

    /// <summary><see cref="OwnChannelCharge"/> in words, as the panel says it beside the button.</summary>
    private static string Charge(EmailLanguage language, bool paysYearly) => (language, paysYearly) switch
    {
        (EmailLanguage.English, false) => $"It is free until your next monthly payment. After that, {Price(language)} a month is added to it, VAT included.",
        (EmailLanguage.English, true) => $"The first month is free. After that it is {Price(language)} a month, VAT included, paid every month and apart from your yearly plan.",
        (EmailLanguage.Arabic, false) => $"الصفحة مجانية حتى دفعتك الشهرية التالية. بعدها تُضاف إليها {Price(language)} شهريًا، شاملة ضريبة القيمة المضافة.",
        (EmailLanguage.Arabic, true) => $"الشهر الأول مجاني. بعده {Price(language)} شهريًا، شاملة ضريبة القيمة المضافة، تُدفع كل شهر بشكل منفصل عن باقتك السنوية.",
        (_, false) => $"Bir sonraki aylık ödemenize kadar ücretsiz. Sonra aylık ödemenize ayda {Price(language)} eklenir, KDV dahil.",
        (_, true) => $"İlk ay ücretsiz. Sonra ayda {Price(language)}, KDV dahil; yıllık paketinizden ayrı, her ay ödenir."
    };

    private static string Price(EmailLanguage language)
    {
        var amount = OwnChannelPrice.Monthly.Amount.ToString("0.##", CultureInfo.GetCultureInfo(language == EmailLanguage.Turkish ? "tr-TR" : "en-US"));
        return language == EmailLanguage.Arabic ? $"{amount} ليرة تركية" : $"{amount} TL";
    }
}
