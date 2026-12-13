namespace Wasla.Domain.Entities.Central;

/// <summary>
/// The failure count of one account, or of one account on one client network, for the login cooldown (WAS-99), and the
/// checks of it still running. The key is a keyed hash of the audience, the resolved tenant, the normalized email and,
/// for a network count, the client network; the row holds no email, address or tenant id. The failures no longer apply
/// once <see cref="ExpiresAtUtc"/> has passed, the running checks once <see cref="PendingExpiresAtUtc"/> has; cleanup
/// deletes the row after both.
/// </summary>
public class AuthenticationFailureCounter
{
    /// <summary>HMAC-SHA256, 32 bytes.</summary>
    public byte[] KeyHash { get; set; } = default!;

    /// <summary>Verified failures: wrong passwords, unknown or inactive accounts.</summary>
    public int Failures { get; set; }

    /// <summary>When the last verified failure happened; null while the row has only checks still running.</summary>
    public DateTime? LastFailureUtc { get; set; }

    /// <summary>
    /// When <see cref="Failures"/> stop applying: <see cref="LastFailureUtc"/> plus the failure memory. Only a verified
    /// failure sets it; a check that starts, succeeds or ends without a verdict never moves it.
    /// </summary>
    public DateTime ExpiresAtUtc { get; set; }

    /// <summary>Checks let through that have not ended yet; each of them may still fail.</summary>
    public int Pending { get; set; }

    /// <summary>When <see cref="Pending"/> stops applying, for checks that never end (their process stopped).</summary>
    public DateTime? PendingExpiresAtUtc { get; set; }
}
