namespace Wasla.Domain.Entities.Central;

/// <summary>
/// A business's request for the own order channel (WAS-410): sent from the panel, or with the signup of a new business. It
/// opens and charges nothing. Giving the right closes it. A business has at most one open request.
/// </summary>
public class OwnChannelRequest
{
    public Guid Id { get; set; }

    /// <summary>Not a foreign key, as for the record of the right: a request outlives the tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The Owner who sent it from the panel; null when it came with the signup.</summary>
    public Guid? RequestedByUserId { get; set; }

    public DateTime RequestedAtUtc { get; set; }

    /// <summary>When the right was given. Null while the request is open.</summary>
    public DateTime? ClosedAtUtc { get; set; }

    public Guid? ClosedByAdminUserId { get; set; }
}
