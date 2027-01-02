namespace Wasla.Application.Abstractions.OwnChannel;

/// <summary>
/// The add-on right to the own order channel (WAS-412), given and ended by a Central Admin; an automatic payment may call it
/// later. It takes effect with the next request in every process. Ending it stops new orders only: open orders, the
/// catalog and the settings stay, and the restaurant finishes its orders. The caller authorizes.
/// </summary>
public interface IOwnChannelRightService
{
    /// <summary>
    /// Stores the right with a record of who changed it and when. Only a Wasla Orders tenant gets one. Giving it closes the
    /// tenant's open request (<see cref="IOwnChannelRequestService"/>) and then tells the restaurant by e-mail, best effort.
    /// </summary>
    Task<OwnChannelRightResult> SetAsync(Guid tenantId, bool granted, Guid adminUserId, CancellationToken ct);
}

/// <param name="TenantName">The tenant's name; null when the tenant was not found.</param>
public sealed record OwnChannelRightResult(OwnChannelRightOutcome Outcome, string? TenantName = null);

public enum OwnChannelRightOutcome
{
    Changed = 1,

    /// <summary>The tenant already had it that way; nothing was written.</summary>
    Unchanged = 2,

    TenantNotFound = 3,

    /// <summary>The tenant is not assigned to Wasla Orders, so it gets no right.</summary>
    NotOrdersTenant = 4
}

/// <summary>
/// Whether the tenant has the own channel: an active Orders tenant with the right. Read again for every operation. Every
/// own-channel entry point of the panel and every new order asks it; an order that was placed does not.
/// </summary>
public interface IOwnChannelGate
{
    Task<bool> IsOpenAsync(Guid tenantId, CancellationToken ct);

    /// <summary>What the panel shows of the channel, in one read.</summary>
    Task<OwnChannelAccess> GetAccessAsync(Guid tenantId, CancellationToken ct);
}

public enum OwnChannelAccess
{
    /// <summary>Nothing: no active Orders tenant, or no right while the channel is not released.</summary>
    None = 0,

    /// <summary>The channel is released and the tenant has no right yet: its Owner sees the introduction and may ask for it.</summary>
    Offered = 1,

    /// <summary>The tenant has the right (<see cref="IOwnChannelGate.IsOpenAsync"/>).</summary>
    Open = 2
}
