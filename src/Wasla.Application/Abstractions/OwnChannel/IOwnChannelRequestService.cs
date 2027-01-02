namespace Wasla.Application.Abstractions.OwnChannel;

/// <summary>
/// Requests for the own order channel (WAS-410). The restaurant asks; the Wasla team gives the right
/// (<see cref="IOwnChannelRightService"/>), which closes the request. Nothing is paid and nothing opens by itself. The caller
/// authorizes; the tenant comes from the server's tenant context.
/// </summary>
public interface IOwnChannelRequestService
{
    /// <summary>When the tenant's open request was sent (UTC); null without one.</summary>
    Task<DateTime?> GetOpenSinceAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// Stores the request and then tells the Wasla team by e-mail, best effort. Refused while the channel is not offered to
    /// the tenant (<see cref="OwnChannelAccess.Offered"/>).
    /// </summary>
    Task<OwnChannelRequestOutcome> SendAsync(Guid tenantId, Guid userId, CancellationToken ct);

    /// <summary>For the Wasla team: the requests that wait, the oldest first, at most <paramref name="max"/>.</summary>
    Task<IReadOnlyList<OwnChannelRequestRow>> ListWaitingAsync(int max, CancellationToken ct);
}

public enum OwnChannelRequestOutcome
{
    Sent = 1,

    /// <summary>The tenant already has an open request, also one sent at the same moment. Nothing was stored.</summary>
    AlreadyOpen = 2,

    NotOffered = 3
}

/// <param name="FromSignup">The business said yes while signing up; otherwise its Owner sent it from the panel.</param>
public sealed record OwnChannelRequestRow(Guid TenantId, string TenantName, string TenantSlug, bool FromSignup, DateTime RequestedAtUtc);
