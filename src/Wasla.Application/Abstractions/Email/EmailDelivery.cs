namespace Wasla.Application.Abstractions.Email;

/// <summary>
/// Whether a failed <see cref="IEmailSender.SendAsync"/> may have delivered the email after all (WAS-215). The mail server
/// can accept a message and the answer still be lost; an email that must never go out twice is not sent again then.
/// </summary>
public static class EmailDelivery
{
    private const string Key = "Wasla.EmailMayHaveBeenSent";

    /// <summary>Called by a sender when the failure came during or after the handover, without the server's refusal.</summary>
    public static void MarkMayHaveBeenSent(Exception exception) => exception.Data[Key] = true;

    public static bool MayHaveBeenSent(Exception exception) => exception.Data.Contains(Key);
}
