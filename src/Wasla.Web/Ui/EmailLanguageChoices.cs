using Wasla.Application.Abstractions.Email;
using Wasla.Domain.Enums;

namespace Wasla.Web.Ui;

/// <summary>One option of the Account Settings email language list (WAS-300).</summary>
/// <param name="Value">The language.</param>
/// <param name="Code">The form value and the option's <c>lang</c> attribute: <c>tr</c>, <c>en</c> or <c>ar</c>.</param>
/// <param name="Name">The language named in itself.</param>
public sealed record EmailLanguageChoice(EmailLanguage Value, string Code, string Name);

/// <summary>
/// The email language options. Like the language menu, each language is named in itself (Türkçe, English, العربية), so
/// the names are the same in every UI language and are not resource strings.
/// </summary>
public static class EmailLanguageChoices
{
    public static readonly IReadOnlyList<EmailLanguageChoice> All = EmailLanguages.All
        .Select(language => new EmailLanguageChoice(language, EmailLanguages.Code(language), NameOf(language)))
        .ToList();

    private static string NameOf(EmailLanguage language) => language switch
    {
        EmailLanguage.Turkish => "Türkçe",
        EmailLanguage.English => "English",
        EmailLanguage.Arabic => "العربية",
        _ => throw new ArgumentOutOfRangeException(nameof(language), language, "Unknown email language.")
    };
}
