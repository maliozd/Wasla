using Wasla.Domain.Enums;

namespace Wasla.Domain.Entities.Central;

/// <summary>
/// One change of a business's courier package (WAS-381): from what to what, who or what did it and when. Rows are only
/// added, in the same transaction as the change. It holds no price or payment.
/// </summary>
public class CourierPackageChange
{
    /// <summary>Given by the database, so it orders the changes.</summary>
    public long Id { get; set; }

    /// <summary>Not a foreign key, as for store change requests: the record outlives the tenant.</summary>
    public Guid TenantId { get; set; }

    public CourierPackage Before { get; set; }
    public CourierPackage After { get; set; }
    public CourierPackageActorKind ActorKind { get; set; }

    /// <summary>The Central Admin's id, by <see cref="ActorKind"/>.</summary>
    public Guid ActorId { get; set; }

    public DateTime ChangedAtUtc { get; set; }
}
