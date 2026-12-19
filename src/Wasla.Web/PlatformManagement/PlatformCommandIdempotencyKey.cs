using System.Security.Cryptography;

namespace Wasla.Web.PlatformManagement;

/// <summary>
/// The idempotency key of one press of a branch or product command button (WAS-273), generated on the server when the
/// form is rendered and posted back with it. A repeated post of the same form (a double click, a retry after a lost
/// answer) carries the same key, so <c>IPlatformCommandService</c> returns the command the first post recorded and sends
/// nothing again. Every rendered form gets a new key, so pressing again after an answer is a new command.
/// </summary>
public static class PlatformCommandIdempotencyKey
{
    /// <summary>The form field that carries the key.</summary>
    public const string FieldName = "idempotencyKey";

    /// <summary>A new key: 128 random bits as 32 lowercase hexadecimal characters.</summary>
    public static string New() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}
