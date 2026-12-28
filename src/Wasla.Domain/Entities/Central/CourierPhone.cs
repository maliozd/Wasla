using Wasla.Domain.Common;

namespace Wasla.Domain.Entities.Central;

/// <summary>
/// The phone access of one courier (WAS-381): the one-time code waiting to be used, and the phone that used the last one.
/// One row per courier, so a new code replaces the old one and a newly connected phone replaces the old phone in one
/// write. The courier themself lives in the tenant's database; removing them deletes this row.
/// </summary>
/// <remarks>
/// It lives in CentralDb because a courier types only the six digits: nothing in them says which tenant they belong to.
/// Only hashes are stored. Never log a code or a token.
/// </remarks>
public class CourierPhone : BaseEntity
{
    public Guid TenantId { get; set; }
    public Tenant? Tenant { get; set; }

    /// <summary>The courier in the tenant's database. A plain reference: the two databases share no key.</summary>
    public Guid CourierId { get; set; }

    /// <summary>
    /// Names the last code that was made, not a secret: the page that shows a code asks with it whether that code was used.
    /// </summary>
    public Guid CodeId { get; set; }

    /// <summary>SHA-256 (Base64) of the 256-bit secret in the QR code. Null once the code is used.</summary>
    public string? QrSecretHash { get; set; }

    /// <summary>
    /// HMAC-SHA256 of the six digits with a key derived from the master key: a plain hash of a million possible values
    /// could be reversed by trying them all. Null once the code is used.
    /// </summary>
    public byte[]? DigitsHash { get; set; }

    public DateTime CodeExpiresAtUtc { get; set; }

    /// <summary>SHA-256 (Base64) of the connected phone's token. Null while no phone is connected.</summary>
    public string? TokenHash { get; set; }

    public DateTime? ConnectedAtUtc { get; set; }
}
