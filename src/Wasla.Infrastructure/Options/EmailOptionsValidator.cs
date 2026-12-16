using System.Net.Mail;
using Microsoft.Extensions.Options;
using Wasla.Infrastructure.Email;

namespace Wasla.Infrastructure.Options;

/// <summary>
/// The rules an <see cref="EmailOptions"/> configuration must meet. Failures name configuration keys only, never a
/// value. Web and the CLI check them at startup, and <see cref="SmtpEmailSender"/> checks the SMTP rules before a send.
/// </summary>
/// <remarks>
/// While no <c>Email:Senders</c> value is set, the single sender's rules apply unchanged. Once one is set, all three sender
/// profiles need a From address and a display name, with either provider. With the Smtp provider, a profile that sets
/// only half of its own login is refused, and a profile without its own login needs the shared one.
/// </remarks>
public sealed class EmailOptionsValidator : IValidateOptions<EmailOptions>
{
    public ValidateOptionsResult Validate(string? name, EmailOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var isLog = string.Equals(options.Provider, "Log", StringComparison.OrdinalIgnoreCase);
        var isSmtp = string.Equals(options.Provider, "Smtp", StringComparison.OrdinalIgnoreCase);
        if (!isLog && !isSmtp)
        {
            return ValidateOptionsResult.Fail(
                "Email:Provider must be either 'Log' or 'Smtp'.");
        }

        var failures = isSmtp ? SmtpFailures(options) : SenderProfileFailures(options);
        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>Why <paramref name="options"/> cannot send through SMTP; empty when it can.</summary>
    public static IReadOnlyList<string> SmtpFailures(EmailOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        Require(options.SmtpHost, "Email:SmtpHost", failures);

        if (options.SmtpPort <= 0)
            failures.Add("Email:SmtpPort must be greater than zero.");

        if (!EmailSenders.AreConfigured(options))
        {
            Require(options.FromEmail, "Email:FromEmail", failures);
            Require(options.FromName, "Email:FromName", failures);
            Require(options.SmtpUsername, "Email:SmtpUsername", failures);
            Require(options.SmtpPassword, "Email:SmtpPassword", failures);
            return failures;
        }

        failures.AddRange(SenderProfileFailures(options));

        var sharedLoginProfiles = new List<string>();
        foreach (var profile in EmailSenders.Profiles)
        {
            var key = EmailSenders.KeyOf(profile);
            var sender = EmailSenders.ProfileOptions(options, profile);
            var hasUsername = !string.IsNullOrWhiteSpace(sender.SmtpUsername);
            var hasPassword = !string.IsNullOrWhiteSpace(sender.SmtpPassword);

            if (hasUsername && !hasPassword)
                failures.Add($"{key}:SmtpPassword is required when {key}:SmtpUsername is set.");
            else if (!hasUsername && hasPassword)
                failures.Add($"{key}:SmtpUsername is required when {key}:SmtpPassword is set.");
            else if (!hasUsername)
                sharedLoginProfiles.Add(key);
        }

        if (sharedLoginProfiles.Count > 0)
        {
            var reason = sharedLoginProfiles.Count == 1
                ? $"{sharedLoginProfiles[0]} sets no SMTP login of its own and signs in with the shared one."
                : $"{JoinKeys(sharedLoginProfiles)} set no SMTP login of their own and sign in with the shared one.";

            if (string.IsNullOrWhiteSpace(options.SmtpUsername))
                failures.Add($"Email:SmtpUsername is required: {reason}");

            if (string.IsNullOrWhiteSpace(options.SmtpPassword))
                failures.Add($"Email:SmtpPassword is required: {reason}");
        }

        return failures;
    }

    /// <summary>The From address and display name of every profile, once any <c>Email:Senders</c> value is set.</summary>
    private static List<string> SenderProfileFailures(EmailOptions options)
    {
        var failures = new List<string>();
        if (!EmailSenders.AreConfigured(options))
            return failures;

        foreach (var profile in EmailSenders.Profiles)
        {
            var key = EmailSenders.KeyOf(profile);
            var sender = EmailSenders.ProfileOptions(options, profile);

            if (string.IsNullOrWhiteSpace(sender.FromEmail))
                failures.Add($"{key}:FromEmail is required once any Email:Senders value is set.");
            else if (!IsSingleAddress(sender.FromEmail.Trim()))
                failures.Add($"{key}:FromEmail must be one email address (name@example.com) without a display name.");

            if (string.IsNullOrWhiteSpace(sender.FromName))
                failures.Add($"{key}:FromName is required once any Email:Senders value is set.");
            else if (sender.FromName.Trim().Any(char.IsControl))
                failures.Add($"{key}:FromName must not contain line breaks or other control characters.");
        }

        return failures;
    }

    private static string JoinKeys(IReadOnlyList<string> keys) =>
        keys.Count == 2
            ? $"{keys[0]} and {keys[1]}"
            : $"{string.Join(", ", keys.Take(keys.Count - 1))} and {keys[^1]}";

    private static bool IsSingleAddress(string value) =>
        MailAddress.TryCreate(value, out var address)
        && string.IsNullOrEmpty(address.DisplayName)
        && string.Equals(address.Address, value, StringComparison.Ordinal);

    private static void Require(string? value, string key, ICollection<string> failures)
    {
        if (string.IsNullOrWhiteSpace(value))
            failures.Add($"{key} is required when Email:Provider is Smtp.");
    }
}
