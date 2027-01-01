using System.Globalization;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Email;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.Email;

/// <summary>
/// The password reset email, in the language of the account it goes to (WAS-300). Subject, body and button share that
/// language; the Arabic HTML is right to left. <see cref="EmailSenderSelection"/> picks the sender from the language.
/// </summary>
public sealed class PasswordResetEmailFactory
{
    private readonly EmailTemplateRenderer _renderer;
    private readonly EmailOptions _options;

    public PasswordResetEmailFactory(EmailTemplateRenderer renderer, IOptions<EmailOptions> options)
    {
        _renderer = renderer;
        _options = options.Value;
    }

    public EmailMessage BuildPasswordResetEmail(
        string toEmail,
        string ownerFullName,
        string resetUrl,
        EmailLanguage language)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toEmail);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerFullName);
        ArgumentException.ThrowIfNullOrWhiteSpace(resetUrl);

        var code = EmailLanguages.Code(language);
        var profile = EmailSenderSelection.ProfileFor(EmailPurpose.Support, language);
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["OwnerFullName"] = ownerFullName.Trim(),
            ["PasswordResetUrl"] = resetUrl.Trim(),
            ["LinkMinutes"] = TenantPasswordResetService.TokenExpiryMinutes.ToString(CultureInfo.InvariantCulture),
            ["FromName"] = EmailSenders.Resolve(_options, profile).FromName
        };

        return new EmailMessage
        {
            ToEmail = toEmail.Trim(),
            ToName = ownerFullName.Trim(),
            Subject = Subject(language),
            HtmlBody = _renderer.Render($"PasswordReset.{code}.html", tokens, htmlEncodeValues: true),
            TextBody = _renderer.Render($"PasswordReset.{code}.txt", tokens, htmlEncodeValues: false),
            SenderProfile = profile,
            IsSensitive = true
        };
    }

    private static string Subject(EmailLanguage language) => language switch
    {
        EmailLanguage.English => "Your Wasla password reset link",
        EmailLanguage.Arabic => "رابط إعادة تعيين كلمة المرور في Wasla",
        _ => "Wasla şifre sıfırlama bağlantınız"
    };
}
