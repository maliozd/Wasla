using System.Globalization;
using Wasla.Web.Localization;

namespace Wasla.Web.Ui;

/// <summary>One panel (UI) language of the tenant language menus.</summary>
/// <param name="Culture">The culture the language link sets: <c>tr-TR</c>, <c>en-US</c>, <c>ar-SA</c> or <c>ru-RU</c>.</param>
/// <param name="Code">The two-letter language, for the <c>lang</c> attribute.</param>
/// <param name="Name">The language named in itself.</param>
public sealed record PanelLanguageChoice(string Culture, string Code, string Name);

/// <summary>
/// The panel languages, in the order of the sidebar's language menu and Account settings (WAS-301). Both menus set the
/// same culture cookie through <c>/culture/set</c>. Like the email languages, each language is named in itself, so the
/// names are the same in every UI language and are not resource strings.
/// </summary>
public static class PanelLanguageChoices
{
    public static readonly IReadOnlyList<PanelLanguageChoice> All = SupportedCultures.All
        .Select(culture => new PanelLanguageChoice(culture, culture[..2], NameOf(culture)))
        .ToList();

    /// <summary>The language the page is shown in; Turkish, the default culture, for anything else.</summary>
    public static PanelLanguageChoice Current(CultureInfo? uiCulture) =>
        All.FirstOrDefault(choice => string.Equals(uiCulture?.TwoLetterISOLanguageName, choice.Code, StringComparison.OrdinalIgnoreCase))
        ?? All[0];

    private static string NameOf(string culture) => culture switch
    {
        SupportedCultures.Turkish => "Türkçe",
        SupportedCultures.English => "English",
        SupportedCultures.Arabic => "العربية",
        SupportedCultures.Russian => "Русский",
        _ => throw new ArgumentOutOfRangeException(nameof(culture), culture, "Unknown panel language.")
    };
}
