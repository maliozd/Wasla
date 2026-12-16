using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Email;

/// <summary>
/// The email languages (WAS-300) and how the one an email is written in is chosen.
/// </summary>
public static class EmailLanguages
{
    /// <summary>The language of an email to a user who saved none.</summary>
    public const EmailLanguage Default = EmailLanguage.Turkish;

    /// <summary>Every email language, in the order Account Settings lists them.</summary>
    public static readonly IReadOnlyList<EmailLanguage> All = [EmailLanguage.Turkish, EmailLanguage.English, EmailLanguage.Arabic];

    /// <summary>
    /// The language an email to a user is written in: the user's saved choice, else Turkish. An account stores no
    /// application language of its own (the UI language is a browser cookie), so nothing comes between the two.
    /// </summary>
    public static EmailLanguage Resolve(EmailLanguage? saved) =>
        saved is { } language && Enum.IsDefined(language) ? language : Default;

    /// <summary>
    /// The email language of a UI culture such as <c>tr-TR</c>, <c>en-US</c> or <c>ar-SA</c>. Null for a culture without
    /// email templates (Russian) or none.
    /// </summary>
    public static EmailLanguage? FromCultureName(string? cultureName)
    {
        if (string.IsNullOrWhiteSpace(cultureName))
            return null;

        var trimmed = cultureName.Trim();
        var separator = trimmed.IndexOfAny(['-', '_']);
        var language = separator < 0 ? trimmed : trimmed[..separator];
        return TryParseCode(language, out var result) ? result : null;
    }

    /// <summary>The two-letter code of a language (<c>tr</c>, <c>en</c>, <c>ar</c>): the form value and template suffix.</summary>
    public static string Code(EmailLanguage language) => language switch
    {
        EmailLanguage.Turkish => "tr",
        EmailLanguage.English => "en",
        EmailLanguage.Arabic => "ar",
        _ => throw new ArgumentOutOfRangeException(nameof(language), language, "Unknown email language.")
    };

    /// <summary>Reads a two-letter code written by <see cref="Code"/>, ignoring case. Anything else is refused.</summary>
    public static bool TryParseCode(string? code, out EmailLanguage language)
    {
        foreach (var candidate in All)
        {
            if (string.Equals(code, Code(candidate), StringComparison.OrdinalIgnoreCase))
            {
                language = candidate;
                return true;
            }
        }

        language = default;
        return false;
    }
}
