namespace Wasla.Domain.Entities.Central;

/// <summary>
/// One change of a business's right to the own order channel (WAS-412, WAS-410): given or ended, by whom and when. Rows are
/// only added, in the same transaction as the change. It holds no price or payment.
/// </summary>
/// <remarks>
/// Only the Wasla team ends a right, so a row that is not <see cref="Granted"/> also means that the business cannot open the
/// channel by itself any more.
/// </remarks>
public class OwnChannelRightChange
{
    /// <summary>Given by the database, so it orders the changes.</summary>
    public long Id { get; set; }

    /// <summary>Not a foreign key, as for courier packages: the record outlives the tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>True when the right was given, false when it ended.</summary>
    public bool Granted { get; set; }

    /// <summary>The Central Admin who changed it; null when the business did.</summary>
    public Guid? AdminUserId { get; set; }

    /// <summary>The Owner who opened it from the panel; null for a Central Admin and for the signup's "yes".</summary>
    public Guid? UserId { get; set; }

    public DateTime ChangedAtUtc { get; set; }
}
