using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Email;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;

namespace Wasla.Infrastructure.Email;

/// <summary>
/// The panel ready (welcome) email, in the registration's email language (WAS-300): the UI language of the signup page,
/// else Turkish. Subject, body and button share that language; the Arabic HTML is right to left.
/// <see cref="EmailSenderSelection"/> picks the sender from the language.
/// </summary>
public sealed class ProvisioningEmailFactory
{
    private readonly EmailTemplateRenderer _renderer;
    private readonly EmailOptions _options;

    public ProvisioningEmailFactory(EmailTemplateRenderer renderer, IOptions<EmailOptions> options)
    {
        _renderer = renderer;
        _options = options.Value;
    }

    public EmailMessage BuildPanelReadyEmail(PendingRegistration registration, string? panelLoginUrl = null)
    {
        ArgumentNullException.ThrowIfNull(registration);

        var ownerFullName = registration.OwnerFullName.Trim();
        var ownerEmail = registration.OwnerEmail.Trim();
        var primaryDomain = registration.PrimaryDomain.Trim();
        var loginUrl = string.IsNullOrWhiteSpace(panelLoginUrl)
            ? $"https://{primaryDomain}/auth/login"
            : panelLoginUrl.Trim();
        var language = EmailLanguages.Resolve(registration.EmailLanguage);
        var code = EmailLanguages.Code(language);
        var profile = EmailSenderSelection.ProfileFor(EmailPurpose.Information, language);

        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["OwnerFullName"] = ownerFullName,
            ["BusinessName"] = registration.BusinessName.Trim(),
            ["OwnerEmail"] = ownerEmail,
            ["PrimaryDomain"] = primaryDomain,
            ["LoginUrl"] = loginUrl,
            ["FromName"] = EmailSenders.Resolve(_options, profile).FromName
        };

        return new EmailMessage
        {
            ToEmail = ownerEmail,
            ToName = ownerFullName,
            Subject = PanelReadySubject(language),
            HtmlBody = _renderer.Render($"PanelReady.{code}.html", tokens, htmlEncodeValues: true),
            TextBody = _renderer.Render($"PanelReady.{code}.txt", tokens, htmlEncodeValues: false),
            SenderProfile = profile
        };
    }

    private static string PanelReadySubject(EmailLanguage language) => language switch
    {
        EmailLanguage.English => "Your Wasla business panel is ready",
        EmailLanguage.Arabic => "لوحة نشاطك التجاري في Wasla جاهزة",
        _ => "Wasla işletme paneliniz hazır"
    };
}
