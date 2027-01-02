namespace Wasla.Application.Abstractions.OwnChannel;

/// <summary>
/// The add-on right to the own order channel (WAS-412, WAS-410). The Owner opens it from the panel, or says yes while signing
/// up; the Wasla team can give and end it. It lets the restaurant prepare its page: publishing that page the first time is a
/// request of its own (<see cref="IOwnChannelPublishingService"/>). A change takes effect with the next request in every
/// process. Ending it stops new orders only: open orders, the catalog and the settings stay, and the restaurant finishes its
/// orders. Every change is stored with a record of who made it and when. The caller authorizes.
/// </summary>
public interface IOwnChannelRightService
{
    /// <summary>
    /// The Owner opens the channel for the own business. Refused unless it is offered to it (<see cref="OwnChannelAccess.Offered"/>),
    /// so also after the team ended it. Returns whether the business has the right now.
    /// </summary>
    Task<bool> OpenAsync(Guid tenantId, Guid userId, CancellationToken ct);

    /// <summary>A Central Admin gives or ends the right. Only a Wasla Orders tenant gets one. Ending it closes the open request.</summary>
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

    /// <summary>What the panel shows of the channel.</summary>
    Task<OwnChannelAccess> GetAccessAsync(Guid tenantId, CancellationToken ct);
}

public enum OwnChannelAccess
{
    /// <summary>Nothing: no active Orders tenant, or no right while the channel is not released.</summary>
    None = 0,

    /// <summary>The channel is released and the tenant never had the right: its Owner sees the introduction and may open it.</summary>
    Offered = 1,

    /// <summary>The tenant has the right (<see cref="IOwnChannelGate.IsOpenAsync"/>).</summary>
    Open = 2,

    /// <summary>The channel is released, but the Wasla team ended the tenant's right. Only the team opens it again.</summary>
    Ended = 3
}
