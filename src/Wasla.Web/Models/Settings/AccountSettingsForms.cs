using System.ComponentModel.DataAnnotations;
using Wasla.Application.Abstractions.Auth;

namespace Wasla.Web.Models.Settings;

/// <summary>The signed-in user's own name, from the Profile section of Account settings (WAS-301).</summary>
public sealed class AccountNameInput
{
    [Required(ErrorMessage = "Validation.FullNameRequired")]
    [StringLength(TenantOwnAccount.MaxFullNameLength, ErrorMessage = "Settings.Profile.Name.TooLong")]
    public string? FullName { get; set; }
}

/// <summary>The signed-in user's own password change, from the Security section of Account settings (WAS-301).</summary>
public sealed class AccountPasswordInput
{
    /// <summary>The model state key of an error about the whole form, such as too many attempts.</summary>
    public const string FormErrorKey = "PasswordForm";

    [Required(ErrorMessage = "Settings.Password.CurrentRequired")]
    [DataType(DataType.Password)]
    public string? CurrentPassword { get; set; }

    [Required(ErrorMessage = "Validation.PasswordRequired")]
    [DataType(DataType.Password)]
    public string? NewPassword { get; set; }

    [Required(ErrorMessage = "Validation.ConfirmPasswordRequired")]
    [Compare(nameof(NewPassword), ErrorMessage = "Validation.PasswordMismatch")]
    [DataType(DataType.Password)]
    public string? ConfirmPassword { get; set; }
}
