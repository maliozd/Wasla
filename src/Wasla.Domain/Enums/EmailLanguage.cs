namespace Wasla.Domain.Enums;

/// <summary>
/// The language a user's account emails are written in (WAS-300). A user with none saved gets Turkish. Russian is a UI
/// language but has no email templates, so it is not one of these.
/// </summary>
public enum EmailLanguage
{
    Turkish = 1,

    English = 2,

    Arabic = 3
}
