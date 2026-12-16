namespace Wasla.Domain.Entities.Central;

/// <summary>
/// A client network an account signed in from successfully (WAS-99): on it, failures from other networks do not cool the
/// account down. The key is a keyed hash of the account and the network; the row holds no email, address or tenant id.
/// Cleanup deletes the row once <see cref="ExpiresAtUtc"/> has passed.
/// </summary>
public class AuthenticationKnownNetwork
{
    /// <summary>HMAC-SHA256, 32 bytes.</summary>
    public byte[] KeyHash { get; set; } = default!;

    public DateTime LastSignInUtc { get; set; }

    /// <summary><see cref="LastSignInUtc"/> plus the known-network lifetime.</summary>
    public DateTime ExpiresAtUtc { get; set; }
}
