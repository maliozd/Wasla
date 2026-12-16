using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Email;

/// <summary>
/// A user's email language as Account Settings shows it (WAS-300): the saved choice, if any, and the language emails use.
/// </summary>
public sealed record UserEmailLanguageSetting(EmailLanguage? Saved, EmailLanguage Resolved);

/// <summary>
/// The signed-in user's own email language (WAS-300). The tenant comes from server-side resolution and the user from the
/// validated session; nothing in the request names either. It changes only that user's emails, never the UI language.
/// </summary>
public interface IUserEmailLanguageService
{
    /// <summary>The user's setting, or null when the tenant has no such user.</summary>
    Task<UserEmailLanguageSetting?> GetAsync(Guid tenantId, Guid userId, CancellationToken ct);

    /// <summary>Saves <paramref name="language"/> for the user. False when the tenant has no such user.</summary>
    Task<bool> SetAsync(Guid tenantId, Guid userId, EmailLanguage language, CancellationToken ct);
}
