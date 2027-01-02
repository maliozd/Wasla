using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Email;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Email;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary>
/// Sends the own channel's emails (WAS-410), best effort: after the change is stored, outside any transaction, and a failure
/// is logged without an address and never reaches the caller. Central Admin and the panel show the stored state.
/// </summary>
internal sealed class OwnChannelMail(OwnChannelEmailFactory emails, IEmailSender sender, ILogger<OwnChannelMail> logger)
{
    public Task TellTeamAsync(OwnChannelRequest request, string tenantName, string tenantSlug) =>
        SendAsync("request notice", request.TenantId, () => emails.BuildTeamNotices(request, tenantName, tenantSlug));

    public Task TellRestaurantAsync(Guid tenantId, string tenantName, string primaryDomain, bool paysYearly, IReadOnlyList<OwnChannelMailRecipient> recipients) =>
        SendAsync("published", tenantId, () => recipients
            .Select(r => emails.BuildPublished(r.Email, r.FullName, r.Language, tenantName, primaryDomain, paysYearly))
            .ToList());

    private async Task SendAsync(string kind, Guid tenantId, Func<IReadOnlyList<EmailMessage>> build)
    {
        IReadOnlyList<EmailMessage> messages;
        try
        {
            messages = build();
        }
        catch (Exception ex)
        {
            LogFailure(ex);
            return;
        }

        foreach (var message in messages)
        {
            try
            {
                await sender.SendAsync(message, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogFailure(ex);
            }
        }

        void LogFailure(Exception ex) => logger.LogWarning(
            "Own channel email failed. Kind={Kind} TenantId={TenantId} FailureCategory={FailureCategory} ExceptionType={ExceptionType}",
            kind, tenantId, SmtpFailureClassifier.Classify(ex), ex.GetType().Name);
    }
}

internal sealed record OwnChannelMailRecipient(string Email, string FullName, EmailLanguage? Language);
