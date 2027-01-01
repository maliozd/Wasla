namespace Wasla.Domain.Entities.Central;

/// <summary>
/// One change of a business's right to the own order channel (WAS-412): given or ended, by which Central Admin and when.
/// Rows are only added, in the same transaction as the change. It holds no price or payment.
/// </summary>
public class OwnChannelRightChange
{
    /// <summary>Given by the database, so it orders the changes.</summary>
    public long Id { get; set; }

    /// <summary>Not a foreign key, as for courier packages: the record outlives the tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>True when the right was given, false when it ended.</summary>
    public bool Granted { get; set; }

    public Guid AdminUserId { get; set; }
    public DateTime ChangedAtUtc { get; set; }
}
