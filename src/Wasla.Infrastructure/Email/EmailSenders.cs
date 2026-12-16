using Wasla.Application.Abstractions.Email;
using Wasla.Infrastructure.Options;

namespace Wasla.Infrastructure.Email;

/// <summary>
/// The From address, display name and SMTP login one email goes out with. <see cref="ToString"/> names the profile and
/// whether it has its own login, never an address or the password.
/// </summary>
public sealed class EmailSenderIdentity
{
    internal EmailSenderIdentity(
        EmailSenderProfile profile,
        string fromEmail,
        string fromName,
        string smtpUsername,
        string smtpPassword,
        bool usesOwnLogin)
    {
        Profile = profile;
        FromEmail = fromEmail;
        FromName = fromName;
        SmtpUsername = smtpUsername;
        SmtpPassword = smtpPassword;
        UsesOwnLogin = usesOwnLogin;
    }

    public EmailSenderProfile Profile { get; }

    public string FromEmail { get; }

    public string FromName { get; }

    public string SmtpUsername { get; }

    public string SmtpPassword { get; }

    /// <summary>True when the profile signs in with its own SMTP login rather than the shared one.</summary>
    public bool UsesOwnLogin { get; }

    /// <summary>
    /// True when the From address is the address the SMTP login signs in as. When false, the SMTP server must allow the
    /// login to send as the From address (Google Workspace: an alias with "Send mail as"), or it may rewrite or refuse it.
    /// </summary>
    public bool FromMatchesLogin =>
        !string.IsNullOrWhiteSpace(FromEmail)
        && string.Equals(FromEmail, SmtpUsername, StringComparison.OrdinalIgnoreCase);

    public override string ToString() => $"{Profile} ({(UsesOwnLogin ? "own" : "shared")} SMTP login)";
}

/// <summary>
/// Turns <see cref="EmailOptions"/> into the sender of each <see cref="EmailSenderProfile"/>. While no
/// <c>Email:Senders</c> value is set, every profile is the single sender of <c>Email:FromEmail</c> and
/// <c>Email:FromName</c> with the shared login. <see cref="EmailOptionsValidator"/> holds the rules a configuration must
/// meet; this class only reads it.
/// </summary>
public static class EmailSenders
{
    public static readonly IReadOnlyList<EmailSenderProfile> Profiles =
        [EmailSenderProfile.Support, EmailSenderProfile.Info, EmailSenderProfile.International];

    /// <summary>True once any <c>Email:Senders</c> value is set.</summary>
    public static bool AreConfigured(EmailOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Profiles.Any(profile => HasAnyValue(ProfileOptions(options, profile)));
    }

    public static EmailSenderIdentity Resolve(EmailOptions options, EmailSenderProfile profile)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(profile))
            throw new ArgumentOutOfRangeException(nameof(profile), profile, "Unknown email sender profile.");

        if (!AreConfigured(options))
        {
            return new EmailSenderIdentity(
                profile,
                Trim(options.FromEmail),
                Trim(options.FromName),
                Trim(options.SmtpUsername),
                options.SmtpPassword ?? string.Empty,
                usesOwnLogin: false);
        }

        var sender = ProfileOptions(options, profile);
        var ownLogin = HasOwnLogin(sender);
        return new EmailSenderIdentity(
            profile,
            Trim(sender.FromEmail),
            Trim(sender.FromName),
            ownLogin ? Trim(sender.SmtpUsername) : Trim(options.SmtpUsername),
            (ownLogin ? sender.SmtpPassword : options.SmtpPassword) ?? string.Empty,
            ownLogin);
    }

    /// <summary>The configuration key of a profile, e.g. <c>Email:Senders:Support</c>.</summary>
    public static string KeyOf(EmailSenderProfile profile) =>
        $"{EmailOptions.SectionName}:{EmailSendersOptions.SectionName}:{profile}";

    internal static EmailSenderOptions ProfileOptions(EmailOptions options, EmailSenderProfile profile)
    {
        var senders = options.Senders ?? new EmailSendersOptions();
        return profile switch
        {
            EmailSenderProfile.Support => senders.Support ?? new EmailSenderOptions(),
            EmailSenderProfile.Info => senders.Info ?? new EmailSenderOptions(),
            EmailSenderProfile.International => senders.International ?? new EmailSenderOptions(),
            _ => throw new ArgumentOutOfRangeException(nameof(profile), profile, "Unknown email sender profile.")
        };
    }

    /// <summary>True when the profile sets a login of its own (a user name, a password or both).</summary>
    internal static bool HasOwnLogin(EmailSenderOptions sender) =>
        !string.IsNullOrWhiteSpace(sender.SmtpUsername) || !string.IsNullOrWhiteSpace(sender.SmtpPassword);

    private static bool HasAnyValue(EmailSenderOptions sender) =>
        !string.IsNullOrWhiteSpace(sender.FromEmail)
        || !string.IsNullOrWhiteSpace(sender.FromName)
        || HasOwnLogin(sender);

    private static string Trim(string? value) => value?.Trim() ?? string.Empty;
}
