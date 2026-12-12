namespace Wasla.Domain.Entities.Central;

/// <summary>
/// The failure count of one account, or of one account on one client network, for the login cooldown (WAS-99). The key
/// is a keyed hash of the audience, the resolved tenant, the normalized email and, for a network count, the client
/// network; the row holds no email, address or tenant id. A count no longer applies once
/// <see cref="ExpiresAtUtc"/> has passed, and cleanup deletes the row afterwards.
/// </summary>
public class AuthenticationFailureCounter
{
    /// <summary>HMAC-SHA256, 32 bytes.</summary>
    public byte[] KeyHash { get; set; } = default!;

    public int Failures { get; set; }

    public DateTime LastFailureUtc { get; set; }

    /// <summary><see cref="LastFailureUtc"/> plus the failure memory.</summary>
    public DateTime ExpiresAtUtc { get; set; }
}
