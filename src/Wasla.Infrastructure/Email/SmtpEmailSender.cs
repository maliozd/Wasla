using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using Wasla.Application.Abstractions.Email;
using Wasla.Infrastructure.Options;

namespace Wasla.Infrastructure.Email;

/// <summary>
/// Sends real email via SMTP using MailKit. SMTP credentials are read from configuration only. The message's
/// <see cref="EmailMessage.SenderProfile"/> picks the From address, the display name and the SMTP login
/// (<see cref="EmailSenders"/>); the message itself carries no From address.
/// </summary>
public sealed class SmtpEmailSender : IEmailSender
{
    private readonly EmailOptions _options;
    private readonly ILogger<SmtpEmailSender> _logger;

    public SmtpEmailSender(IOptions<EmailOptions> options, ILogger<SmtpEmailSender> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public async Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ValidateOptions();

        var sender = EmailSenders.Resolve(_options, message.SenderProfile);
        var mime = BuildMimeMessage(message, sender);

        using var client = new SmtpClient();
        var secureSocketOptions = _options.EnableSsl
            ? SecureSocketOptions.StartTls
            : SecureSocketOptions.None;

        await client.ConnectAsync(_options.SmtpHost.Trim(), _options.SmtpPort, secureSocketOptions, ct)
            .ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(sender.SmtpUsername))
        {
            await client.AuthenticateAsync(sender.SmtpUsername, sender.SmtpPassword, ct)
                .ConfigureAwait(false);
        }

        try
        {
            await client.SendAsync(mime, ct).ConfigureAwait(false);
            await client.DisconnectAsync(true, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not SmtpCommandException)
        {
            // Without the server's own refusal, the message may have been accepted before the failure.
            EmailDelivery.MarkMayHaveBeenSent(ex);
            throw;
        }

        _logger.LogInformation(
            "Email sent via SMTP. SenderProfile={SenderProfile} OwnSmtpLogin={OwnSmtpLogin} SenderMatchesAuthenticatedAccount={SenderMatchesAuthenticatedAccount} RecipientDomain={RecipientDomain} Subject={Subject}",
            sender.Profile,
            sender.UsesOwnLogin,
            sender.FromMatchesLogin,
            GetDomain(message.ToEmail),
            message.Subject);
    }

    private static MimeMessage BuildMimeMessage(EmailMessage message, EmailSenderIdentity sender)
    {
        var mime = new MimeMessage();
        mime.From.Add(new MailboxAddress(sender.FromName, sender.FromEmail));

        if (string.IsNullOrWhiteSpace(message.ToName))
            mime.To.Add(MailboxAddress.Parse(message.ToEmail.Trim()));
        else
            mime.To.Add(new MailboxAddress(message.ToName.Trim(), message.ToEmail.Trim()));

        mime.Subject = message.Subject;

        var bodyBuilder = new BodyBuilder
        {
            TextBody = message.TextBody,
            HtmlBody = message.HtmlBody
        };
        foreach (var file in message.Attachments)
            bodyBuilder.Attachments.Add(file.FileName, file.Content, ContentType.Parse(file.ContentType));
        mime.Body = bodyBuilder.ToMessageBody();

        return mime;
    }

    /// <summary>The SMTP rules of <see cref="EmailOptionsValidator"/>; the failure names keys only, never a value.</summary>
    private void ValidateOptions()
    {
        var failures = EmailOptionsValidator.SmtpFailures(_options);
        if (failures.Count > 0)
            throw new InvalidOperationException(string.Join(" ", failures));
    }

    private static string GetDomain(string email)
    {
        var at = email.LastIndexOf('@');
        if (at < 0 || at == email.Length - 1)
            return "unknown";

        return email[(at + 1)..].Trim();
    }
}
