using Wasla.Application.Abstractions.Email;
using Wasla.Infrastructure.Options;

namespace Wasla.Infrastructure.Email;

public static class EmailOptionsDiagnostics
{
    /// <summary>
    /// True when the From address of <paramref name="profile"/> is the address its SMTP login signs in as. Logs carry
    /// this flag, never the addresses.
    /// </summary>
    public static bool SenderMatchesAuthenticatedAccount(EmailOptions options, EmailSenderProfile profile)
    {
        ArgumentNullException.ThrowIfNull(options);

        return EmailSenders.Resolve(options, profile).FromMatchesLogin;
    }
}
