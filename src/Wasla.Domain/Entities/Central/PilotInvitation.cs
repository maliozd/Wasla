namespace Wasla.Domain.Entities.Central;

/// <summary>
/// A single-use, time-limited invitation for one free pilot restaurant. It belongs to the
/// <see cref="PendingRegistration"/> (status <c>PilotInvited</c>, later <c>Provisioned</c>) that holds the restaurant's
/// fixed panel address, the operator's prefilled details and, once completed, what the owner submitted. Only the SHA-256
/// hash of the invitation token is stored; the token itself is shown once, when the invitation is created or renewed.
/// </summary>
public class PilotInvitation
{
    public const int TokenHashLength = 32;

    public Guid Id { get; set; }

    public Guid PendingRegistrationId { get; set; }

    /// <summary>SHA-256 of the invitation token (32 bytes). Unique.</summary>
    public byte[] TokenHash { get; set; } = default!;

    public DateTime CreatedAtUtc { get; set; }

    /// <summary>When the current token was issued (creation or the last renewal).</summary>
    public DateTime TokenIssuedAtUtc { get; set; }

    /// <summary>After this moment the invitation opens nothing and completes nothing.</summary>
    public DateTime ExpiresAtUtc { get; set; }

    /// <summary>When the owner completed the form and the owner account was activated. Set once; the invitation is used.</summary>
    public DateTime? CompletedAtUtc { get; set; }

    /// <summary>The owner account the completion created in the tenant database.</summary>
    public Guid? OwnerUserId { get; set; }
}
