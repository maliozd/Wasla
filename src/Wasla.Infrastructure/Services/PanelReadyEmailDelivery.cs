using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Email;
using Wasla.Domain.Entities.Central;
using Wasla.Infrastructure.Email;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// Sends the panel ready email of a registration, best effort: a failure is logged without an address or a body and never
/// reaches the caller, whose work is already saved. Used once the restaurant's owner can sign in: after provisioning a
/// signup, and after an invited owner finished the form.
/// </summary>
internal static class PanelReadyEmailDelivery
{
    public static async Task TrySendAsync(
        IServiceProvider services,
        PendingRegistration registration,
        string? panelLoginUrl,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            var factory = services.GetService<ProvisioningEmailFactory>();
            var sender = services.GetService<IEmailSender>();
            if (factory is null || sender is null) return;

            await sender.SendAsync(factory.BuildPanelReadyEmail(registration, panelLoginUrl), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "PanelReady email failed for registration {RegistrationId} (the panel itself is ready). FailureCategory={FailureCategory} ExceptionType={ExceptionType}",
                registration.Id,
                SmtpFailureClassifier.Classify(ex),
                ex.GetType().Name);
        }
    }
}
