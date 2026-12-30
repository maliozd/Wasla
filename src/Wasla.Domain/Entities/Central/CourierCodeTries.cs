namespace Wasla.Domain.Entities.Central;

/// <summary>
/// Wrong six-digit courier codes (WAS-381) counted in one time window: one row per client network, and one row for all of
/// them together. Shared by every process. The row holds no address; it is deleted after its window ends.
/// </summary>
public class CourierCodeTries
{
    /// <summary>HMAC-SHA256 of the client network, 32 bytes.</summary>
    public byte[] KeyHash { get; set; } = default!;

    /// <summary>Codes that were wrong, and codes being checked at this moment.</summary>
    public int Count { get; set; }

    public DateTime EndsAtUtc { get; set; }
}
