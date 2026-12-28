namespace Wasla.Application.Abstractions.Email;

public sealed class EmailMessage
{
    public required string ToEmail { get; init; }

    public string? ToName { get; init; }

    public required string Subject { get; init; }

    public required string HtmlBody { get; init; }

    public required string TextBody { get; init; }

    /// <summary>
    /// The configured sender this email goes out as. The factory that builds the message sets it for its kind of email.
    /// </summary>
    public required EmailSenderProfile SenderProfile { get; init; }

    /// <summary>Files sent with the email. Never logged, names included.</summary>
    public IReadOnlyList<EmailAttachment> Attachments { get; init; } = [];

    /// <summary>
    /// Marks messages that contain one-time URLs or tokens. Log output must not include the address or body.
    /// </summary>
    public bool IsSensitive { get; init; }
}

/// <summary>One file of an email, held in memory only.</summary>
public sealed record EmailAttachment(string FileName, string ContentType, byte[] Content);
