namespace Wasla.Infrastructure.Options;

/// <summary>
/// The sender of each kind of email (<c>Email:Senders</c>). While no value is set, every email goes out as the single
/// sender (<see cref="EmailOptions.FromEmail"/>, <see cref="EmailOptions.FromName"/> and the shared SMTP login). Once
/// any value is set, all three profiles are required. <c>EmailSenderSelection</c> decides which email uses which.
/// </summary>
public sealed class EmailSendersOptions
{
    public const string SectionName = "Senders";

    /// <summary><c>Email:Senders:Support</c>: Turkish password reset and the contact and pilot form notifications.</summary>
    public EmailSenderOptions Support { get; set; } = new();

    /// <summary><c>Email:Senders:Info</c>: the Turkish welcome (panel ready) email and general information emails.</summary>
    public EmailSenderOptions Info { get; set; } = new();

    /// <summary><c>Email:Senders:International</c>: every English and Arabic email (WAS-300).</summary>
    public EmailSenderOptions International { get; set; } = new();
}

/// <summary>One sender profile: the From address and display name, and optionally an SMTP login of its own.</summary>
public sealed class EmailSenderOptions
{
    public string FromEmail { get; set; } = string.Empty;

    public string FromName { get; set; } = string.Empty;

    /// <summary>Optional. Empty: the profile signs in with the shared <see cref="EmailOptions.SmtpUsername"/>.</summary>
    public string SmtpUsername { get; set; } = string.Empty;

    /// <summary>
    /// Optional, set together with <see cref="SmtpUsername"/>. A secret: only the server's secret configuration holds it.
    /// </summary>
    public string SmtpPassword { get; set; } = string.Empty;
}
