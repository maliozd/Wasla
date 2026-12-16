namespace Wasla.Application.Abstractions.Email;

/// <summary>
/// The configured sender an email goes out as. <see cref="EmailSenderSelection"/> picks it from the email's purpose and
/// language; no request value or form field names a sender or a From address.
/// </summary>
public enum EmailSenderProfile
{
    /// <summary>Wasla Destek: Turkish password reset email and the contact and pilot form notifications.</summary>
    Support = 1,

    /// <summary>Wasla: the Turkish welcome (panel ready) email and general information emails.</summary>
    Info = 2,

    /// <summary>Wasla Support: every English and Arabic email (WAS-300).</summary>
    International = 3
}
