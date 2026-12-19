namespace Wasla.Web.Models.Signup;

/// <summary>Why a pilot invitation link opened nothing: one of the invitation codes of <c>SignupErrorCodes</c>.</summary>
public sealed class SignupInvitationUnavailableViewModel
{
    public string Code { get; init; } = string.Empty;
}
