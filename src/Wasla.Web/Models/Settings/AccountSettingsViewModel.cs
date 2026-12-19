using System.Globalization;
using Wasla.Domain.Enums;

namespace Wasla.Web.Models.Settings;

public sealed class AccountSettingsViewModel
{
    /// <summary>The signed-in user's own name, as saved on their account.</summary>
    public string FullName { get; init; } = string.Empty;

    /// <summary>The signed-in user's sign-in email. It cannot be changed from the panel.</summary>
    public string Email { get; init; } = string.Empty;

    public UserRole Role { get; init; }

    /// <summary>When the signed-in user last signed in (UTC), or null when it was never recorded.</summary>
    public DateTime? LastLoginAt { get; init; }

    /// <summary>
    /// True when the user may see and change the Restaurant section (Owner). The restaurant fields below are read only
    /// then; otherwise they keep their defaults and the section is not rendered.
    /// </summary>
    public bool CanManageRestaurant { get; init; }

    /// <summary>True when the user may open Order settings, where the notification settings live.</summary>
    public bool CanOpenOrderSettings { get; init; }

    /// <summary>The restaurant name, shown read-only and beside the logo in the Live Screen previews.</summary>
    public string RestaurantName { get; init; } = string.Empty;

    /// <summary>The versioned URL of the current restaurant logo, or null when the tenant has none.</summary>
    public string? RestaurantLogoUrl { get; init; }

    /// <summary>What the Live Screen header draws behind the current logo.</summary>
    public RestaurantLogoBackground RestaurantLogoBackground { get; init; } = RestaurantLogoBackground.ThemeAware;

    public bool HasRestaurantLogo => RestaurantLogoUrl is not null;

    /// <summary>The language the signed-in user's emails are written in: the saved choice, else Turkish (WAS-300).</summary>
    public EmailLanguage EmailLanguage { get; init; } = EmailLanguage.Turkish;

    /// <summary>False while the user has saved no email language and gets the Turkish default.</summary>
    public bool HasSavedEmailLanguage { get; init; }

    /// <summary>
    /// The name form is shown open: its save was refused, and <see cref="NameDraft"/> holds what was typed. Its errors
    /// are in the model state under <see cref="AccountNameInput.FullName"/>.
    /// </summary>
    public bool NameFormOpen { get; init; }

    /// <summary>The value of the name field: what was typed when the save was refused, else the saved name.</summary>
    public string? NameDraft { get; init; }

    /// <summary>
    /// The password form is shown open, because its change was refused; its errors are in the model state under the
    /// <see cref="AccountPasswordInput"/> field names, or under <see cref="AccountPasswordInput.FormErrorKey"/>. The
    /// passwords themselves are never sent back.
    /// </summary>
    public bool PasswordFormOpen { get; init; }

    /// <summary>
    /// Up to two letters for the profile avatar: the first letters of the first and last words of the name, else the
    /// first letter of the email. Upper-cased in the page culture, so a Turkish "i" becomes "İ".
    /// </summary>
    public string Initials => InitialsOf(FullName, Email, CultureInfo.CurrentCulture);

    public static string InitialsOf(string? fullName, string? email, CultureInfo culture)
    {
        var words = (fullName ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var letters = words.Length switch
        {
            0 => FirstLetter(email),
            1 => FirstLetter(words[0]),
            _ => FirstLetter(words[0]) + FirstLetter(words[^1])
        };
        return letters.ToUpper(culture);
    }

    // The first text element, so a letter written with a combining mark or as a surrogate pair stays whole.
    private static string FirstLetter(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : StringInfo.GetNextTextElement(value.Trim());
}
