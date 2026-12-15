namespace Wasla.Application.Abstractions.Email;

/// <summary>
/// The configured sender an email goes out as. The code that builds a message chooses the profile for its kind of
/// email; no request value or form field names a sender or a From address.
/// </summary>
public enum EmailSenderProfile
{
    /// <summary>Wasla Destek: the password reset email and the contact and pilot form notifications.</summary>
    Support = 1,

    /// <summary>Wasla: the welcome (panel ready) email and general information emails.</summary>
    Info = 2
}
