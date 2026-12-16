using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Email;

/// <summary>What an email is for, which together with its language decides its sender.</summary>
public enum EmailPurpose
{
    /// <summary>Password reset and the contact and pilot form notifications.</summary>
    Support = 1,

    /// <summary>The welcome (panel ready) email and general information emails.</summary>
    Information = 2
}

/// <summary>
/// The one place that picks the sender profile of an email (WAS-300). The addresses behind each profile come from
/// configuration (<c>Email:Senders</c>).
/// </summary>
/// <remarks>
/// <list type="table">
/// <listheader><term>Language and purpose</term><description>Profile</description></listheader>
/// <item><term>Turkish, <see cref="EmailPurpose.Support"/></term><description><see cref="EmailSenderProfile.Support"/></description></item>
/// <item><term>Turkish, <see cref="EmailPurpose.Information"/></term><description><see cref="EmailSenderProfile.Info"/></description></item>
/// <item><term>English or Arabic, either purpose</term><description><see cref="EmailSenderProfile.International"/></description></item>
/// </list>
/// </remarks>
public static class EmailSenderSelection
{
    public static EmailSenderProfile ProfileFor(EmailPurpose purpose, EmailLanguage language)
    {
        if (!Enum.IsDefined(purpose))
            throw new ArgumentOutOfRangeException(nameof(purpose), purpose, "Unknown email purpose.");

        return language switch
        {
            EmailLanguage.Turkish => purpose == EmailPurpose.Support ? EmailSenderProfile.Support : EmailSenderProfile.Info,
            EmailLanguage.English or EmailLanguage.Arabic => EmailSenderProfile.International,
            _ => throw new ArgumentOutOfRangeException(nameof(language), language, "Unknown email language.")
        };
    }
}
