using Wasla.Application.Abstractions.Onboarding.RegistrationDrafts;

namespace Wasla.Web.Models.Signup;

/// <summary>Why a pilot invitation link opened nothing: one of the invitation codes of <c>SignupErrorCodes</c>.</summary>
public sealed class SignupInvitationUnavailableViewModel
{
    public string Code { get; init; } = string.Empty;

    /// <summary>The invitation is good and only its panel is not prepared yet: the same link opens later, so none is asked for.</summary>
    public bool OpensLater => Code == SignupErrorCodes.InvitationNotReady;

    public string TitleKey => OpensLater ? "Signup.Invitation.NotReadyTitle" : "Signup.Invitation.UnavailableTitle";

    /// <summary>The support address for a new invitation (<c>Wasla:Signup:SupportEmail</c>); none when not configured.</summary>
    public string? SupportEmail { get; init; }
}
